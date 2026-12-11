using System;
using NUnit.Framework;
using Unity.Collections;
using Unity.Entities;
using Unity.Entities.Graphics;
using Unity.Mathematics;
using Unity.Physics;
using Unity.Physics.Extensions;
using Unity.Rendering;
using Unity.Transforms;
using UnityEngine.Rendering;
using BoxCollider = Unity.Physics.BoxCollider;

/// <summary>
/// One test per power-up implementation system (Laser intentionally not covered yet):
/// Break, Catch, Disruption, Enlarge, MegaBall, Player, Slow — each exercises the
/// system's core contract through a full <see cref="TestFrameWorld"/> tick with real
/// EndSim ECB playback. The PowerUpReceivedEvent is fired the way
/// PowerUpTriggeringSystem does on a physics overlap (write payload + enable bit).
/// Enlarge's OnStartRunning needs a non-null EntitiesGraphicsSystem instance: the test
/// world creates it (never updates it) and leaves PaddleMaterialsConfig default, so
/// RegisterMaterial short-circuits on the null materials and returns Null IDs without
/// touching the renderer — only the size/collider effect is asserted, not the material
/// swap (BatchMaterialID is an internal type and both IDs are Null anyway). Collider
/// assertions are content-based (As&lt;BoxCollider&gt;().Size) because the system builds
/// its own collider blobs from GameSettings in OnStartRunning.
/// </summary>
public class PowerUpsImplementationsTests
{
    private TestFrameWorld _frame;

    [SetUp]
    public void SetUp()
    {
        _frame = new TestFrameWorld();
        _frame.Em.CreateEntity(typeof(GameSettings));
        TestEntities.MutateSettings(_frame.Em, s =>
        {
            s.PaddleSize = new float3(4, 1, 0);
            s.BigPaddleSize = new float3(6, 1, 0);
            return s;
        });
    }

    [TearDown]
    public void TearDown()
    {
        _frame.Dispose();
    }

    /// <summary>Paddle with a player, a DISABLED PowerUpReceivedEvent and a BallLink
    /// buffer — the shared factory's paddle plus the receive-event seam.</summary>
    private (Entity paddle, Entity player) CreatePaddle(PowerUpType exclusive = PowerUpType.Break)
    {
        var player = TestEntities.CreatePlayer(_frame.Em);
        var paddle = TestEntities.CreatePaddle(_frame.Em, player, exclusive: exclusive);
        _frame.Em.AddComponent<PowerUpReceivedEvent>(paddle);
        _frame.Em.SetComponentEnabled<PowerUpReceivedEvent>(paddle, false);
        return (paddle, player);
    }

    /// <summary>Launched ball linked to the paddle (the shared factory).</summary>
    private Entity CreateBall(Entity paddle, float3 position = default, float3 velocity = default)
        => TestEntities.CreateBall(_frame.Em, paddle, position, velocity);

    /// <summary>Dummy power-up entity for the receiver to destroy (it must not destroy Entity.Null).
    /// The factory's LocalTransform is inert here — no system in these tests reads the power-up's position.</summary>
    private Entity CreatePowerUpEntity(PowerUpType type = PowerUpType.Catch)
        => TestEntities.CreatePowerUp(_frame.Em, type);

    private void Receive(Entity paddle, Entity powerUp, PowerUpType type)
    {
        _frame.Em.SetComponentData(paddle, new PowerUpReceivedEvent { PowerUp = powerUp, Type = type });
        _frame.Em.SetComponentEnabled<PowerUpReceivedEvent>(paddle, true);
    }

    private float3 PaddleColliderSize(Entity paddle)
        => _frame.Em.GetComponentData<PhysicsCollider>(paddle).Value.As<BoxCollider>().Size;

    // ---------------------------------------------------------- Break

    [Test]
    public void BreakPowerUp_FiresGameWinStateCommand()
    {
        var (paddle, _) = CreatePaddle();
        Receive(paddle, CreatePowerUpEntity(), PowerUpType.Break);

        _frame.AddSystem<BreakPowerUpSystem>();
        _frame.Tick();

        var query = _frame.Em.CreateEntityQuery(typeof(ChangeStateCommand));
        Assert.That(query.CalculateEntityCount(), Is.EqualTo(1), "Break must schedule a state-change command");
        Assert.That(query.GetSingleton<ChangeStateCommand>().TargetState,
            Is.EqualTo(ComponentType.ReadWrite<GameWinState>()), "Break must request the win state");
        Assert.That(_frame.Em.HasComponent<SingleFrameEntityTag>(query.GetSingletonEntity()), Is.True,
            "the command must be single-frame (destroyed at the next frame start)");
    }

    // ---------------------------------------------------------- Catch

