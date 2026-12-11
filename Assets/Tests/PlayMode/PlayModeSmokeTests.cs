using System.Collections;
using NUnit.Framework;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Physics;
using Unity.Transforms;
using UnityEngine;
using UnityEngine.TestTools;

/// <summary>
/// End-to-end PlayMode tests: the real scene, the real player loop, real Unity Physics.
/// Covers the gap EditMode tests cannot reach — that the physics-driven collision
/// system actually PRODUCES HitByBallEvent and the full spawn/state chain works
/// as one machine, including the physics-driven power-up collection chain
/// (spawn from hit block -> fall -> trigger overlap -> receive).
/// The scene is loaded once per play-mode session (see PlayModeTestSetup) and each
/// test starts from a clean main-menu baseline.
/// </summary>
public class PlayModeSmokeTests
{
    private LogWatcher _logs;

    [UnitySetUp]
    public IEnumerator SetUp()
    {
        _logs = new LogWatcher();
        yield return PlayModeTestSetup.EnsureGameSceneAndMainMenu();
    }

    [UnityTearDown]
    public IEnumerator TearDown()
    {
        _logs.Dispose();
        Time.timeScale = 1f;
        yield return null;
    }

    private EntityManager Em => PlayModeTestSetup.World.EntityManager;

    private GameStateData GetGameStateData()
    {
        var query = Em.CreateEntityQuery(typeof(GameStateData));
        return query.GetSingleton<GameStateData>();
    }

    /// <summary>
    /// Shared StartGame + spawn-chain wait (delegates to PlayModeTestSetup).
    /// </summary>
    private IEnumerator StartGameAndWaitForSpawnChain()
        => PlayModeTestSetup.StartGameAndWaitForSpawnChain();

    [UnityTest]
    public IEnumerator Game_BootsToMainMenu_WithoutErrors()
    {
        // 30 frames of idle main menu.
        for (int i = 0; i < 30; i++)
            yield return null;

        Assert.That(PlayModeTestSetup.World, Is.Not.Null, "ECS world must exist in play mode");
        Assert.That(Em.CreateEntityQuery(typeof(GameData)).CalculateEntityCount(), Is.EqualTo(1),
            "exactly one GameData singleton must exist after bootstrap");
        Assert.That(GetGameStateData().CurrentState, Is.EqualTo(ComponentType.ReadWrite<MainMenuState>()),
            "the game must boot into the main menu");

        _logs.AssertNoErrors();
    }

    [UnityTest]
    public IEnumerator StartGame_ReachesProcessState_WithFullSpawnChain()
    {
        yield return StartGameAndWaitForSpawnChain();

        // Full spawn chain: player -> paddle -> blocks -> stuck ball.
        Assert.That(Em.CreateEntityQuery(typeof(PlayerData)).IsEmpty, Is.False, "player must spawn");
        Assert.That(Em.CreateEntityQuery(typeof(PaddleData)).IsEmpty, Is.False, "paddle must spawn");
        Assert.That(Em.CreateEntityQuery(typeof(BlockData)).CalculateEntityCount(), Is.GreaterThan(0),
            "blocks must spawn from the level data");
        Assert.That(Em.CreateEntityQuery(typeof(BallData)).IsEmpty, Is.False, "ball must spawn");
        Assert.That(Em.CreateEntityQuery(typeof(BallStuckToPaddle)).IsEmpty, Is.False,
            "the spawned ball must be stuck to the paddle before launch");

        _logs.AssertNoErrors();
    }

