using NUnit.Framework;
using Unity.Entities;
using Unity.Mathematics;

/// <summary>
/// EditMode tests for TextureAnimationSystem (PresentationSystemGroup).
/// The system has two code paths selected by the presence of PlayTextureAnimation:
/// - static (TextureSTJob, WithNone(PlayTextureAnimation)): writes the texture-sheet
///   offset of the current FrameIndex every frame — the resting state of freshly
///   spawned blocks and of entities whose Once animation has finished;
/// - animated (TextureAnimationJob): accumulates Time, on crossing FrameTime shows the
///   current frame via the ST offset and advances the index per Once/Loop/PingPong rules.
/// A Once completion records RemoveComponent into the BeginSimulation ECB, so the
/// component survives until the START of the next simulated frame — the same
/// one-frame-later removal contract SingleFrameEventsTests covers for commands.
/// TestFrameWorld only ticks SimulationSystemGroup; PresentationSystemGroup is created
/// by AddSystem but left unwired (documented there — "the test author decides whether
/// that's meaningful"). SetUp wires the whole presentation group into the END of the
/// simulation pass — the real player-loop frame order (full simulation, then
/// presentation) — so tests drive the frame with a plain Tick().
/// Expected ST values are pinned as literals on purpose: they freeze the current
/// GetTextureOffset semantics instead of re-deriving the formula inside the test.
/// </summary>
public class TextureAnimationTests
{
    private const float Epsilon = 1e-4f;

    // Offsets of a 6x4 sheet (spriteSize = 1/6 x 1/4), pinned as literals:
    // x = -(1/6), y = -(1/4), z = -((5 - frame % 6) / 6), w = -((frame / 6 % 4) / 4).
    private static readonly float4 Frame0 = new float4(-1f / 6f, -0.25f, -5f / 6f, 0f);
    private static readonly float4 Frame1 = new float4(-1f / 6f, -0.25f, -4f / 6f, 0f);
    private static readonly float4 Frame2 = new float4(-1f / 6f, -0.25f, -3f / 6f, 0f);
    private static readonly float4 Frame3 = new float4(-1f / 6f, -0.25f, -2f / 6f, 0f);
    private static readonly float4 Frame6 = new float4(-1f / 6f, -0.25f, -5f / 6f, -0.25f);
    private static readonly float4 Frame7 = new float4(-1f / 6f, -0.25f, -4f / 6f, -0.25f);
    private static readonly float4 Frame8 = new float4(-1f / 6f, -0.25f, -3f / 6f, -0.25f);

    private TestFrameWorld _frame;

    [SetUp]
    public void SetUp()
    {
        _frame = new TestFrameWorld();
        // AddSystem wires the system into its declared group via the [UpdateInGroup]
        // attribute — PresentationSystemGroup. TestFrameWorld pre-creates that group
        // but ticks nothing outside SimulationSystemGroup, so the group itself is
        // appended to the END of the simulation pass: the real frame order (full
        // simulation, then presentation), and a plain Tick() drives the whole frame.
        _frame.AddSystem<TextureAnimationSystem>();
        _frame.World
            .GetOrCreateSystemManaged<SimulationSystemGroup>()
            .AddSystemToUpdateList(_frame.World.GetOrCreateSystemManaged<PresentationSystemGroup>());
    }

    [TearDown]
    public void TearDown()
    {
        _frame.Dispose();
    }

    private Entity CreateAnimated(PlayTextureAnimation animation)
    {
        var e = _frame.Em.CreateEntity(
            typeof(TextureAnimationData),
            typeof(MaterialTextureSTData),
            typeof(TextureSheetConfig),
            typeof(PlayTextureAnimation));
        _frame.Em.SetComponentData(e, new TextureSheetConfig { FrameColumns = 6, FrameRows = 4 });
        _frame.Em.SetComponentData(e, animation);
        return e;
    }

