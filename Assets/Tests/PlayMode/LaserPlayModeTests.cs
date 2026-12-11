using System.Collections;
using System.Collections.Generic;
using NUnit.Framework;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;
using UnityEngine.TestTools;

/// <summary>
/// End-to-end PlayMode test for the laser weapon: real scene, real player loop,
/// real Unity Physics — the gap the EditMode LaserTests cannot reach
/// (LaserTriggeringSystem needs SimulationSingleton and the physics step).
/// Chain verified: Laser power-up received -> Fire -> shot spawned above the
/// paddle (request via the EndSim ECB, instantiation via the BeginSim ECB two
/// frames later) -> real physics flight -> trigger overlap produces
/// HitByLaserEvent -> BlockHitSystem destroys the block and awards score to the
/// SHOT's owner -> LaserDestroySystem destroys the shot.
/// The shot itself is never asserted while alive — the chain is verified through
/// consequences: the targeted block is destroyed, the score increases (a missing
/// owner would throw inside BlockHitJob and fail LogWatcher), no LaserShotTag
/// remains afterwards (there is no laser loss-check, so a broken destroy would
/// leave the shot flying forever), and LogWatcher holds throughout.
/// Determinism: the target is the lowest physical block of a column (of ANY type
/// — a lower Silver absorbs the shot) and must be HP-1 non-Silver/Gold; among
/// valid columns the one closest to the field center is chosen; the real paddle
/// is kept, its stuck ball destroyed (GameWinCheckSystem idles without BallData),
/// teleported under the target column and frozen via Speed = 0 (mouse-delta
/// drift); the receive event is fed the way PowerUpTriggeringSystem writes it,
/// with a real dummy power-up parked above the playfield; the exact score is not
/// asserted (the shot can clip adjacent columns — covered by EditMode tests).
/// </summary>
public class LaserPlayModeTests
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

    [UnityTest]
    public IEnumerator LaserPowerUp_FireDestroysBlockAboveAndAwardsScore()
    {
        yield return PlayModeTestSetup.StartGameAndWaitForSpawnChain();

        // Deterministic setup: no random power-up drops, clean score signal.
        PlayModeTestSetup.MutateSettings(Em, s =>
        {
            s.PowerUpProbability = 0f;
            s.PowerUpScore = 0;
            s.BallMovingDelay = 999f;
            return s;
        });

        // Aim: pass 1 — the LOWEST PHYSICAL block of each column (blocks sit on a
        // 2-unit grid, so 2x the x coordinate is a stable column key).
        var blockQuery = Em.CreateEntityQuery(typeof(BlockData), typeof(LocalTransform));
        var blocks = blockQuery.ToEntityArray(Allocator.Temp);
        var blockDatas = blockQuery.ToComponentDataArray<BlockData>(Allocator.Temp);
        var blockPositions = blockQuery.ToComponentDataArray<LocalTransform>(Allocator.Temp);
        Assert.That(blocks.Length, Is.GreaterThan(0), "no blocks to hit");

        var lowestIndexOfColumn = new Dictionary<int, int>();
        for (int i = 0; i < blocks.Length; i++)
        {
            var column = (int)math.round(blockPositions[i].Position.x * 2f);
            if (!lowestIndexOfColumn.TryGetValue(column, out var lowest)
                || blockPositions[i].Position.y < blockPositions[lowest].Position.y)
                lowestIndexOfColumn[column] = i;
        }

        // Aim: pass 2 — the column's lowest block must be laser-destroyable; among
        // valid columns pick the one closest to the field center.
        var targetBlock = Entity.Null;
        var targetPosition = float3.zero;
        var targetColumnX = 0f;
        var bestCenterDistance = float.MaxValue;
        foreach (var lowest in lowestIndexOfColumn.Values)
        {
            if (blockDatas[lowest].Health != 1
                || blockDatas[lowest].Type == BlockTypes.Silver
                || blockDatas[lowest].Type == BlockTypes.Gold)
                continue;

            var centerDistance = math.abs(blockPositions[lowest].Position.x - 14f);
            if (centerDistance < bestCenterDistance)
            {
                bestCenterDistance = centerDistance;
                targetBlock = blocks[lowest];
                targetPosition = blockPositions[lowest].Position;
                targetColumnX = blockPositions[lowest].Position.x;
            }
        }
        blocks.Dispose();
        blockDatas.Dispose();
        blockPositions.Dispose();

        Assert.That(targetBlock, Is.Not.EqualTo(Entity.Null),
            "no column whose lowest block is laser-destroyable (HP 1, non-Silver/Gold) found");

        // Isolate: destroy the paddle's stuck ball (copy links out first —
        // DestroyEntity is a structural change and invalidates the buffer's safety
        // handle mid-iteration), park the paddle under the target column and freeze
        // it there (Speed = 0 — see the doc comment).
        var paddle = Em.CreateEntityQuery(typeof(PaddleData)).GetSingletonEntity();
        var player = Em.GetComponentData<OwnerPlayerId>(paddle).Value;
        var ballsToDestroy = new List<Entity>();
        var ballLinkBuffer = Em.GetBuffer<BallLink>(paddle);
        for (int i = 0; i < ballLinkBuffer.Length; i++)
            ballsToDestroy.Add(ballLinkBuffer[i].Ball);
        foreach (var ball in ballsToDestroy)
            Em.DestroyEntity(ball);
        Em.GetBuffer<BallLink>(paddle).Clear();
        Em.SetComponentData(paddle, LocalTransform.FromPosition(new float3(targetColumnX, 1f, 0f)));
        var paddleData = Em.GetComponentData<PaddleData>(paddle);
        paddleData.Speed = 0f;
        Em.SetComponentData(paddle, paddleData);

        var scoreBefore = Em.GetComponentData<PlayerData>(player).Score;

        // Feed the receive chain exactly the way PowerUpTriggeringSystem writes it on
        // an overlap (payload + enable bit); LaserPowerUpSystem and PowerUpReceivingSystem
        // consume it as in real gameplay.
        var dummyPowerUp = Em.CreateEntity(typeof(PowerUpData), typeof(LocalTransform));
        Em.SetComponentData(dummyPowerUp, new PowerUpData { Type = PowerUpType.Catch });
        Em.SetComponentData(dummyPowerUp, LocalTransform.FromPosition(new float3(999f, 999f, 0f)));
        Em.SetComponentData(paddle, new PowerUpReceivedEvent
        {
            PowerUp = dummyPowerUp,
            Type = PowerUpType.Laser
        });
        Em.SetComponentEnabled<PowerUpReceivedEvent>(paddle, true);

        yield return PlayModeTestSetup.WaitFor(
            () => Em.HasComponent<LaserPaddleTag>(paddle),
            "LaserPaddleTag on the paddle (LaserPowerUpSystem consumed the receive event)");

        // Fire through the same seam GamePanelUI uses — real keyboard/gamepad polling
        // is not drivable from a test. PaddleInputCleanupSystem resets the action the
        // same frame, so exactly one request is recorded.
        PaddleInputPollSystem.DoInputAction(Em, 0, InputActionType.Fire);

        // The whole shot pipeline resolves within a couple of seconds (request ->
        // spawner across the EndSim/BeginSim ECBs, then the climb to the block rows).
        // The block destruction is the observable end of that chain.
        yield return PlayModeTestSetup.WaitFor(
            () => !Em.Exists(targetBlock),
            $"the shot to destroy the targeted block (pos {targetPosition})");

        Assert.That(Em.GetComponentData<PlayerData>(player).Score, Is.GreaterThan(scoreBefore),
            "the physically-produced laser hit must award score to the SHOT's owner " +
            "(score chain resolves the shot through its OwnerPlayerId; a missing owner " +
            "would throw inside BlockHitJob and fail the LogWatcher)");

        // Cleanup contract: the shot is destroyed the same frame its hit event is
        // consumed (LaserDestroySystem via EndSim ECB). There is no laser loss-check,
        // so a broken destroy would leave the shot flying forever — give the playback
        // a few frames, then require the field to be clean.
        for (int i = 0; i < 5; i++)
            yield return null;
        Assert.That(Em.CreateEntityQuery(typeof(LaserShotTag)).IsEmpty, Is.True,
            "no laser shots may remain after the hit — LaserDestroySystem must destroy " +
            "the shot the frame its HitByLaserEvent is consumed");

        _logs.AssertNoErrors();
    }
}