    [UnityTest]
    public IEnumerator LaunchedBall_PhysicallyHitsBlock_DestroysAndAwardsScore()
    {
        yield return StartGameAndWaitForSpawnChain();

        // Aim: teleport the ball right above the nearest block and push it straight down.
        var ball = Em.CreateEntityQuery(typeof(BallData)).GetSingletonEntity();
        var blockQuery = Em.CreateEntityQuery(typeof(BlockData), typeof(LocalTransform));
        var blocks = blockQuery.ToEntityArray(Unity.Collections.Allocator.Temp);
        var blockPositions = blockQuery.ToComponentDataArray<LocalTransform>(Unity.Collections.Allocator.Temp);

        Assert.That(blocks.Length, Is.GreaterThan(0), "no blocks to hit");

        Entity targetBlock = blocks[0];
        float3 targetPosition = blockPositions[0].Position;
        for (int i = 1; i < blocks.Length; i++)
        {
            if (blockPositions[i].Position.y < targetPosition.y)
            {
                targetBlock = blocks[i];
                targetPosition = blockPositions[i].Position;
            }
        }
        blocks.Dispose();
        blockPositions.Dispose();

        var player = Em.CreateEntityQuery(typeof(PlayerData)).GetSingletonEntity();
        var playerScore = Em.GetComponentData<PlayerData>(player).Score;

        Em.RemoveComponent<BallStuckToPaddle>(ball);
        Em.SetComponentData(ball, LocalTransform.FromPosition(targetPosition + new float3(0, 0.5f, 0)));
        // A spawned (stuck) ball has no PhysicsVelocity yet — BallStartMovingSystem adds
        // it on launch, so AddComponentData (add-or-set) is required here.
        Em.AddComponentData(ball, new PhysicsVelocity { Linear = new float3(0, -5f, 0), Angular = float3.zero });

        // The physics collision must produce HitByBallEvent -> BlockHitSystem destroys
        // the block and awards its score through the EndSim ECB.
        yield return PlayModeTestSetup.WaitFor(
            () => !Em.Exists(targetBlock),
            $"destruction of the targeted block (pos {targetPosition})");

        var newScore = Em.GetComponentData<PlayerData>(player).Score;
        Assert.That(newScore, Is.GreaterThan(playerScore),
            "the physically-produced hit must destroy the block and award score");
        Assert.That(Em.Exists(ball), Is.True, "the ball must survive the hit (bounce off)");

        _logs.AssertNoErrors();
    }

    [UnityTest]
    public IEnumerator WinRound_AdvancesLevel_AndRestarts()
    {
        yield return StartGameAndWaitForSpawnChain();

        var gameDataQuery = Em.CreateEntityQuery(typeof(GameData));
        var startLevel = gameDataQuery.GetSingleton<GameData>().Level;

        // Clear the field the arcade way — every destroyable block gone.
        // Blocks carry a LinkedEntityGroup (child sprites): destroying them one by one
        // via DestroyEntity(Entity) tears the group down correctly, while
        // DestroyEntity(EntityQuery) requires every linked entity to be in the query.
        var blockQuery = Em.CreateEntityQuery(typeof(BlockData));
        var blocks = blockQuery.ToEntityArray(Unity.Collections.Allocator.Temp);
        foreach (var block in blocks)
            Em.DestroyEntity(block);
        blocks.Dispose();

        yield return PlayModeTestSetup.WaitFor(
            () => GetGameStateData().CurrentState == ComponentType.ReadWrite<GameWinState>(),
            "GameWinState after all blocks are destroyed");
        yield return PlayModeTestSetup.WaitFor(
            () => GetGameStateData().CurrentState == ComponentType.ReadWrite<GameStartState>(),
            "GameStartState after the win celebration timer (skipped by zeroing it below)");

        // Zero the 3-second celebration timer deterministically instead of waiting.
        var stateQuery = Em.CreateEntityQuery(typeof(GameStateData));
        var gameState = stateQuery.GetSingleton<GameStateData>();
        gameState.StateTimer = 0f;
        stateQuery.SetSingleton(gameState);

        yield return PlayModeTestSetup.WaitFor(
            () => gameDataQuery.GetSingleton<GameData>().Level == startLevel + 1,
            "level advance after the win round");
        Assert.That(GetGameStateData().CurrentState, Is.EqualTo(ComponentType.ReadWrite<GameStartState>()),
            "the game must restart into the next round");

        _logs.AssertNoErrors();
    }

