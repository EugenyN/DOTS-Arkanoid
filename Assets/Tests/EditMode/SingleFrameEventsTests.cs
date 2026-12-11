using NUnit.Framework;
using Unity.Entities;

/// <summary>
/// Integration tests for the single-frame event/command lifecycle:
/// a full SimulationSystemGroup pass per tick with real ECB playback and
/// real intra-frame ordering — consumed events are cleared the same frame,
/// never leak into the next one, and single-frame commands live exactly one frame.
/// </summary>
public class SingleFrameEventsTests
{
    private TestFrameWorld _frame;

    [SetUp]
    public void SetUp()
    {
        _frame = new TestFrameWorld();
        _frame.AddSystem<BlockHitSystem>();
        _frame.AddSystem<ClearHitEventsSystem>();
    }

    [TearDown]
    public void TearDown()
    {
        _frame.Dispose();
    }
    
    private (Entity ball, Entity block) CreateBallAndBlock(BlockTypes type, int health)
    {
        var player = TestEntities.CreatePlayer(_frame.Em);

        // The paddle is inert here — no paddle system runs in these tests;
        // CreateBall only needs it to link the ball the way the real spawner does.
        var paddle = TestEntities.CreatePaddle(_frame.Em, player);
        var ball = TestEntities.CreateBall(_frame.Em, paddle);

        var block = TestEntities.CreateBlock(_frame.Em, type, health);
        // AddComponentData: the bare block carries no event — add-or-set the payload.
        _frame.Em.AddComponentData(block, new HitByBallEvent { Ball = ball });
        _frame.Em.SetComponentEnabled<HitByBallEvent>(block, true);

        return (ball, block);
    }

    private Entity PlayerEntity => _frame.Em.CreateEntityQuery(typeof(PlayerData)).GetSingletonEntity();

    [Test]
    public void OneFrame_DestroyableBlock_IsDestroyedAndScored()
    {
        var (_, block) = CreateBallAndBlock(BlockTypes.White, 1);

        // ONE frame: BlockHitSystem consumes the event and records commands;
        // EndSim ECB plays them back at the frame end — no manual playback.
        _frame.Tick();

        Assert.That(_frame.Em.Exists(block), Is.False,
            "destroy recorded into EndSim ECB must play back within the same tick");
        Assert.That(_frame.Em.GetComponentData<PlayerData>(PlayerEntity).Score, Is.EqualTo(60),
            "50 + (int)White * 10 must be applied via EndSim ECB playback this frame");
    }

    [Test]
    public void OneFrame_ConsumedEvent_IsClearedSameFrame()
    {
        // Silver survives the hit (2 HP) so the enableable-bit state stays observable
        // (checking it on a destroyed entity would throw).
        var (_, block) = CreateBallAndBlock(BlockTypes.Silver, 2);

        _frame.Tick();

        Assert.That(_frame.Em.GetComponentData<BlockData>(block).Health, Is.EqualTo(1),
            "one hit must reduce health by exactly one");
        Assert.That(_frame.Em.GetComponentData<PlayerData>(PlayerEntity).Score, Is.EqualTo(0),
            "no score for a surviving block");
        Assert.That(_frame.Em.IsComponentEnabled<HitByBallEvent>(block), Is.False,
            "ClearHitEventsSystem (Late phase) must disable the event the same frame " +
            "BlockHitSystem (sim phase) consumed it — ordering contract");
    }

    [Test]
    public void TwoFrames_ClearedEvent_DoesNotLeakIntoNextFrame()
    {
        var (_, block) = CreateBallAndBlock(BlockTypes.Silver, 2);

        _frame.Tick(); // hit consumed: health 2 -> 1, event disabled, no score
        _frame.Tick(); // a leaked (still enabled) event would damage the block again here

        Assert.That(_frame.Em.Exists(block), Is.True);
        Assert.That(_frame.Em.GetComponentData<BlockData>(block).Health, Is.EqualTo(1),
            "no second damage — ClearHitEventsSystem must prevent the event from leaking into frame 2");
        Assert.That(_frame.Em.GetComponentData<PlayerData>(PlayerEntity).Score, Is.EqualTo(0),
            "no double award from a leaked event");
    }

    [Test]
    public void TwoFrames_SingleFrameCommand_LivesExactlyOneFrame()
    {
        // Win scenario: no blocks on the field.
        _frame.Em.CreateEntity(typeof(BallData));
        _frame.Em.CreateEntity(typeof(GameProcessState));
        _frame.Em.CreateEntity(typeof(GameStateData));

        _frame.AddSystem<GameWinCheckSystem>();
        _frame.AddSystem<GameStateChangeSystem>();
        _frame.AddSystem<SingleFrameEntitySystem>();

        _frame.Tick();

        var cmdQuery = _frame.Em.CreateEntityQuery(typeof(ChangeStateCommand));
        var cmd1 = cmdQuery.GetSingletonEntity();
        var stateEntity = _frame.Em.CreateEntityQuery(typeof(GameStateData)).GetSingletonEntity();

        Assert.That(_frame.Em.GetComponentData<GameStateData>(stateEntity).CurrentState,
            Is.EqualTo(ComponentType.ReadWrite<GameWinState>()),
            "GameStateChangeSystem (OrderLast in GameStateGroup) must switch CurrentState within the frame");

        _frame.Tick();

        Assert.That(_frame.Em.Exists(cmd1), Is.False,
            "the frame-1 command must be destroyed by BeginSim ECB playback at frame-2 start " +
            "(SingleFrameEntitySystem recorded the destroy into BeginSim ECB during frame 1)");
        Assert.That(cmdQuery.CalculateEntityCount(), Is.EqualTo(1),
            "GameWinCheckSystem intentionally re-fires every frame while no blocks remain — " +
            "a fresh single-frame command each frame is by design");
    }
}