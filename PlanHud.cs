using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using SE2Core;

namespace SE2BuildPlanner;

/// <summary>One planned block on the HUD.</summary>
internal sealed record PlanRow(int Id, string Name, string Parts);

/// <summary>Where the list sits and whether it is folded. Saved as hud.json in the plugin's data folder.</summary>
internal sealed class HudSettings
{
    /// <summary>Left and top edge as a share of the screen (0..1), so a new resolution keeps the spot. Null: default.</summary>
    public double? Left { get; set; }
    public double? Top { get; set; }
    public bool Collapsed { get; set; }
}

/// <summary>
/// The plan on screen: one row per block with its missing parts. While a cursor is on screen (Tab) each
/// row gets an x, the title can be dragged to move the list, and buttons fold it, page it, reset its
/// position and clear the plan. UI state lives on the UI thread.
/// </summary>
internal static class PlanHud
{
    private const int MessageSeconds = 8;
    private const int PageSize = 8;
    private const double DefaultLeft = 24, DefaultTop = 160; // pixels, where 0.2 always put it
    private const double KeepVisible = 60;                     // pixels of the list that stay on screen

    /// <summary>Raised on the UI thread; handlers must only queue work.</summary>
    public static Action<int>? RemoveClicked;
    public static Action? ClearClicked;

    /// <summary>The plugin's data folder, set at startup.</summary>
    public static string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SpaceEngineers2", "BuildPlanner");

    private static Border? _panel;
    private static StackPanel? _stack;
    private static Control? _layer;
    private static IReadOnlyList<PlanRow> _rows = [];
    private static string? _message;
    private static int _messageId;
    private static int _page;
    private static bool _interactive;
    private static HudSettings? _settings;

    // Dragging: pointer and list position when the drag started. The rows aren't rebuilt mid-drag, or the
    // title under the pointer would be replaced and the drag lost.
    private static Point? _dragFrom;
    private static Point _dragStart;
    private static bool _renderPending;

    private static HudSettings Settings => _settings ??= LoadSettings();

    public static void Show(IReadOnlyList<PlanRow> rows, string? message) => Post(() =>
    {
        _rows = rows;
        if (message != null)
        {
            _message = message;
            int id = ++_messageId;
            DispatcherTimer.RunOnce(() => Guard(() =>
            {
                if (id != _messageId)
                    return;
                _message = null;
                Render();
            }), TimeSpan.FromSeconds(MessageSeconds));
        }
        Render();
    });

    public static void SetInteractive(bool interactive) => Post(() =>
    {
        _interactive = interactive;
        if (!interactive)
        {
            _page = 0;
            EndDrag();
        }
        Render();
    });

    public static void Hide() => Post(() =>
    {
        _messageId++;
        _rows = [];
        _message = null;
        _page = 0;
        _interactive = false;
        _dragFrom = null;
        if (_panel?.Parent is Panel parent)
            parent.Children.Remove(_panel);
        _panel = null;
        _stack = null;
        _layer = null;
    });

    private static void Render()
    {
        if (_dragFrom != null)
        {
            _renderPending = true;
            return;
        }
        _renderPending = false;
        if (_rows.Count == 0 && _message == null)
        {
            if (_panel != null)
                _panel.IsVisible = false;
            return;
        }
        if (!EnsurePanel())
            return;
        _panel!.IsVisible = true;
        _panel.IsHitTestVisible = _interactive;
        _stack!.Children.Clear();
        if (_rows.Count > 0)
        {
            _stack.Children.Add(Title());
            if (!Settings.Collapsed)
            {
                int pages = (_rows.Count + PageSize - 1) / PageSize;
                _page = Math.Clamp(_page, 0, pages - 1);
                foreach (var row in _rows.Skip(_page * PageSize).Take(PageSize))
                    _stack.Children.Add(Row(row));
                if (_interactive)
                    _stack.Children.Add(Footer(pages));
                else if (_rows.Count > PageSize)
                    _stack.Children.Add(Text($"+ {_rows.Count - PageSize} more (press Tab)", 13, Colors.LightGray, FontWeight.Normal));
            }
            else if (_interactive)
                _stack.Children.Add(Footer(1));
        }
        if (_message != null)
            _stack.Children.Add(Text(_message, 14, Color.FromRgb(255, 215, 120), FontWeight.Normal));
        Place();
    }

