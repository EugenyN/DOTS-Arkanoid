using NUnit.Framework;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Physics;
using Unity.Transforms;

/// <summary>
/// One test per PowerUp mechanic: spawning from a hit block, receiving on the
/// paddle (score + exclusive bookkeeping + power-up destruction), and falling
/// off the playfield (miss).
/// The Triggering overlap itself is physics-driven and covered in PlayMode
/// (see PlayModeSmokeTests.PowerUp_FallsFromBlock_IsCollectedByPaddle) — here the
/// PowerUpReceivedEvent is set the way PowerUpTriggeringSystem would set it,
/// so Receiving is tested against the real contract seam.
/// Uses <see cref="TestFrameWorld"/> — full frame ticks with real ECB playback.
/// Spawn determinism: PowerUpProbability 1 pins the random branch.
/// </summary>
public class PowerUpsTests
{
    private TestFrameWorld _frame;

    [SetUp]
    public void SetUp()
    {
        _frame = new TestFrameWorld();
        _frame.Em.CreateEntity(typeof(GameSettings)); // score/probability source singleton
    }

    [TearDown]
    public void TearDown()
    {
        _frame.Dispose();
    }
    
    // ---------------------------------------------------------------- Spawn

    [Test]
    public void BlockHit_SpawnsFallingPowerUpAtBlockPosition()
    {
        TestEntities.MutateSettings(_frame.Em, s =>
        {
            s.PowerUpProbability = 1;
            s.PowerUpScore = 100;
            return s;
        });

        // The spawner instantiates ScenePrefabs.PowerUpEntityPrefab. A bare prefab
        // entity (single LocalTransform) is enough — SpawnPowerUp overwrites the
        // transform and adds everything it needs.
        var prefabs = _frame.Em.CreateEntity(typeof(ScenePrefabs), typeof(LocalTransform));
        _frame.Em.SetComponentData(prefabs,
            new ScenePrefabs { PowerUpEntityPrefab = _frame.Em.CreateEntity(typeof(LocalTransform)) });

        // The spawner's only input: a block with an enabled HitByBallEvent.
        // (BlockHitSystem/ClearHitEventsSystem wiring around the event is covered
        // in SingleFrameEventsTests.)
        var blockPos = new float3(3, 5, 0);
        var block = TestEntities.CreateBlock(_frame.Em, BlockTypes.White, health: 1, position: blockPos);
        // AddComponentData: the bare block carries no event — add-or-set the payload.
        _frame.Em.AddComponentData(block, new HitByBallEvent { Ball = Entity.Null });
        _frame.Em.SetComponentEnabled<HitByBallEvent>(block, true);

        _frame.AddSystem<PowerUpSpawnerSystem>();
        _frame.Tick();

        var query = _frame.Em.CreateEntityQuery(typeof(PowerUpData));
        Assert.That(query.CalculateEntityCount(), Is.EqualTo(1), "probability 1 must spawn a power-up");

        var spawned = query.GetSingletonEntity();
        Assert.That(_frame.Em.GetComponentData<LocalTransform>(spawned).Position, Is.EqualTo(blockPos),
            "the power-up must appear at the hit block's position");
        Assert.That(_frame.Em.GetComponentData<PhysicsVelocity>(spawned).Linear,
            Is.EqualTo(new float3(0, -10f, 0)), "the power-up must fall downwards at DropSpeed");
    }

    // ---------------------------------------------------------------- Receive

    [Test]
    public void PowerUpReceived_AwardsScoreRecordsExclusiveAndConsumesPowerUp()
    {
        TestEntities.MutateSettings(_frame.Em, s =>
        {
            s.PowerUpProbability = 0;
            s.PowerUpScore = 100;
            return s;
        });

        var powerUp = TestEntities.CreatePowerUp(_frame.Em, PowerUpType.Catch, new float3(6, 2, 0));

        // PowerUpReceivedEvent enabled exactly the way PowerUpTriggeringSystem does
        // on a physics overlap (write payload + enable bit).
        var player = TestEntities.CreatePlayer(_frame.Em);
        var paddle = TestEntities.CreatePaddle(_frame.Em, player);
        _frame.Em.AddComponent<PowerUpReceivedEvent>(paddle);
        _frame.Em.SetComponentData(paddle, new PowerUpReceivedEvent { PowerUp = powerUp, Type = PowerUpType.Catch });
        _frame.Em.SetComponentEnabled<PowerUpReceivedEvent>(paddle, true);

        _frame.AddSystem<PowerUpReceivingSystem>();
        _frame.Tick();

        Assert.That(_frame.Em.GetComponentData<PlayerData>(player).Score, Is.EqualTo(100),
            "receiving a power-up must award PowerUpScore");
        Assert.That(_frame.Em.GetComponentData<PaddleData>(paddle).ExclusivePowerUp, Is.EqualTo(PowerUpType.Catch),
            "Catch is an exclusive power-up and must be recorded on the paddle");
        Assert.That(_frame.Em.Exists(powerUp), Is.False,
            "the collected power-up must be destroyed via EndSim ECB playback");
        Assert.That(_frame.Em.IsComponentEnabled<PowerUpReceivedEvent>(paddle), Is.False,
            "the receiver must disable the event the same frame it consumed it");
    }

    // ---------------------------------------------------------------- Miss

    [Test]
    public void PowerUpBelowPlayfield_IsDestroyed()
    {
        var powerUp = TestEntities.CreatePowerUp(_frame.Em, PowerUpType.MegaBall, new float3(1, -2, 3));

        _frame.AddSystem<PowerUpLossCheckSystem>();
        _frame.Tick();

        Assert.That(_frame.Em.Exists(powerUp), Is.False,
            "a power-up below the playfield must be destroyed via EndSim ECB playback within the tick");
    }
}
