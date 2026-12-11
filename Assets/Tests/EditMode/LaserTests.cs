using NUnit.Framework;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Physics;
using Unity.Transforms;

/// <summary>
/// One test per laser weapon mechanic: firing (input → spawn request → shot
/// instantiation), a hit (block damage + owner score + shot destruction) and a
/// miss (wall — shot destruction without touching anything else).
/// Uses <see cref="TestFrameWorld"/> — full frame ticks with real ECB playback.
/// The physics overlap itself (LaserTriggeringSystem needs SimulationSingleton)
/// is PlayMode territory: here HitByLaserEvent is set exactly the way
/// LaserTriggeringSystem sets it on a trigger (write payload + enable bit), so
/// hit/miss are tested against the real contract seam (same approach as
/// PowerUpsTests). The event's clear/no-leak lifecycle is covered in
/// SingleFrameEventsTests (ClearHitByLaserEventJob).
/// Spawn timing contract: the input system records the request into the EndSim
/// ECB (plays back at the END of the same frame) and the spawner records the
/// Instantiate into the BeginSim ECB (plays back at the START of the frame
/// after that) — so the shot appears one full frame after the request exists.
/// </summary>
public class LaserTests
{
    private TestFrameWorld _frame;

    [SetUp]
    public void SetUp()
    {
        _frame = new TestFrameWorld();
    }

    [TearDown]
    public void TearDown()
    {
        _frame.Dispose();
    }

    // ------------------------------------------------------------ helpers
    
    private (Entity paddle, Entity player) CreatePaddle(float3 position, bool laser)
    {
        var player = TestEntities.CreatePlayer(_frame.Em);
        var paddle = TestEntities.CreatePaddle(_frame.Em, player, position: position);
        if (laser)
            _frame.Em.AddComponent<LaserPaddleTag>(paddle);
        return (paddle, player);
    }

    private void PressFire(Entity paddle)
    {
        var input = _frame.Em.GetComponentData<PaddleInputData>(paddle);
        input.Action = InputActionType.Fire;
        _frame.Em.SetComponentData(paddle, input);
    }

    /// <summary>Bare shot entity: everything the hit/destroy systems read.</summary>
    private Entity CreateShot(Entity player)
    {
        var shot = _frame.Em.CreateEntity(typeof(LaserShotTag), typeof(OwnerPlayerId));
        _frame.Em.SetComponentData(shot, new OwnerPlayerId { Value = player });
        return shot;
    }

    /// <summary>Block with an enabled HitByLaserEvent — payload + enable bit written
    /// exactly the way LaserTriggeringSystem does on a trigger overlap.</summary>
    private Entity CreateLaserHitBlock(Entity shot, BlockTypes type, int health)
    {
        var block = TestEntities.CreateBlock(_frame.Em, type, health);
        // AddComponentData: the bare block carries no event — add-or-set the payload.
        _frame.Em.AddComponentData(block, new HitByLaserEvent { LaserShot = shot });
        _frame.Em.SetComponentEnabled<HitByLaserEvent>(block, true);
        return block;
    }

    /// <summary>Walls carry HitByLaserEvent but no BlockData (see WallTagAuthoring).</summary>
    private Entity CreateWall(Entity shot)
    {
        var wall = _frame.Em.CreateEntity(typeof(WallTag), typeof(HitByLaserEvent));
        _frame.Em.SetComponentData(wall, new HitByLaserEvent { LaserShot = shot });
        _frame.Em.SetComponentEnabled<HitByLaserEvent>(wall, true);
        return wall;
    }

    private int Count<T>() where T : unmanaged, IComponentData
        => _frame.Em.CreateEntityQuery(typeof(T)).CalculateEntityCount();

    // ------------------------------------------------------------ Fire → spawn