    /// <summary>The title line. With Tab open it is the drag handle and carries the fold button.</summary>
    private static Control Title()
    {
        string text = $"Build plan ({_rows.Count} block{(_rows.Count == 1 ? "" : "s")})";
        var title = new DockPanel { Background = Brushes.Transparent }; // transparent, not null, so it can be grabbed
        if (_interactive)
        {
            var fold = Button(Settings.Collapsed ? "+" : "−", ToggleCollapsed);
            fold.Margin = new Thickness(0, 0, 8, 0);
            DockPanel.SetDock(fold, Dock.Left);
            title.Children.Add(fold);
            var hint = Text("drag to move", 11, Color.FromRgb(140, 160, 180), FontWeight.Normal);
            hint.VerticalAlignment = VerticalAlignment.Center;
            hint.Margin = new Thickness(10, 0, 0, 0);
            DockPanel.SetDock(hint, Dock.Right);
            title.Children.Add(hint);
            title.PointerPressed += StartDrag;
            title.PointerMoved += Drag;
            title.PointerReleased += (_, e) => { e.Handled = true; EndDrag(); };
            title.PointerCaptureLost += (_, _) => EndDrag();
        }
        title.Children.Add(Text(text, 16, Color.FromRgb(120, 210, 255), FontWeight.Bold));
        return title;
    }

    private static Control Row(PlanRow row)
    {
        var texts = new StackPanel();
        texts.Children.Add(Text(row.Name, 14, Colors.White, FontWeight.SemiBold));
        texts.Children.Add(Text(row.Parts, 12, Color.FromRgb(190, 200, 210), FontWeight.Normal));
        var dock = new DockPanel();
        if (_interactive)
        {
            int id = row.Id;
            var remove = Button("×", () => RemoveClicked?.Invoke(id));
            remove.Margin = new Thickness(0, 0, 8, 0);
            DockPanel.SetDock(remove, Dock.Left);
            dock.Children.Add(remove);
        }
        dock.Children.Add(texts);
        return dock;
    }

    private static Control Footer(int pages)
    {
        var bar = new WrapPanel { Orientation = Orientation.Horizontal };
        void Add(Control c) { c.Margin = new Thickness(0, 0, 8, 4); bar.Children.Add(c); }
        if (pages > 1)
        {
            Add(Button("<", () => { _page--; Render(); }));
            Add(Text($"{_page + 1} / {pages}", 13, Colors.White, FontWeight.Normal));
            Add(Button(">", () => { _page++; Render(); }));
        }
        Add(Button("Clear all", () => ClearClicked?.Invoke()));
        if (Settings.Left != null || Settings.Top != null)
            Add(Button("Reset position", ResetPosition));
        return bar;
    }

    // ---- moving and folding ------------------------------------------------------------------

    private static void StartDrag(object? sender, PointerPressedEventArgs e)
    {
        if (_panel == null || _layer == null || !e.GetCurrentPoint(_layer).Properties.IsLeftButtonPressed)
            return;
        e.Handled = true;
        _dragFrom = e.GetPosition(_layer);
        _dragStart = new Point(Canvas.GetLeft(_panel), Canvas.GetTop(_panel));
        e.Pointer.Capture(sender as IInputElement);
    }

    private static void Drag(object? sender, PointerEventArgs e)
    {
        if (_dragFrom is not Point from || _panel == null || _layer == null)
            return;
        e.Handled = true;
        var now = e.GetPosition(_layer);
        SetPixels(_dragStart.X + now.X - from.X, _dragStart.Y + now.Y - from.Y);
    }

    private static void EndDrag()
    {
        if (_dragFrom == null)
            return;
        _dragFrom = null;
        if (_panel != null && Size() is { } size)
        {
            Settings.Left = Canvas.GetLeft(_panel) / size.Width;
            Settings.Top = Canvas.GetTop(_panel) / size.Height;
            SaveSettings();
        }
        if (_renderPending)
            Render();
    }