    [UnityTest]
    public IEnumerator PowerUp_FallsFromBlock_IsCollectedByPaddle()
    {
        yield return StartGameAndWaitForSpawnChain();

        // Deterministic drops: with the scene's 0.05 probability this chain would be
        // a coin flip. PowerUpScore is also zeroed to make score a clean signal.
        PlayModeTestSetup.MutateSettings(Em, s =>
        {
            s.PowerUpProbability = 1f;
            s.PowerUpScore = 100;
            s.BreakPowerUpScore = 10000;
            return s;
        });

        // Hit the lowest block like LaunchedBall_... does — the hit consumes
        // HitByBallEvent, and the spawner (probability 1) must drop a power-up.
        var ball = Em.CreateEntityQuery(typeof(BallData)).GetSingletonEntity();
        var blockQuery = Em.CreateEntityQuery(typeof(BlockData), typeof(LocalTransform));
        var blocks = blockQuery.ToEntityArray(Unity.Collections.Allocator.Temp);
        var blockPositions = blockQuery.ToComponentDataArray<LocalTransform>(Unity.Collections.Allocator.Temp);
        Assert.That(blocks.Length, Is.GreaterThan(0), "no blocks to hit");

        float3 targetPosition = blockPositions[0].Position;
        for (int i = 1; i < blocks.Length; i++)
            if (blockPositions[i].Position.y < targetPosition.y)
                targetPosition = blockPositions[i].Position;
        blocks.Dispose();
        blockPositions.Dispose();

        Em.RemoveComponent<BallStuckToPaddle>(ball);
        Em.SetComponentData(ball, LocalTransform.FromPosition(targetPosition + new float3(0, 0.5f, 0)));
        Em.AddComponentData(ball, new PhysicsVelocity { Linear = new float3(0, -5f, 0), Angular = float3.zero });

        yield return PlayModeTestSetup.WaitFor(
            () => !Em.CreateEntityQuery(typeof(PowerUpData)).IsEmpty,
            "a power-up to spawn from the hit block (probability forced to 1)");

        // Isolate the chain to one deterministic power-up:
        // - the ball (its bounce off the paddle would hit more blocks and pollute the
        //   score signal) is destroyed outright, WITHOUT cleaning the paddle's BallLink
        //   buffer — BallLinkCleanupSystem must drop the stale link before the power-up
        //   implementations read the buffer (an exception here fails the LogWatcher);
        // - with the ball gone GameWinCheckSystem also idles (RequireForUpdate<BallData>),
        //   so no state machine interference;
        // - extra power-ups from adjacent clipped blocks are removed, keeping one target.
        Em.DestroyEntity(ball);

        var powerUpQuery = Em.CreateEntityQuery(typeof(PowerUpData), typeof(LocalTransform));
        var powerUps = powerUpQuery.ToEntityArray(Unity.Collections.Allocator.Temp);
        var targetPowerUp = powerUps[0];
        for (int i = 1; i < powerUps.Length; i++)
            Em.DestroyEntity(powerUps[i]);
        powerUps.Dispose();

        // Park the paddle directly under the falling power-up: PaddleMovementSystem only
        // moves the paddle on nonzero input, so a parked paddle stays put.
        var powerUpX = Em.GetComponentData<LocalTransform>(targetPowerUp).Position.x;
        var paddle = Em.CreateEntityQuery(typeof(PaddleData), typeof(LocalTransform)).GetSingletonEntity();
        Em.SetComponentData(paddle, LocalTransform.FromPosition(new float3(powerUpX, 1f, 0f)));

        var player = Em.GetComponentData<OwnerPlayerId>(paddle).Value;
        var scoreBefore = Em.GetComponentData<PlayerData>(player).Score;

        // Collection signal: the receiver awards PowerUpScore directly on overlap.
        yield return PlayModeTestSetup.WaitFor(
            () => Em.GetComponentData<PlayerData>(player).Score > scoreBefore,
            "the falling power-up to be collected by the paddle");

        // The destroy is recorded into the EndSim ECB — allow its playback a frame.
        yield return PlayModeTestSetup.WaitFor(
            () => !Em.Exists(targetPowerUp),
            "the collected power-up to be destroyed via EndSim ECB playback");

        Assert.That(Em.CreateEntityQuery(typeof(PowerUpData)).IsEmpty, Is.True,
            "no power-up may remain on the field after the chain completes");

        _logs.AssertNoErrors();
    }
}