    private Entity CreateStatic(int frameIndex)
    {
        var e = _frame.Em.CreateEntity(
            typeof(TextureAnimationData),
            typeof(MaterialTextureSTData),
            typeof(TextureSheetConfig));
        _frame.Em.SetComponentData(e, new TextureAnimationData { FrameIndex = frameIndex });
        _frame.Em.SetComponentData(e, new TextureSheetConfig { FrameColumns = 6, FrameRows = 4 });
        return e;
    }

    private void AssertST(Entity e, float4 expected, string because = null)
    {
        var st = _frame.Em.GetComponentData<MaterialTextureSTData>(e).Value;
        Assert.That(st.x, Is.EqualTo(expected.x).Within(Epsilon), because);
        Assert.That(st.y, Is.EqualTo(expected.y).Within(Epsilon), because);
        Assert.That(st.z, Is.EqualTo(expected.z).Within(Epsilon), because);
        Assert.That(st.w, Is.EqualTo(expected.w).Within(Epsilon), because);
    }

    [Test]
    public void StaticJob_AppliesOffsetForCurrentFrameIndex()
    {
        // Frame 7 of the 6x4 sheet: column (6 - 1) - (7 % 6) = 4, row (7 / 6) % 4 = 1.
        var e = CreateStatic(frameIndex: 7);

        _frame.Tick();

        AssertST(e, Frame7, "the static job must write the offset of the current FrameIndex");
        var animation = _frame.Em.GetComponentData<TextureAnimationData>(e);
        Assert.That(animation.Time, Is.EqualTo(0f), "the static job must not advance animation time");
        Assert.That(animation.FrameIndex, Is.EqualTo(7), "the static job must not advance the frame index");
    }

    [Test]
    public void AnimatedEntity_FirstCycle_WaitsThenInitializesOnFrameTime()
    {
        var e = CreateAnimated(new PlayTextureAnimation
        {
            StartFrame = 6,
            FramesCount = 3,
            FrameTime = 2 * TestFrameWorld.DeltaTime, // crossing exactly on tick 2
            Type = TextureAnimationType.Once
        });

        // Tick 1 — below FrameTime: only time accumulates, nothing is shown.
        _frame.Tick();
        var animation = _frame.Em.GetComponentData<TextureAnimationData>(e);
        Assert.That(animation.Time, Is.EqualTo(TestFrameWorld.DeltaTime).Within(Epsilon),
            "time accumulates while below FrameTime");
        AssertST(e, float4.zero, "ST stays untouched before FrameTime is reached");
        Assert.That(animation.FrameIndex, Is.EqualTo(0), "index untouched before init");
        Assert.That(_frame.Em.GetComponentData<PlayTextureAnimation>(e).Initialized, Is.False);

        // Tick 2 — first crossing: StartFrame is shown, the animation is initialized.
        _frame.Tick();
        animation = _frame.Em.GetComponentData<TextureAnimationData>(e);
        AssertST(e, Frame6, "the offset of StartFrame must be written on the first crossing");
        Assert.That(animation.FrameIndex, Is.EqualTo(7),
            "the index already advanced past the displayed StartFrame");
        Assert.That(animation.Time, Is.EqualTo(0f), "time resets at the crossing");
        Assert.That(_frame.Em.GetComponentData<PlayTextureAnimation>(e).Initialized, Is.True);
    }