    [Test]
    public void FireInput_SchedulesRequestThenSpawnsUpwardShotNextFrame()
    {
        var (laserPaddle, player) = CreatePaddle(new float3(6, 1, 0), laser: true);
        var plainPaddle = CreatePaddle(new float3(-6, 1, 0), laser: false).paddle;
        PressFire(laserPaddle);
        PressFire(plainPaddle); // a non-laser paddle pressing Fire must NOT spawn anything

        // A bare prefab entity (single LocalTransform) is enough — SpawnLaser
        // overwrites the transform and adds everything the shot needs (the real
        // prefab carries LocalTransform via TransformUsageFlags.Dynamic too).
        var prefabs = _frame.Em.CreateEntity(typeof(ScenePrefabs));
        _frame.Em.SetComponentData(prefabs, new ScenePrefabs
        {
            LaserEntityPrefab = _frame.Em.CreateEntity(typeof(LocalTransform))
        });

        _frame.AddSystem<LaserShotInputProcessingSystem>();
        _frame.AddSystem<LaserSpawnerSystem>();
        _frame.AddSystem<PaddleInputCleanupSystem>(); // LateSim: resets Action — no re-fire next frame
        _frame.AddSystem<SingleFrameEntitySystem>();  // LateSim: single-frame request dies next frame start

        // Phase 1: input schedules exactly one request into the EndSim ECB —
        // playback happens at the END of this frame, so the request exists now.
        _frame.Tick();

        var requestQuery = _frame.Em.CreateEntityQuery(typeof(LaserSpawnRequest));
        Assert.That(requestQuery.CalculateEntityCount(), Is.EqualTo(1),
            "only the paddle with LaserPaddleTag must react to Fire");
        var request = requestQuery.GetSingletonEntity();
        Assert.That(_frame.Em.GetComponentData<LaserSpawnRequest>(request).Position,
            Is.EqualTo(new float3(6, 2, 0)),
            "the request must carry the muzzle position: paddle position + (0, 1, 0)");
        Assert.That(_frame.Em.GetComponentData<LaserSpawnRequest>(request).OwnerPlayer,
            Is.EqualTo(player), "the request must carry the firing player");
        Assert.That(_frame.Em.HasComponent<SingleFrameEntityTag>(request), Is.True,
            "the request must be single-frame (consumed by the spawner, destroyed next frame start)");

        var audioQuery = _frame.Em.CreateEntityQuery(typeof(StartAudioSource));
        Assert.That(audioQuery.CalculateEntityCount(), Is.EqualTo(1),
            "firing must schedule the laser shot audio");
        Assert.That(audioQuery.GetSingleton<StartAudioSource>().Key, Is.EqualTo(AudioClipKeys.LaserShot),
            "the scheduled clip must be the laser shot sound");
        Assert.That(Count<LaserShotTag>(), Is.EqualTo(0),
            "the shot itself must not exist while the request is still pending");

        // Phase 2: the spawner consumed the request, but its Instantiate sits in
        // the BeginSim ECB — playback happens at the START of the next frame.
        _frame.Tick();

        Assert.That(Count<LaserShotTag>(), Is.EqualTo(0),
            "the shot must appear only after the BeginSim ECB playback at the next frame start");
        Assert.That(requestQuery.CalculateEntityCount(), Is.EqualTo(1),
            "the single-frame request must survive frame 2 — its destroy is recorded into the BeginSim ECB");

        // Phase 3: BeginSim playback instantiates the shot and kills the request.
        _frame.Tick();

        var shotQuery = _frame.Em.CreateEntityQuery(typeof(LaserShotTag));
        Assert.That(shotQuery.CalculateEntityCount(), Is.EqualTo(1),
            "one Fire press must produce exactly one shot");
        var shot = shotQuery.GetSingletonEntity();
        Assert.That(_frame.Em.GetComponentData<LocalTransform>(shot).Position,
            Is.EqualTo(new float3(6, 2, 0)),
            "the shot must spawn at the requested muzzle position");
        Assert.That(_frame.Em.GetComponentData<PhysicsVelocity>(shot).Linear,
            Is.EqualTo(new float3(0, 20f, 0)),
            "the shot must fly straight up at LaserSpeed — no sideways drift");
        Assert.That(_frame.Em.GetComponentData<OwnerPlayerId>(shot).Value, Is.EqualTo(player),
            "the shot must carry its owner — BlockHitSystem awards score through it");
        Assert.That(requestQuery.CalculateEntityCount(), Is.EqualTo(0),
            "the consumed single-frame request must be destroyed at the frame-3 start");
    }

    // ------------------------------------------------------------ Hit

    [Test]
    public void LaserHit_DamagesBlockAwardsShotOwnerAndDestroysShot()
    {
        var player = TestEntities.CreatePlayer(_frame.Em);
        var shot = CreateShot(player);
        var block = CreateLaserHitBlock(shot, BlockTypes.White, health: 1);

        _frame.AddSystem<BlockHitSystem>();
        _frame.AddSystem<LaserDestroySystem>();
        _frame.Tick();

        Assert.That(_frame.Em.Exists(block), Is.False,
            "a lethal laser hit must destroy the block via EndSim ECB playback within the tick");
        Assert.That(_frame.Em.GetComponentData<PlayerData>(player).Score, Is.EqualTo(60),
            "50 + (int)White * 10 must be awarded to the SHOT's owner — the score chain resolves " +
            "DamagedByEntity through OwnerPlayerIdLookup, so the shot must carry its owner");
        Assert.That(_frame.Em.Exists(shot), Is.False,
            "LaserDestroySystem must destroy the shot the same frame its hit event is consumed");
    }

    // ------------------------------------------------------------ Miss

    [Test]
    public void LaserMiss_OnWall_DestroysShotWithoutScoringOrDamage()
    {
        var player = TestEntities.CreatePlayer(_frame.Em);
        var shot = CreateShot(player);
        var wall = CreateWall(shot);

        // BlockHitSystem is added on purpose: it must run and still do nothing to a wall.
        _frame.AddSystem<BlockHitSystem>();
        _frame.AddSystem<LaserDestroySystem>();
        _frame.Tick();

        Assert.That(_frame.Em.Exists(shot), Is.False,
            "LaserDestroySystem must destroy the shot on ANY enabled HitByLaserEvent — wall or block");
        Assert.That(_frame.Em.Exists(wall), Is.True, "a wall must survive a laser hit");
        Assert.That(_frame.Em.GetComponentData<PlayerData>(player).Score, Is.EqualTo(0),
            "no BlockData — no damage, no score");
        Assert.That(Count<PlayTextureAnimation>(), Is.EqualTo(0),
            "the wall must not receive the surviving-block damage animation");
    }
}
