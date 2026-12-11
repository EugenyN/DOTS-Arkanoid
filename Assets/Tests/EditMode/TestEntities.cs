using System;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Physics;
using Unity.Transforms;

/// <summary>
/// Shared entity factories for the EditMode suites: the component sets every
/// test agrees on, defined exactly once here. Each factory creates only what
/// the real game systems read; the call site adds whatever is unique to the
/// test (hit events, transforms, timers) so the contract seam stays visible there.
/// </summary>
public static class TestEntities
{
    /// <summary>PlayerData { Lives, Score } — the lives/score source for one player.</summary>
    public static Entity CreatePlayer(EntityManager em, int lives = 3, int score = 0)
    {
        var player = em.CreateEntity(typeof(PlayerData));
        em.SetComponentData(player, new PlayerData { Lives = lives, Score = score });
        return player;
    }

    /// <summary>
    /// Paddle owned by the given player — the component set the real
    /// PaddleSpawnerSystem always spawns: LocalTransform + PaddleData
    /// { Size (4,1,0), Speed 40, ExclusivePowerUp = Break — the game's "no
    /// exclusive power-up" default } + OwnerPlayerId + PaddleInputData + an
    /// empty BallLink buffer. The call site adds what is unique to the test
    /// (PowerUpReceivedEvent, LaserPaddleTag, ...).
    /// </summary>
    public static Entity CreatePaddle(
        EntityManager em,
        Entity player,
        float3? position = null,
        PowerUpType exclusive = PowerUpType.Break)
    {
        var paddle = em.CreateEntity(
            typeof(LocalTransform), typeof(PaddleData), typeof(OwnerPlayerId),
            typeof(PaddleInputData));
        em.SetComponentData(paddle, LocalTransform.FromPosition(position ?? new float3(6, 1, 0)));
        em.SetComponentData(paddle, new PaddleData
        {
            Size = new float3(4, 1, 0), Speed = 40f, ExclusivePowerUp = exclusive
        });
        em.SetComponentData(paddle, new OwnerPlayerId { Value = player });
        em.AddBuffer<BallLink>(paddle);

        return paddle;
    }

    /// <summary>
    /// Ball linked to the paddle — the standard launched-ball component set the
    /// real BallSpawnerSystem spawns for a moving ball: OwnerPlayerId (the paddle's
    /// owner, exactly what the spawner puts from the spawn request) + BallData
    /// { OwnerPaddle } + LocalTransform + PhysicsVelocity, appended to the paddle's
    /// BallLink buffer. Visual/audio extras (MaterialColorData, TextureAnimationData,
    /// BallHitEvent buffer) are intentionally omitted — no tested system reads them.
    /// A STUCK ball is a different entity (BallStuckToPaddle instead of
    /// PhysicsVelocity, no owner) — create it at the call site, like BallSpawner does.
    /// </summary>
    public static Entity CreateBall(
        EntityManager em,
        Entity paddle,
        float3 position = default,
        float3 velocity = default)
    {
        var ball = em.CreateEntity(
            typeof(OwnerPlayerId), typeof(BallData), typeof(LocalTransform), typeof(PhysicsVelocity));
        em.SetComponentData(ball, new OwnerPlayerId { Value = em.GetComponentData<OwnerPlayerId>(paddle).Value });
        em.SetComponentData(ball, new BallData { OwnerPaddle = paddle });
        em.SetComponentData(ball, LocalTransform.FromPosition(position));
        em.SetComponentData(ball, new PhysicsVelocity { Linear = velocity, Angular = float3.zero });
        em.GetBuffer<BallLink>(paddle).Add(new BallLink { Ball = ball });

        return ball;
    }

    /// <summary>
    /// Block: BlockData { Type, Health } + LocalTransform — NO hit event. The call
    /// site attaches exactly the event the tested system reads (HitByBallEvent
    /// { Ball } / HitByLaserEvent { LaserShot }, payload + enable bit, exactly the
    /// way the physics triggering systems write them on an overlap). The transform
    /// is inert where no system reads the block's position.
    /// </summary>
    public static Entity CreateBlock(EntityManager em, BlockTypes type, int health, float3 position = default)
    {
        var block = em.CreateEntity(typeof(BlockData), typeof(LocalTransform));
        em.SetComponentData(block, new BlockData { Type = type, Health = health });
        em.SetComponentData(block, LocalTransform.FromPosition(position));
        return block;
    }

    /// <summary>
    /// Power-up: PowerUpData { Type } + LocalTransform — the collectible shape
    /// PowerUpSpawnerSystem spawns (minus its PhysicsVelocity motion, which the
    /// call site adds or leaves out for a parked power-up).
    /// </summary>
    public static Entity CreatePowerUp(EntityManager em, PowerUpType type, float3 position = default)
    {
        var powerUp = em.CreateEntity(typeof(PowerUpData), typeof(LocalTransform));
        em.SetComponentData(powerUp, new PowerUpData { Type = type });
        em.SetComponentData(powerUp, LocalTransform.FromPosition(position));
        return powerUp;
    }

    /// <summary>
    /// Read-mutate-write on the GameSettings singleton.
    /// GameSettings is a struct — the func must RETURN the mutated copy; an
    /// Action-based mutation would silently mutate a by-value copy and write
    /// the original back.
    /// </summary>
    public static void MutateSettings(EntityManager em, Func<GameSettings, GameSettings> mutate)
    {
        var settingsEntity = em.CreateEntityQuery(typeof(GameSettings)).GetSingletonEntity();
        em.SetComponentData(settingsEntity, mutate(em.GetComponentData<GameSettings>(settingsEntity)));
    }
}
