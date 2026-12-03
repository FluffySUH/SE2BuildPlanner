using System.Collections.Concurrent;
using Keen.VRage.Core;
using Keen.VRage.Core.Input;
using Keen.VRage.Core.Platform;
using Keen.VRage.DCS.Components;
using Keen.VRage.Input;
using Keen.VRage.Input.EngineComponents;
using Keen.VRage.Library.Utils;
using SE2Core;

namespace SE2BuildPlanner.Game;

internal enum PlannerCommand { Use, UseAll, Craft, Deposit, Clear, Remove }

internal readonly record struct PlannerRequest(PlannerCommand Command, int EntryId = 0);

/// <summary>
/// Turns right-clicks into planner commands, but only when the game did nothing with that click.
/// A press is held for one input frame; if the game dispatches one of its own right-click actions
/// (delete block, aim, drill, ...) in that frame the press is dropped.
/// </summary>
internal static class PlannerInput
{
    public static readonly ConcurrentQueue<PlannerRequest> Commands = new();

    private static readonly DigitalInput PlanKey = PluginKeys.Get("plan", "Mouse::Right");
    private static readonly DigitalInput ShiftKey = PluginKeys.Get("craftModifier", "Keyboard::Shift");
    private static readonly DigitalInput ControlKey = PluginKeys.Get("allModifier", "Keyboard::Control");
    private static readonly DigitalInput AltKey = PluginKeys.Get("depositModifier", "Keyboard::Alt");

    // Stock actions bound to the right mouse button (ActionControlMapping.def, 4.0.0). ToolSecondary is
    // left out on purpose: the game dispatches it for every held tool, even welders, which ignore it.
    // Planner.Execute checks the held tool instead. DepositNonEssentialItems (Alt) is left out too: the
    // game fills the clicked block itself, then the planner stores the rest across the network.
    private static readonly HashSet<Guid> StockRightClick = new[]
    {
        "b652e273-94dd-40a8-b8c9-4fe59610fdb4", // ShootSecondary
        "0e386bb0-f6b2-474f-968d-bd346683eb77", // DeleteBlock
        "cb75a606-2ec5-4b56-af7b-35d0ea9f7bed", // UseItem
        "4a3d5a12-1c80-4693-b18c-c4530212cde2", // PickPaintColor
        "2e5c11ee-6b15-4225-983c-8b91e9ec5d38", // TerrainSculptorSecondary
        "d12f65cd-e3c8-4ef6-8483-2752a8286525", // PickVoxelMaterial
        "571669cd-d93f-4e81-b471-4a2ffc84c4be", // WaterEditSecondary
        "d3b4c943-6020-4134-bb91-5d91f59709b0", // WaterSlicePlacerCancel
        "a329c46d-2583-4929-b695-3526980b4f7b", // PartialGridCopyCancel
        "ca496a3b-aa24-4054-9641-e0f2f16cdab1", // CancelBlueprintCreation
        "746e1125-883f-494a-a20a-53de11e731ab", // CancelScreenshot
        "39769de3-8d50-49ba-a198-96e364ac7a3f", // AddMarker
        "eefa4672-f54a-4c29-a85c-9eb1001e908f", // ItemTransferDrop
    }.Select(Guid.Parse).ToHashSet();

    private static InputDeviceManager? _devices;
    private static GameInputProcessorComponent? _processor;
    private static bool _wasDown;
    private static bool _cursor;
    private static PlannerCommand? _pending;

    /// <summary>Engine thread. Safe to call repeatedly.</summary>
    public static void Attach()
    {
        if (_devices != null)
            return;
        var engine = Singleton<VRageCore>.Instance.Engine;
        var processor = engine?.TryGet<GameInputProcessorComponent>();
        var devices = engine?.TryGet<InputEngineComponent>()?.DeviceManager;
        if (processor == null || devices == null)
            return;
        _processor = processor;
        _devices = devices;
        processor.ActionDispatched += OnActionDispatched;
        devices.OnBeforeProcessInput += OnBeforeProcessInput;
        PlanHud.RemoveClicked = id => Commands.Enqueue(new PlannerRequest(PlannerCommand.Remove, id));
        PlanHud.ClearClicked = () => Commands.Enqueue(new PlannerRequest(PlannerCommand.Clear));
        Log.Write("Input attached.");
    }

    public static void Detach()
    {
        if (_devices != null)
            _devices.OnBeforeProcessInput -= OnBeforeProcessInput;
        if (_processor != null)
            _processor.ActionDispatched -= OnActionDispatched;
        _devices = null;
        _processor = null;
    }

    private static void OnActionDispatched(ActionMapping mapping, ControlActivation activation)
    {
        if (_pending == null || !StockRightClick.Contains(mapping.Action.Guid))
            return;
        Log.Write($"Right-click left to the game ({mapping.Action.Name}).");
        _pending = null;
    }

    private static void OnBeforeProcessInput(InputDeviceManager manager) => Hooks.Main.Run(() =>
    {
        if (_pending is PlannerCommand ready)
        {
            _pending = null;
            Commands.Enqueue(new PlannerRequest(ready));
        }
        // Tab (the inventory) and other in-world screens show the cursor: make the list clickable then.
        bool cursor = Sessions.Server != null && CursorShown();
        if (cursor != _cursor)
        {
            _cursor = cursor;
            PlanHud.SetInteractive(cursor);
        }
        var mouse = manager.Mouse;
        var keyboard = manager.Keyboard;
        if (mouse == null || keyboard == null)
            return;
        bool down = (PlanKey.Id.ToString()!.Contains("Mouse") ? mouse : keyboard).GetDigitalState(PlanKey);
        bool pressed = down && !_wasDown;
        _wasDown = down;
        if (!pressed || Sessions.Server == null || Sessions.Client == null || !PlayingWithoutMenu())
            return;
        bool shift = keyboard.GetDigitalState(ShiftKey), control = keyboard.GetDigitalState(ControlKey);
        _pending = shift && control ? PlannerCommand.Clear
                 : keyboard.GetDigitalState(AltKey) ? PlannerCommand.Deposit
                 : shift ? PlannerCommand.Craft
                 : control ? PlannerCommand.UseAll
                 : PlannerCommand.Use;
    });

    private static bool CursorShown() => Singleton<VRageCore>.Instance.Engine.Single<IPlatformWindows>().Window.ShowCursor;

    private static bool PlayingWithoutMenu()
    {
        var window = Singleton<VRageCore>.Instance.Engine.Single<IPlatformWindows>().Window;
        return window.IsActive && !window.ShowCursor;
    }
}