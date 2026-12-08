using System.Reflection;
using HarmonyLib;
using Keen.Game2.Client.GameSystems.PlayerControl;
using Keen.Game2.Game.SessionComponents;
using Keen.Game2.Simulation.GameSystems.Ownership;
using Keen.Game2.Simulation.RuntimeSystems.CoreScenes;
using Keen.Game2.Simulation.RuntimeSystems.Saves;
using Keen.VRage.Core;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.DCS.Scenes;
using Keen.VRage.Library.Filesystem.StorageManagers;
using Keen.VRage.Library.Utils;
using SE2Core;

namespace SE2BuildPlanner.Game;

/// <summary>
/// Two features: the planner (one hook, the server scene's tick) and saving the plan (one hook, the
/// game's "save finished" notice). If an update breaks saving, planning keeps working.
/// </summary>
[FeatureDeclarations]
internal static class Hooks
{
    public static Feature Main = null!, Saving = null!;

    private static MethodBase? _sceneTick, _saveCompleted;

    private static Session? _plannedIn;
    private static Session? _loadedFor;
    private static volatile IReadOnlyList<SavedEntry>? _restore;
    private static Task _writes = Task.CompletedTask;
    private static IdentityId? _player;
    private static volatile bool _tickBroken;

    public static void Declare()
    {
        Main = Feature.Define("Build planner", f => _sceneTick = f.NeedMethod(typeof(Scene), "Tick"));
        Saving = Feature.Define("Plan saved with the world", f =>
            _saveCompleted = f.NeedMethod(typeof(SaveSessionComponent), "NotifyClientSaveCompletedAsync"), Main);
    }

    /// <summary>
    /// Installs the hooks, once, after the features are checked. They are plain postfixes on purpose, not
    /// f.Postfix: that also adds a Harmony finalizer, and a finalizer on Scene.Tick cuts the stack trace of
    /// every exception the game or another plugin throws during a frame. Our own code catches its own errors.
    /// </summary>
    public static void Install(Harmony harmony)
    {
        if (Main.On)
            harmony.Patch(_sceneTick, postfix: new HarmonyMethod(typeof(Hooks), nameof(AfterSceneTick)));
        if (Saving.On)
            harmony.Patch(_saveCompleted, postfix: new HarmonyMethod(typeof(Hooks), nameof(AfterSave)));
        foreach (var method in new[] { _sceneTick, _saveCompleted })
            if (method != null && Harmony.GetPatchInfo(method) is { } info)
                Log.Write($"Hooked {method.DeclaringType?.Name}.{method.Name} (postfix {info.Postfixes.Count(x => x.owner == harmony.Id)}, finalizer {info.Finalizers.Count(x => x.owner == harmony.Id)}).");
    }

    /// <summary>Engine thread, 1 Hz.</summary>
    public static void Tick()
    {
        Main.Run(() =>
        {
            PlannerInput.Attach();
            _player = Sessions.Client?.SessionComponents.TryGet<ClientPlayersSessionComponent>()?.LocalPlayerIdentity;
            if (_plannedIn != null && !ReferenceEquals(_plannedIn, Sessions.Server))
            {
                _plannedIn = null; // the server tick resets the plan when it sees the next world
                PlanHud.Hide();
            }
            if (Sessions.Server == null || _player == null)
                PlannerInput.Commands.Clear(); // never replay an old click later
        });
        Saving.Run(LoadSavedPlan);
    }

    /// <summary>Once per loaded world: read the plan that belongs to the save it was loaded from.</summary>
    private static void LoadSavedPlan()
    {
        var server = Sessions.Server;
        if (server == null)
        {
            _loadedFor = null;
            _restore = null;
            return;
        }
        if (ReferenceEquals(_loadedFor, server) || WorldOf(server) is not { } world)
            return;
        // The game fills this in at the very end of loading, so null means "still loading" or "never saved".
        // Keep asking: giving up here would lose the stored plan at the next save.
        if (world.SaveContainerId is not ContainerId save)
            return;
        _loadedFor = server;
        var entries = PlanStore.Load(save.ToString(), world.SaveBackupId?.Id);
        Log.Write($"Saved plan for this world: {entries.Count} block(s).");
        if (entries.Count > 0)
            _restore = entries;
    }

    private static WorldSessionComponent? WorldOf(Session session)
    {
        if (Singleton<VRageCore>.Instance.Engine?.Scene?.UserObject is not GameCoreScene scene)
            return null;
        foreach (var entity in scene.Entities)
            if (entity.TryGet<WorldSessionComponent>() is { } world && ReferenceEquals(world.OwnedSession, session))
                return world;
        return null;
    }

    /// <summary>Runs for manual saves and autosaves, after the game has written the save.</summary>
    private static void AfterSave(Session session, ContainerId containerId, BackupId? backupId) =>
        Saving.Run(() => SavePlan(session, containerId, backupId));

    private static void SavePlan(Session session, ContainerId containerId, BackupId? backupId)
    {
        if (!ReferenceEquals(session, Sessions.Server))
            return;
        bool planned = ReferenceEquals(_plannedIn, session);
        if (!ReferenceEquals(_loadedFor, session))
        {
            // The stored plan hasn't been read yet. With nothing planned here, writing would only wipe it.
            if (!planned)
                return;
            _loadedFor = session; // first save of a new world: what was planned here is the plan
        }
        string world = containerId.ToString();
        string? backup = backupId?.Id;
        // A restore still waiting for its tick is the current plan. Until the planner has run in this world,
        // its snapshot still belongs to the previous one.
        var plan = _restore ?? (planned ? Planner.Snapshot : []);
        // One after the other, so a slow older write can't land on top of a newer one.
        _writes = _writes.ContinueWith(_ =>
        {
            try
            {
                PlanStore.Save(world, backup, plan);
                Log.Write($"Plan saved ({plan.Count} block(s), {backup ?? "main save"}).");
            }
            catch (Exception ex) { Log.Write($"Could not save the plan: {ex.Message}"); }
        }, TaskScheduler.Default);
    }

    /// <summary>Server thread: the only place the planner touches inventories and queues.</summary>
    private static void AfterSceneTick(Scene __instance)
    {
        // Runs for every scene, every tick: leave at once when there is nothing to do. The check is guarded
        // too, because it is the first use of PlannerInput and nothing may ever escape into the game's tick.
        if (_tickBroken)
            return;
        try
        {
            if (PlannerInput.Commands.IsEmpty && _restore == null)
                return;
        }
        catch (Exception ex)
        {
            _tickBroken = true;
            Log.Write($"Planner input unavailable, planner stopped: {ex}");
            return;
        }
        Main.Run(() => ProcessRequests(__instance));
    }

    private static void ProcessRequests(Scene scene)
    {
        var server = Sessions.Server;
        if (server == null || !ReferenceEquals(server.Scene, scene))
            return;
        if (!ReferenceEquals(_plannedIn, server))
        {
            _plannedIn = server;
            Planner.Reset();
        }
        if (_restore is { } saved)
        {
            try { Planner.Restore(saved); }
            catch (Exception ex) { Log.Write($"Could not restore the plan: {ex}"); }
            _restore = null;
        }
        if (_player is not IdentityId player)
            return;
        while (PlannerInput.Commands.TryDequeue(out var request))
        {
            // One failing click must not switch the whole planner off.
            try { Planner.Execute(server, request, player); }
            catch (Exception ex)
            {
                Log.Write($"{request.Command} failed: {ex}");
                Planner.Publish("That didn't work (error written to the plugin log).");
            }
        }
    }
}