    [Test]
    public void CatchPowerUp_SticksPaddleThenReleasesOnExclusiveSwitch()
    {
        var (paddle, _) = CreatePaddle();
        var ball = CreateBall(paddle);
        _frame.Em.AddComponentData(ball, new BallStuckToPaddle { StuckTime = 1f, Offset = 0.25f });

        _frame.AddSystem<CatchPowerUpSystem>();
        _frame.AddSystem<PowerUpReceivingSystem>();

        // Phase 1: Catch sticks the paddle and records itself as the exclusive power-up.
        Receive(paddle, CreatePowerUpEntity(), PowerUpType.Catch);
        _frame.Tick();
        Assert.That(_frame.Em.HasComponent<StickPaddleTag>(paddle), Is.True,
            "Catch must stick the paddle");
        Assert.That(_frame.Em.GetComponentData<PaddleData>(paddle).ExclusivePowerUp,
            Is.EqualTo(PowerUpType.Catch), "Catch must be recorded as the paddle's exclusive power-up");

        // Phase 2: another exclusive power-up releases the stick and unsticks the balls.
        Receive(paddle, CreatePowerUpEntity(), PowerUpType.Enlarge);
        _frame.Tick();
        Assert.That(_frame.Em.HasComponent<StickPaddleTag>(paddle), Is.False,
            "switching from Catch to another exclusive power-up must remove the stick");
        Assert.That(_frame.Em.HasComponent<BallStuckToPaddle>(ball), Is.False,
            "switching from Catch must unstick every linked ball");
        Assert.That(_frame.Em.GetComponentData<PaddleData>(paddle).ExclusivePowerUp,
            Is.EqualTo(PowerUpType.Enlarge), "the new exclusive power-up must be recorded");
    }

    // ---------------------------------------------------------- Disruption

    [Test]
    public void DisruptionPowerUp_SchedulesFanOutBallSpawnRequests()
    {
        TestEntities.MutateSettings(_frame.Em, s =>
        {
            s.DisruptionPowerUpBallsCount = 3;
            return s;
        });
        var (paddle, player) = CreatePaddle();
        var ballPos = new float3(2, 3, 0);
        CreateBall(paddle, ballPos, new float3(0, 5, 0));

        _frame.AddSystem<DisruptionPowerUpSystem>();
        Receive(paddle, CreatePowerUpEntity(), PowerUpType.Disruption);
        _frame.Tick();

        var query = _frame.Em.CreateEntityQuery(typeof(BallSpawnRequest));
        Assert.That(query.CalculateEntityCount(), Is.EqualTo(3),
            "one spawn request per DisruptionPowerUpBallsCount");

        var requests = query.ToComponentDataArray<BallSpawnRequest>(Allocator.Temp);
        var xs = new float[requests.Length];
        for (int i = 0; i < requests.Length; i++)
        {
            var request = requests[i];
            Assert.That(request.OwnerPaddle, Is.EqualTo(paddle), "clones must belong to the paddle");
            Assert.That(request.OwnerPlayer, Is.EqualTo(player), "clones must belong to the player");
            Assert.That(request.Position, Is.EqualTo(ballPos), "clones must spawn at the original ball's position");
            Assert.That(math.length(request.Velocity), Is.EqualTo(5f).Within(1e-3f),
                "fan-out must preserve the original speed");
            Assert.That(request.Velocity.y, Is.GreaterThan(0f),
                "fan-out directions must point upward like the original velocity");
            xs[i] = request.Velocity.x;
        }
        requests.Dispose();
        Assert.That(xs, Is.Unique, "fan-out directions must differ across the clones");
    }

    // ---------------------------------------------------------- Enlarge

