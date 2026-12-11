using System;
using System.Collections;
using System.Collections.Generic;
using NUnit.Framework;
using Unity.Collections;
using Unity.Entities;
using UnityEngine;
using UnityEngine.SceneManagement;

/// <summary>
/// Shared infrastructure for PlayMode tests: real-scene loading, frame-based
/// waiting with timeouts, and a log watcher asserting no exceptions were
/// thrown by game systems during the run (ECS system exceptions do NOT fail
/// a UnityTest by themselves — this watcher is the safety net).
/// </summary>
public static class PlayModeTestSetup
{
    public const string GameScenePath = "Assets/Scenes/Arkanoid.unity";
    public const float DefaultTimeout = 10f;

    /// <summary>
    /// Ensures the game scene is loaded once and the game sits on a clean main-menu
    /// baseline. The ECS world lives for the whole play-mode session, so RELOADING
    /// the scene between tests must not be done: it re-triggers GameSystem.OnStartRunning
    /// (GameSettings disappears and reappears with the SubScene), which creates
    /// duplicate GameData singletons. Stale duplicates from a dirty session are
    /// destroyed defensively.
    /// </summary>
    public static IEnumerator EnsureGameSceneAndMainMenu()
    {
        Time.timeScale = 1f;

        if (SceneManager.GetActiveScene().path != GameScenePath)
        {
            var load = SceneManager.LoadSceneAsync(GameScenePath);
            while (load != null && !load.isDone)
                yield return null;
            // One frame for Awake/Start and the SubScene to start streaming.
            yield return null;
            yield return new WaitForFixedUpdate();
        }

        var em = World.EntityManager;

        yield return WaitFor(() => !em.CreateEntityQuery(typeof(GameStateData)).IsEmpty,
            "ECS world bootstrap (GameStateData created by GameSystem.OnStartRunning)");

        // Self-recovery: a dirty session (e.g. after a failed previous run) may hold
        // duplicate GameData singletons. Keep exactly one.
        var duplicates = em.CreateEntityQuery(typeof(GameData)).ToEntityArray(Allocator.Temp);
        for (int i = 1; i < duplicates.Length; i++)
            em.DestroyEntity(duplicates[i]);
        duplicates.Dispose();

        var stateQuery = em.CreateEntityQuery(typeof(GameStateData));
        if (stateQuery.GetSingleton<GameStateData>().CurrentState != ComponentType.ReadWrite<MainMenuState>())
        {
            GameSystem.ExitGame(em);
            yield return WaitFor(
                () => stateQuery.GetSingleton<GameStateData>().CurrentState == ComponentType.ReadWrite<MainMenuState>(),
                "return to MainMenuState via GameSystem.ExitGame");
        }
    }

    /// <summary>
    /// Polls the predicate once per frame until it holds or the timeout elapses.
    /// Fails the test with a clear message on timeout.
    /// </summary>
    public static IEnumerator WaitFor(Func<bool> predicate, string what, float timeout = DefaultTimeout)
    {
        var deadline = Time.realtimeSinceStartup + timeout;
        while (!predicate())
        {
            if (Time.realtimeSinceStartup > deadline)
                Assert.Fail($"Timed out after {timeout:0.#}s waiting for {what}");
            yield return null;
        }
    }

    /// <summary>The DefaultGameObjectInjectionWorld of the running scene, null-safe.</summary>
    public static World World => World.DefaultGameObjectInjectionWorld;

    /// <summary>
    /// StartGame, deterministically skip the GameStartState countdown (zeroing the
    /// timer every frame — GameStartSystem.OnStartRunning sets it to 2.0 on entry,
    /// so zeroing once before that is overwritten), wait for GameProcessState and
    /// for the spawn chain to materialize. Paddle and ball are recorded into the
    /// BeginSim ECB one/two frames AFTER GameProcessState becomes visible, so the
    /// waits are mandatory — asserting immediately races the spawn.
    /// Shared entry point for every PlayMode test class.
    /// </summary>
    public static IEnumerator StartGameAndWaitForSpawnChain()
    {
        var em = World.EntityManager;
        GameSystem.StartGame(em, 1);

        var stateQuery = em.CreateEntityQuery(typeof(GameStateData));
        var deadline = Time.realtimeSinceStartup + DefaultTimeout;

        while (true)
        {
            if (Time.realtimeSinceStartup > deadline)
                Assert.Fail("Timed out waiting for GameProcessState after StartGame");

            var gameState = stateQuery.GetSingleton<GameStateData>();
            if (gameState.CurrentState == ComponentType.ReadWrite<GameProcessState>())
                break;
            if (gameState.CurrentState == ComponentType.ReadWrite<GameStartState>())
            {
                gameState.StateTimer = 0f;
                stateQuery.SetSingleton(gameState);
            }
            yield return null;
        }

        yield return WaitFor(
            () => !em.CreateEntityQuery(typeof(PaddleData)).IsEmpty,
            "paddle to spawn (recorded into BeginSim ECB a frame after GameProcessState)");
        yield return WaitFor(
            () => !em.CreateEntityQuery(typeof(BallData)).IsEmpty,
            "ball to spawn (one frame after the paddle)");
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

/// <summary>
/// Captures error-level log messages for the duration of a test.
/// Dispose at the end of the test, then assert nothing was captured.
/// </summary>
public sealed class LogWatcher : IDisposable
{
    private readonly List<string> _messages = new List<string>();

    public LogWatcher()
    {
        Application.logMessageReceived += OnLogMessage;
    }

    private void OnLogMessage(string condition, string stackTrace, LogType type)
    {
        if (type == LogType.Error || type == LogType.Exception || type == LogType.Assert)
            _messages.Add($"{type}: {condition}\n{stackTrace}");
    }

    public IReadOnlyList<string> Messages => _messages;

    /// <summary>Fails the test if any error/exception was logged while watching.</summary>
    public void AssertNoErrors()
    {
        if (_messages.Count > 0)
            Assert.Fail($"{_messages.Count} error(s) logged during the test:\n{string.Join("\n---\n", _messages)}");
    }

    public void Dispose()
    {
        Application.logMessageReceived -= OnLogMessage;
    }
}
