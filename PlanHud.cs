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

/// <summary>
/// The plan down the left of the screen: one row per block with its missing parts. While a cursor is
/// on screen (Tab) each row gets an x, and long plans get page buttons. UI state lives on the UI thread.
/// </summary>
internal static class PlanHud
{
    private const int MessageSeconds = 8;
    private const int PageSize = 8;

    /// <summary>Raised on the UI thread; handlers must only queue work.</summary>
    public static Action<int>? RemoveClicked;
    public static Action? ClearClicked;

    private static Border? _panel;
    private static StackPanel? _stack;
    private static IReadOnlyList<PlanRow> _rows = [];
    private static string? _message;
    private static int _messageId;
    private static int _page;
    private static bool _interactive;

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
            _page = 0;
        Render();
    });

    public static void Hide() => Post(() =>
    {
        _messageId++;
        _rows = [];
        _message = null;
        _page = 0;
        _interactive = false;
        if (_panel?.Parent is Panel parent)
            parent.Children.Remove(_panel);
        _panel = null;
        _stack = null;
    });

    private static void Render()
    {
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
            int pages = (_rows.Count + PageSize - 1) / PageSize;
            _page = Math.Clamp(_page, 0, pages - 1);
            _stack.Children.Add(Text($"Build plan ({_rows.Count} block{(_rows.Count == 1 ? "" : "s")})", 16, Color.FromRgb(120, 210, 255), FontWeight.Bold));
            foreach (var row in _rows.Skip(_page * PageSize).Take(PageSize))
                _stack.Children.Add(Row(row));
            if (_interactive)
                _stack.Children.Add(Footer(pages));
            else if (_rows.Count > PageSize)
                _stack.Children.Add(Text($"+ {_rows.Count - PageSize} more (press Tab)", 13, Colors.LightGray, FontWeight.Normal));
        }
        if (_message != null)
            _stack.Children.Add(Text(_message, 14, Color.FromRgb(255, 215, 120), FontWeight.Normal));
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
        var bar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        if (pages > 1)
        {
            bar.Children.Add(Button("<", () => { _page--; Render(); }));
            bar.Children.Add(Text($"{_page + 1} / {pages}", 13, Colors.White, FontWeight.Normal));
            bar.Children.Add(Button(">", () => { _page++; Render(); }));
        }
        bar.Children.Add(Button("Clear all", () => ClearClicked?.Invoke()));
        return bar;
    }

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
        Canvas.SetLeft(_panel, 24);
        Canvas.SetTop(_panel, 160);
        layer.Children.Add(_panel);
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