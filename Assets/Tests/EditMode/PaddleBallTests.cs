using NUnit.Framework;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Physics;
using Unity.Transforms;

/// <summary>
/// Integration tests for the paddle and ball state machines across frames:
/// the three-phase paddle dying sequence (lives decrement, respawn request,
/// game-over hand-off), the stuck-ball follow/launch cycle, and the
/// lost-ball cleanup (destroy + paddle signal).
/// Uses <see cref="TestFrameWorld"/> — full frame ticks with real ECB playback,
/// no scene required. Timers are zeroed before each tick so one tick advances
/// exactly one state-machine phase, deterministically.
/// </summary>
public class PaddleBallTests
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
    
    /// <summary>The shared paddle, mid-death: MaterialColorData for the dim effect
    /// and the dying state machine — everything PaddleDyingJob reads.</summary>
    private Entity CreateDyingPaddle(Entity player)
    {
        var paddle = TestEntities.CreatePaddle(_frame.Em, player);
        _frame.Em.AddComponentData(paddle, new MaterialColorData { Value = new float4(1, 1, 1, 1) });
        _frame.Em.AddComponentData(paddle, new PaddleDyingStateData
        {
            State = PaddleDyingState.Dying,
            StateTimer = 0f
        });
        return paddle;
    }

    /// <summary>Zeroes the dying timer and ticks one frame — exactly one phase advances.</summary>
    private void TickDyingPhase()
    {
        var paddle = _frame.Em.CreateEntityQuery(typeof(PaddleDyingStateData)).GetSingletonEntity();
        var data = _frame.Em.GetComponentData<PaddleDyingStateData>(paddle);
        data.StateTimer = 0f;
        _frame.Em.SetComponentData(paddle, data);
        _frame.Tick();
    }

    [Test]
    public void PaddleDying_ThreePhases_DecrementLivesOnceAndRequestRespawn()
    {
        var player = TestEntities.CreatePlayer(_frame.Em);
        var paddle = CreateDyingPaddle(player);
        _frame.AddSystem<PaddleDyingSystem>();

        TickDyingPhase(); // Dying -> DyingComplete

        Assert.That(_frame.Em.GetComponentData<PaddleDyingStateData>(paddle).State,
            Is.EqualTo(PaddleDyingState.DyingComplete));
        Assert.That(_frame.Em.GetComponentData<PlayerData>(player).Lives, Is.EqualTo(3),
            "lives must not change while the paddle is still dying");

        TickDyingPhase(); // DyingComplete -> RespawnOrGameOver

        Assert.That(_frame.Em.GetComponentData<PaddleDyingStateData>(paddle).State,
            Is.EqualTo(PaddleDyingState.RespawnOrGameOver));
        Assert.That(_frame.Em.GetComponentData<PlayerData>(player).Lives, Is.EqualTo(3),
            "lives must not change in DyingComplete either");

        TickDyingPhase(); // RespawnOrGameOver: lives--, respawn request, destroy

        Assert.That(_frame.Em.GetComponentData<PlayerData>(player).Lives, Is.EqualTo(2),
            "exactly one life must be decremented across all dying phases");
        Assert.That(_frame.Em.Exists(paddle), Is.False,
            "the dying paddle must be destroyed at the end of the sequence");
        Assert.That(_frame.Em.CreateEntityQuery(typeof(PaddleSpawnRequest)).CalculateEntityCount(),
            Is.EqualTo(1), "a respawn request must be created for the surviving player");

        _frame.Tick(); // no dying paddle left — the player state must be stable

        Assert.That(_frame.Em.GetComponentData<PlayerData>(player).Lives, Is.EqualTo(2),
            "no further decrements after the paddle is gone");
    }

    [Test]
    public void PaddleDying_LastLife_NoRespawn_AndGameOverFires()
    {
        var player = TestEntities.CreatePlayer(_frame.Em, 1);
        CreateDyingPaddle(player);

        // GameProcessState + GameStateData are required by GameOverCheckSystem /
        // GameStateChangeSystem respectively.
        _frame.Em.CreateEntity(typeof(GameProcessState));
        _frame.Em.CreateEntity(typeof(GameStateData));
        _frame.AddSystem<PaddleDyingSystem>();
        _frame.AddSystem<GameOverCheckSystem>();
        _frame.AddSystem<GameStateChangeSystem>();

        TickDyingPhase();
        TickDyingPhase();
        TickDyingPhase(); // RespawnOrGameOver: lives -> 0, no respawn

        Assert.That(_frame.Em.GetComponentData<PlayerData>(player).Lives, Is.EqualTo(0),
            "the last life must be consumed");
        Assert.That(_frame.Em.CreateEntityQuery(typeof(PaddleSpawnRequest)).IsEmpty,
            "no respawn must be requested when the player has no lives left");

        _frame.Tick(); // GameOverCheckSystem sees all players dead

        var cmdQuery = _frame.Em.CreateEntityQuery(typeof(ChangeStateCommand));
        Assert.That(cmdQuery.CalculateEntityCount(), Is.EqualTo(1),
            "all players dead must produce a single state-change command");
        Assert.That(cmdQuery.GetSingleton<ChangeStateCommand>().TargetState,
            Is.EqualTo(ComponentType.ReadWrite<GameOverState>()),
            "the command must target GameOverState");
        Assert.That(_frame.Em.GetComponentData<GameStateData>(
                _frame.Em.CreateEntityQuery(typeof(GameStateData)).GetSingletonEntity()).CurrentState,
            Is.EqualTo(ComponentType.ReadWrite<GameOverState>()),
            "GameStateChangeSystem (OrderLast) must apply the switch within the same frame");
    }

    [Test]
    public void StuckBall_FollowsPaddle_ThenLaunchesWithVelocity()
    {
        var player = TestEntities.CreatePlayer(_frame.Em);
        var paddle = TestEntities.CreatePaddle(_frame.Em, player);

        // The factory ball models BallSpawner's MOVING branch; the stuck branch
        // swaps PhysicsVelocity for BallStuckToPaddle — reproduced here. Nonzero
        // X offset -> GetBounceDirection yields a deterministic sideways-up
        // direction (a centered hit would take the random-direction fallback).
        var ball = TestEntities.CreateBall(_frame.Em, paddle);
        _frame.Em.RemoveComponent<PhysicsVelocity>(ball);
        _frame.Em.AddComponentData(ball, new BallStuckToPaddle { StuckTime = 0.1f, Offset = 0.25f });

        _frame.Em.CreateEntity(typeof(GameProcessState)); // required by BallStuckToPaddleSystem
        var gameData = _frame.Em.CreateEntity(typeof(GameData)); // required by BallStartMovingSystem
        _frame.Em.SetComponentData(gameData, new GameData { BallSpeed = 5f });

        _frame.AddSystem<BallStuckToPaddleSystem>();
        _frame.AddSystem<BallStartMovingSystem>();

        _frame.Tick(); // StuckTime 0.1 - 1/60 > 0: still stuck, must follow the paddle

        Assert.That(_frame.Em.GetComponentData<LocalTransform>(ball).Position,
            Is.EqualTo(new float3(6.25f, 2f, 0f)).Within(1e-3f),
            "the stuck ball must sit at paddle position + (Offset, 1, 0)");
        Assert.That(_frame.Em.GetComponentData<BallStuckToPaddle>(ball).StuckTime,
            Is.GreaterThan(0f), "the stuck timer must not have expired yet");

        var stuck = _frame.Em.GetComponentData<BallStuckToPaddle>(ball);
        stuck.StuckTime = 0f;
        _frame.Em.SetComponentData(ball, stuck);
        _frame.Tick(); // expired timer: BallStartMovingTag is scheduled via EndSim ECB

        Assert.That(_frame.Em.HasComponent<BallStartMovingTag>(ball), Is.True,
            "an expired stuck timer must schedule the launch tag within the same frame");

        _frame.Tick(); // BallStartMovingJob runs: unsticks the ball and gives it velocity

        Assert.That(_frame.Em.HasComponent<BallStuckToPaddle>(ball), Is.False,
            "the ball must be unstuck after launch");
        var linear = _frame.Em.GetComponentData<PhysicsVelocity>(ball).Linear;
        Assert.That(linear, Is.Not.EqualTo(float3.zero),
            "the launched ball must receive a nonzero velocity");
        Assert.That(linear.y, Is.GreaterThan(0f),
            "the launch direction must point up, towards the blocks");
        Assert.That(linear.x, Is.Not.EqualTo(0f),
            "a nonzero offset hit must produce a sideways component — the deterministic " +
            "bounce branch, not the random up-fallback");
    }

    [Test]
    public void BallBelowPlayfield_IsDestroyedAndSignalsItsPaddle()
    {
        var player = TestEntities.CreatePlayer(_frame.Em);
        var paddle = TestEntities.CreatePaddle(_frame.Em, player);
        _frame.Em.AddComponent<BallLostEvent>(paddle);
        _frame.Em.SetComponentEnabled<BallLostEvent>(paddle, false);

        // Factory default position (0, 0, 0) sits exactly at the loss threshold (y <= 0).
        var ball = TestEntities.CreateBall(_frame.Em, paddle);

        _frame.AddSystem<BallLossCheckSystem>();
        _frame.Tick();

        Assert.That(_frame.Em.Exists(ball), Is.False,
            "the lost ball must be destroyed via EndSim ECB playback within the tick");
        Assert.That(_frame.Em.GetBuffer<BallLink>(paddle).IsEmpty, Is.True,
            "the paddle's ball link must be removed from the buffer");
        Assert.That(_frame.Em.IsComponentEnabled<BallLostEvent>(paddle), Is.True,
            "the paddle must be signaled via the enableable BallLostEvent");
    }

    [Test]
    public void StaleBallLink_IsCleanedBeforePowerUpSystemsReadIt()
    {
        // Simulates any ball destruction site that does NOT clean the BallLink buffer
        // itself (unlike BallLossCheckSystem): level despawn, tests, future logic.
        var player = TestEntities.CreatePlayer(_frame.Em);
        var paddle = TestEntities.CreatePaddle(_frame.Em, player);

        var dyingBall = TestEntities.CreateBall(_frame.Em, paddle); // appended by the factory
        _frame.Em.GetBuffer<BallLink>(paddle).Add(new BallLink { Ball = dyingBall }); // duplicate, also stale
        var liveBall = TestEntities.CreateBall(_frame.Em, paddle);

        _frame.Em.DestroyEntity(dyingBall); // stale links now dangle

        _frame.AddSystem<PaddleBallLinkCleanupSystem>();
        _frame.Tick();

        var links = _frame.Em.GetBuffer<BallLink>(paddle);
        Assert.That(links.Length, Is.EqualTo(1), "stale entries (and only they) must be dropped");
        Assert.That(links[0].Ball, Is.EqualTo(liveBall), "the live ball link must survive the cleanup");
    }
}