    [Test]
    public void EnlargePowerUp_GrowsColliderThenRevertsOnExclusiveSwitch()
    {
        var (paddle, _) = CreatePaddle();
        _frame.Em.AddComponentData(paddle, new PostTransformMatrix { Value = float4x4.Scale(new float3(4, 1, 0)) });
        _frame.Em.AddComponentData(paddle, new PhysicsCollider
        {
            // Stand-in blob; the system swaps in its own (built in OnStartRunning from
            // GameSettings) — the assertion below checks the swapped-in blob's content.
            Value = BoxCollider.Create(new BoxGeometry
            {
                Center = float3.zero, Orientation = quaternion.identity, Size = new float3(1, 1, 1), BevelRadius = 0f
            })
        });
        _frame.Em.AddComponentData(paddle, new MaterialMeshInfo()); // required by the job's query, never asserted

        // Bare graphics system instance so EnlargePowerUpSystem.OnStartRunning resolves
        // EntitiesGraphicsSystem — it is never updated; RegisterMaterial short-circuits
        // on the default (null) materials and returns Null IDs without touching the renderer.
        _frame.World.GetOrCreateSystemManaged<EntitiesGraphicsSystem>();
        _frame.Em.CreateEntity(typeof(PaddleMaterialsConfig));

        _frame.AddSystem<EnlargePowerUpSystem>();
        _frame.AddSystem<PowerUpReceivingSystem>();

        // Phase 1: grow to the big paddle.
        Receive(paddle, CreatePowerUpEntity(), PowerUpType.Enlarge);
        _frame.Tick();
        Assert.That(_frame.Em.GetComponentData<PaddleData>(paddle).Size, Is.EqualTo(new float3(6, 1, 0)),
            "Enlarge must set PaddleData.Size to BigPaddleSize");
        Assert.That(_frame.Em.GetComponentData<PostTransformMatrix>(paddle).Value,
            Is.EqualTo(float4x4.Scale(new float3(6, 1, 0))),
            "the visual scale must follow the big size");
        Assert.That(PaddleColliderSize(paddle), Is.EqualTo(new float3(6, 1, 0)),
            "the physics collider must be swapped to the big one");

        // Phase 2: re-receiving Enlarge is a no-op (early return on same exclusive).
        Receive(paddle, CreatePowerUpEntity(), PowerUpType.Enlarge);
        _frame.Tick();
        Assert.That(_frame.Em.GetComponentData<PaddleData>(paddle).Size, Is.EqualTo(new float3(6, 1, 0)),
            "re-receiving the active exclusive power-up must not change anything");

        // Phase 3: switching to another exclusive reverts to the normal paddle.
        Receive(paddle, CreatePowerUpEntity(), PowerUpType.Catch);
        _frame.Tick();
        Assert.That(_frame.Em.GetComponentData<PaddleData>(paddle).Size, Is.EqualTo(new float3(4, 1, 0)),
            "switching away from Enlarge must revert PaddleData.Size");
        Assert.That(_frame.Em.GetComponentData<PostTransformMatrix>(paddle).Value,
            Is.EqualTo(float4x4.Scale(new float3(4, 1, 0))),
            "the visual scale must revert to the normal size");
        Assert.That(PaddleColliderSize(paddle), Is.EqualTo(new float3(4, 1, 0)),
            "the physics collider must revert to the normal one");
    }

    // ---------------------------------------------------------- MegaBall

    [Test]
    public void MegaBallPowerUp_TagsFirstLinkedBallAndAppliesMegaColor()
    {
        var (paddle, _) = CreatePaddle();
        var ball = CreateBall(paddle);
        _frame.Em.AddComponentData(ball, new MaterialColorData { Value = new float4(1, 1, 1, 1) });

        _frame.AddSystem<MegaBallPowerUpSystem>();
        Receive(paddle, CreatePowerUpEntity(), PowerUpType.MegaBall);
        _frame.Tick();

        Assert.That(_frame.Em.HasComponent<MegaBallTag>(ball), Is.True,
            "the first linked ball must receive the MegaBall tag");
        Assert.That(_frame.Em.GetComponentData<MaterialColorData>(ball).Value, Is.EqualTo(new float4(0, 1, 0, 1)),
            "the mega ball must be tinted with the mega color");
    }

    // ---------------------------------------------------------- Player

    [Test]
    public void PlayerPowerUp_GrantsLifeUpToMaxLives()
    {
        TestEntities.MutateSettings(_frame.Em, s =>
        {
            s.PlayerMaxLives = 6;
            return s;
        });
        var (paddle, player) = CreatePaddle();
        _frame.Em.SetComponentData(player, new PlayerData { Lives = 5, Score = 0 });

        _frame.AddSystem<PlayerPowerUpSystem>();
        Receive(paddle, CreatePowerUpEntity(), PowerUpType.Player);

        _frame.Tick();
        Assert.That(_frame.Em.GetComponentData<PlayerData>(player).Lives, Is.EqualTo(6),
            "the power-up must grant one life");

        _frame.Tick(); // without the receiver the event stays enabled — the cap must hold
        Assert.That(_frame.Em.GetComponentData<PlayerData>(player).Lives, Is.EqualTo(6),
            "lives must be capped at PlayerMaxLives");
    }

    // ---------------------------------------------------------- Slow

    [Test]
    public void SlowPowerUp_ClampsBallSpeedOnlyAboveCap()
    {
        var gameData = _frame.Em.CreateEntity(typeof(GameData));
        _frame.Em.SetComponentData(gameData, new GameData { BallSpeed = 8f });

        var (paddle, _) = CreatePaddle();
        var ball = CreateBall(paddle, new float3(0, 0, 0), new float3(0, 16f, 0));

        _frame.AddSystem<SlowPowerUpSystem>();
        Receive(paddle, CreatePowerUpEntity(), PowerUpType.Slow);

        _frame.Tick();
        Assert.That(_frame.Em.GetComponentData<PhysicsVelocity>(ball).Linear,
            Is.EqualTo(new float3(0, 6f, 0)).Within(1e-3f),
            "speed above BallSpeed * 0.75 must be clamped down to the cap");

        _frame.Em.SetComponentData(ball, new PhysicsVelocity { Linear = new float3(0, 2f, 0), Angular = float3.zero });
        _frame.Tick();
        Assert.That(_frame.Em.GetComponentData<PhysicsVelocity>(ball).Linear,
            Is.EqualTo(new float3(0, 2f, 0)).Within(1e-3f),
            "speed below the cap must not be touched");
    }
}