    [Test]
    public void OnceAnimation_ShowsAllFrames_ThenRemovesComponentOnNextFrame()
    {
        var e = CreateAnimated(new PlayTextureAnimation
        {
            StartFrame = 6,
            FramesCount = 3,
            FrameTime = TestFrameWorld.DeltaTime / 2, // crossing on every tick
            Type = TextureAnimationType.Once
        });

        _frame.Tick();
        AssertST(e, Frame6, "frame 6 shown on tick 1");
        _frame.Tick();
        AssertST(e, Frame7, "frame 7 shown on tick 2");
        _frame.Tick();
        AssertST(e, Frame8, "frame 8 shown on tick 3");
        Assert.That(_frame.Em.GetComponentData<TextureAnimationData>(e).FrameIndex, Is.EqualTo(6),
            "the index wrapped back to StartFrame before the removal");

        Assert.That(_frame.Em.HasComponent<PlayTextureAnimation>(e), Is.True,
            "RemoveComponent is recorded into the BeginSim ECB — " +
            "the component survives until the playback at the start of the next frame");

        _frame.Tick();

        Assert.That(_frame.Em.HasComponent<PlayTextureAnimation>(e), Is.False,
            "the BeginSim ECB playback at the start of tick 4 removes the component");
        AssertST(e, Frame6,
            "after removal the entity falls into the static job, which writes the offset " +
            "of the wrapped FrameIndex — a cracked block keeps its last frame");
    }

    [Test]
    public void LoopAnimation_CyclesFramesAndNeverRemovesComponent()
    {
        var e = CreateAnimated(new PlayTextureAnimation
        {
            StartFrame = 1,
            FramesCount = 3,
            FrameTime = TestFrameWorld.DeltaTime / 2,
            Type = TextureAnimationType.Loop
        });

        _frame.Tick();
        AssertST(e, Frame1, "tick 1 shows StartFrame");
        _frame.Tick();
        AssertST(e, Frame2);
        _frame.Tick();
        AssertST(e, Frame3);
        _frame.Tick();
        AssertST(e, Frame1, "the cycle restarts at StartFrame");
        _frame.Tick();
        AssertST(e, Frame2);
        _frame.Tick();
        AssertST(e, Frame3);

        Assert.That(_frame.Em.HasComponent<PlayTextureAnimation>(e), Is.True,
            "Loop must never remove the component");
    }

    [Test]
    public void PingPongAnimation_BouncesBetweenBounds()
    {
        var e = CreateAnimated(new PlayTextureAnimation
        {
            StartFrame = 0,
            FramesCount = 3,
            FrameTime = TestFrameWorld.DeltaTime / 2,
            Type = TextureAnimationType.PingPong
        });

        // Shown frames per tick: 0,1,2,1 | 0,1,2,1 — each end of the range exactly once
        // per cycle; the index after a tick is the frame to be shown on the next one.
        var shown = new[] { Frame0, Frame1, Frame2, Frame1, Frame0, Frame1, Frame2, Frame1 };
        var indexAfterTick = new[] { 1, 2, 1, 0, 1, 2, 1, 0 };

        for (int i = 0; i < shown.Length; i++)
        {
            _frame.Tick();
            AssertST(e, shown[i], $"tick {i + 1}: wrong frame shown");
            Assert.That(_frame.Em.GetComponentData<TextureAnimationData>(e).FrameIndex,
                Is.EqualTo(indexAfterTick[i]), $"tick {i + 1}: wrong index after the tick");
        }

        var animation = _frame.Em.GetComponentData<TextureAnimationData>(e);
        Assert.That(animation.IndexDecrement, Is.False,
            "the direction must flip back to forward when the index bounces off StartFrame");
        Assert.That(_frame.Em.HasComponent<PlayTextureAnimation>(e), Is.True,
            "PingPong must never remove the component");
    }

    [Test]
    public void LargeDeltaTime_AdvancesExactlyOneFramePerTick()
    {
        var e = CreateAnimated(new PlayTextureAnimation
        {
            StartFrame = 0,
            FramesCount = 6,
            FrameTime = TestFrameWorld.DeltaTime / 4, // a tick overshoots FrameTime 4x
            Type = TextureAnimationType.Loop
        });

        _frame.Tick();
        var animation = _frame.Em.GetComponentData<TextureAnimationData>(e);
        Assert.That(animation.FrameIndex, Is.EqualTo(1),
            "a tick crossing several FrameTime intervals still advances exactly one frame");
        Assert.That(animation.Time, Is.EqualTo(0f),
            "time resets on the crossing — the system steps frame by frame, it does not catch up");
        AssertST(e, Frame0, "StartFrame was shown");
    }
}