    private static void ResetPosition()
    {
        Settings.Left = Settings.Top = null;
        SaveSettings();
        Render();
    }

    private static void ToggleCollapsed()
    {
        Settings.Collapsed = !Settings.Collapsed;
        SaveSettings();
        Render();
    }

    /// <summary>Puts the list where the settings say, kept on screen if the resolution changed.</summary>
    private static void Place()
    {
        if (_panel == null)
            return;
        var size = Size();
        double left = Settings.Left is double l && size != null ? l * size.Value.Width : DefaultLeft;
        double top = Settings.Top is double t && size != null ? t * size.Value.Height : DefaultTop;
        SetPixels(left, top);
    }

    private static void SetPixels(double left, double top)
    {
        if (Size() is { } size)
        {
            left = Math.Clamp(left, 0, Math.Max(0, size.Width - KeepVisible));
            top = Math.Clamp(top, 0, Math.Max(0, size.Height - KeepVisible));
        }
        Canvas.SetLeft(_panel!, left);
        Canvas.SetTop(_panel!, top);
    }

    private static Size? Size()
    {
        var bounds = _layer?.Bounds.Size ?? default;
        return bounds.Width > 100 && bounds.Height > 100 ? bounds : null;
    }

    private static HudSettings LoadSettings()
    {
        try
        {
            string path = Path.Combine(Folder, "hud.json");
            if (File.Exists(path))
            {
                var loaded = JsonSerializer.Deserialize<HudSettings>(File.ReadAllText(path)) ?? new();
                // A hand-edited file may hold anything: keep shares of the screen between 0 and 1.
                if (loaded.Left is double l) loaded.Left = Math.Clamp(l, 0, 1);
                if (loaded.Top is double t) loaded.Top = Math.Clamp(t, 0, 1);
                return loaded;
            }
        }
        catch (Exception ex) { Log.Write($"hud.json unreadable, using defaults: {ex.Message}"); }
        return new HudSettings();
    }

    private static void SaveSettings()
    {
        try
        {
            Directory.CreateDirectory(Folder);
            File.WriteAllText(Path.Combine(Folder, "hud.json"), JsonSerializer.Serialize(Settings, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) { Log.Write($"Could not save hud.json: {ex.Message}"); }
    }

    // ---- building blocks ---------------------------------------------------------------------

    // A plain Border, not the game's themed Button, which draws at a fixed size.
    private static Border Button(string label, Action click)
    {
        var button = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(220, 120, 40, 40)),
            Padding = new Thickness(8, 2),
            VerticalAlignment = VerticalAlignment.Top,
            Child = Text(label, 14, Colors.White, FontWeight.Bold),
        };
        button.PointerPressed += (_, e) =>
        {
            e.Handled = true;
            Post(click); // the click rebuilds the rows, so let this event finish first
        };
        return button;
    }

    private static void Post(Action action) => Dispatcher.UIThread.Post(() => Guard(action));

    private static void Guard(Action action)
    {
        try { action(); }
        catch (Exception ex) { Log.Write($"HUD error: {ex}"); }
    }

    private static bool EnsurePanel()
    {
        if (_panel?.Parent != null)
            return true;
        var window = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        var layer = window == null ? null : OverlayLayer.GetOverlayLayer(window);
        if (layer == null)
        {
            Log.Write("HUD: no overlay layer yet.");
            return false;
        }
        _stack = new StackPanel { Spacing = 6 };
        _panel = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(190, 8, 14, 22)),
            Padding = new Thickness(12, 8),
            MaxWidth = 380,
            Child = _stack,
        };
        _layer = layer;
        layer.Children.Add(_panel);
        Place();
        return true;
    }

    private static TextBlock Text(string text, double size, Color color, FontWeight weight) => new()
    {
        Text = text,
        FontSize = size,
        FontWeight = weight,
        Foreground = new SolidColorBrush(color),
        TextWrapping = TextWrapping.Wrap,
    };
}
