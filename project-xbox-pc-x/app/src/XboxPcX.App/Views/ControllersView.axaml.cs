using Avalonia.Controls;
using Avalonia.Input;
using XboxPcX.App.ViewModels;

namespace XboxPcX.App.Views;

public partial class ControllersView : UserControl
{
    public ControllersView()
    {
        InitializeComponent();
        // Keyboard test: watch keys at the window level while this page is shown (tunnel, so navigation still works).
        AttachedToVisualTree += (_, _) => TopLevel.GetTopLevel(this)?.AddHandler(KeyDownEvent, OnKey, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        DetachedFromVisualTree += (_, _) => TopLevel.GetTopLevel(this)?.RemoveHandler(KeyDownEvent, OnKey);
        var area = this.FindControl<Border>("MouseArea")!;
        area.PointerMoved += (_, e) => Set(m => m.MouseText = $"Mouse at {e.GetPosition(area).X:0}, {e.GetPosition(area).Y:0}");
        area.PointerPressed += (_, e) => Set(m => m.MouseText = $"{e.GetCurrentPoint(area).Properties.PointerUpdateKind} at {e.GetPosition(area).X:0}, {e.GetPosition(area).Y:0}");
        area.PointerWheelChanged += (_, e) => Set(m => m.MouseText = $"Wheel {e.Delta.Y:+0;-0}");
    }

    private void OnKey(object? sender, KeyEventArgs e) => Set(m => m.KeyboardText = $"Last key: {e.Key}{(e.KeyModifiers != KeyModifiers.None ? $" (+{e.KeyModifiers})" : "")}");
    private void Set(Action<ControllersViewModel> a) { if (DataContext is ControllersViewModel vm) a(vm); }
}
