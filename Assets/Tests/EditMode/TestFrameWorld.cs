using System;
using System.Collections.Generic;
using Unity.Core;
using Unity.Entities;

/// <summary>
/// Reusable test world that assembles a minimal frame matching the real game frame:
/// SimulationSystemGroup with its Begin/End ECB bookends, its stock child groups and
/// the game's custom group topology (GameState → GameInput → BallBlockPaddle → PowerUps).
/// Game systems are placed by their own [UpdateInGroup] attribute via <see cref="AddSystem{T}"/> —
/// the same attribute-driven wiring the engine performs at startup
/// (DefaultWorldInitialization.AddSystemsToRootLevelSystemGroups).
/// All game groups are pre-created so that cross-group [UpdateAfter] attributes
/// (e.g. BallBlockPaddleSystemGroup after GameInputSystemGroup) resolve in every
/// test world instead of being silently dropped by the sorter with a warning.
/// A single <see cref="Tick"/> call advances the world one full frame —
/// ECB playback, system ordering and event lifecycle happen exactly as in the real game.
/// </summary>
public sealed class TestFrameWorld : IDisposable
{
    public const float DeltaTime = 1f / 60f;

    public readonly World World;
    public EntityManager Em;

    private readonly SimulationSystemGroup _simulation;
    private double _elapsed;

    public TestFrameWorld()
    {
        World = new World("TestFrameWorld");
        Em = World.EntityManager;
        World.SetTime(new TimeData(0, DeltaTime));

        _simulation = World.GetOrCreateSystemManaged<SimulationSystemGroup>();

        // Stock frame skeleton (all types from the Entities package, not the game).
        // BeginSim ECB plays back at the START of a frame (single-frame entities
        // recorded last frame die here), EndSim ECB at the END (the flush for
        // everything recorded this frame). FixedStep must exist because game groups
        // declare [UpdateAfter(FixedStepSimulationSystemGroup)].
        _simulation.AddSystemToUpdateList(World.GetOrCreateSystem<BeginSimulationEntityCommandBufferSystem>());
        _simulation.AddSystemToUpdateList(World.GetOrCreateSystem<EndSimulationEntityCommandBufferSystem>());
        _simulation.AddSystemToUpdateList(World.GetOrCreateSystem<FixedStepSimulationSystemGroup>());
        _simulation.AddSystemToUpdateList(World.GetOrCreateSystem<VariableRateSimulationSystemGroup>());
        _simulation.AddSystemToUpdateList(World.GetOrCreateSystemManaged<LateSimulationSystemGroup>());

        // The game's group topology, pre-created for every test world. AddSystem<T>
        // reuses these instances (GetOrCreate is idempotent), so tests only add leaf
        // systems. Pre-creating all groups keeps every [UpdateAfter] target present —
        // otherwise the sorter silently drops cross-group ordering and warns.
        _simulation.AddSystemToUpdateList(World.GetOrCreateSystemManaged<GameStateSystemGroup>());
        _simulation.AddSystemToUpdateList(World.GetOrCreateSystemManaged<GameInputSystemGroup>());
        _simulation.AddSystemToUpdateList(World.GetOrCreateSystemManaged<BallBlockPaddleSystemGroup>());
        _simulation.AddSystemToUpdateList(World.GetOrCreateSystemManaged<PowerUpsSystemGroup>());
    }

    /// <summary>
    /// Creates the system and appends it to the group declared by its [UpdateInGroup]
    /// attribute, creating that group (and its ancestors) on demand.
    /// Systems without the attribute go to SimulationSystemGroup — same fallback
    /// the engine uses in DefaultWorldInitialization.
    /// The group sorts itself on the next update.
    /// </summary>
    public SystemHandle AddSystem<T>() where T : unmanaged, ISystem
        => AddSystem(typeof(T));

    public SystemHandle AddSystem(Type systemType)
    {
        var handle = World.GetOrCreateSystem(systemType);
        var group = EnsureGroupFor(systemType);
        group.AddSystemToUpdateList(handle);
        return handle;
    }

    private ComponentSystemGroup EnsureGroupFor(Type systemType)
    {
        var attrs = TypeManager.GetSystemAttributes(systemType, typeof(UpdateInGroupAttribute));
        return attrs.Length > 0
            ? EnsureGroupCreated(((UpdateInGroupAttribute)attrs[0]).GroupType, new HashSet<Type>())
            : _simulation;
    }

    private ComponentSystemGroup EnsureGroupCreated(Type groupType, HashSet<Type> guard)
    {
        var attrs = TypeManager.GetSystemAttributes(groupType, typeof(UpdateInGroupAttribute));

        // Groups without [UpdateInGroup] — the attribute-less roots (Initialization,
        // Simulation, Presentation and any custom roots) — are created but wired
        // nowhere: nothing ticks them in EditMode tests; the test author decides
        // whether that's meaningful. SimulationSystemGroup resolves to the instance
        // created in the constructor.
        if (attrs.Length == 0)
            return (ComponentSystemGroup)World.GetOrCreateSystemManaged(groupType);

        if (!guard.Add(groupType))
            throw new InvalidOperationException($"Cyclic [UpdateInGroup] chain involving {groupType}");

        var parent = EnsureGroupCreated(((UpdateInGroupAttribute)attrs[0]).GroupType, guard);
        var group = (ComponentSystemGroup)World.GetOrCreateSystemManaged(groupType);
        parent.AddSystemToUpdateList(group); // idempotent: duplicates are filtered
        return group;
    }

    /// <summary>Advances the world exactly one frame (one full SimulationSystemGroup pass).</summary>
    public void Tick()
    {
        _elapsed += DeltaTime;
        World.SetTime(new TimeData(_elapsed, DeltaTime));
        _simulation.Update();
    }

    public void Dispose()
    {
        if (World != null && World.IsCreated)
            World.Dispose();
    }
}
