using Keen.Game2.Client.GameSystems.PlayerControl;
using Keen.Game2.Simulation.GameSystems.Ownership;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.DCS.Scenes;
using SE2Core;

namespace SE2BuildPlanner.Game;

/// <summary>The plugin's one feature and its one game hook: the server scene's tick.</summary>
[FeatureDeclarations]
internal static class Hooks
{
    public static Feature Main = null!;

    private static Session? _plannedIn;
    private static IdentityId? _player;

    public static void Declare()
    {
        Main = Feature.Define("Build planner", f =>
            f.Postfix(typeof(Scene), "Tick", typeof(Hooks), nameof(AfterSceneTick)));
    }

    /// <summary>Engine thread, 1 Hz.</summary>
    public static void Tick() => Main.Run(() =>
    {
        PlannerInput.Attach();
        _player = Sessions.Client?.SessionComponents.TryGet<ClientPlayersSessionComponent>()?.LocalPlayerIdentity;
        if (Sessions.Server == null && _plannedIn != null)
        {
            _plannedIn = null; // the server tick resets the plan when it sees the next world
            PlanHud.Hide();
        }
        if (Sessions.Server == null || _player == null)
            PlannerInput.Commands.Clear(); // never replay an old click later
    });

    /// <summary>Server thread: the only place the planner touches inventories and queues.</summary>
    private static void AfterSceneTick(Scene __instance)
    {
        if (PlannerInput.Commands.IsEmpty)
            return;
        var server = Sessions.Server;
        if (server == null || !ReferenceEquals(server.Scene, __instance) || _player is not IdentityId player)
            return;
        if (!ReferenceEquals(_plannedIn, server))
        {
            _plannedIn = server;
            Planner.Reset();
        }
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