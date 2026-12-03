using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using XboxPcX.App.Services;
using XboxPcX.App.ViewModels;
using XboxPcX.Core.Infrastructure;

namespace XboxPcX.App.Views;

public partial class MainWindow : Window
{
    private GamepadService? _pad;
    private MainWindowViewModel? Vm => DataContext as MainWindowViewModel;

    public MainWindow()
    {
        InitializeComponent();
        AddHandler(KeyDownEvent, OnKey, RoutingStrategies.Tunnel);
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        if (Vm is not { } vm) return;
        ApplySettings(vm.Services.Settings.Current);
        vm.Services.Settings.Changed += ApplySettings;
        _pad = new GamepadService { Enabled = vm.Services.Settings.Current.ControllerEnabled };
        _pad.Pressed += OnPad;
        _pad.ConnectionChanged += c =>
        {
            vm.ControllerConnected = c;
            vm.Notify(c ? "Controller connected" : "Controller disconnected", c ? "Use the D-pad or left stick to move, A to select, B to go back." : "", ToastKind.Info);
        };
        vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(MainWindowViewModel.DialogVisible) && vm.DialogVisible)
                Avalonia.Threading.Dispatcher.UIThread.Post(() => this.FindControl<Button>("DialogConfirmButton")?.Focus(NavigationMethod.Directional));
        };
    }

    protected override void OnClosed(EventArgs e)
    {
        _pad?.Dispose();
        base.OnClosed(e);
    }

    private void ApplySettings(AppSettings s)
    {
        WindowState = s.Fullscreen ? WindowState.FullScreen : (WindowState == WindowState.FullScreen ? WindowState.Maximized : WindowState);
        Root.Classes.Set("anim", s.Animations);
        Pages.PageTransition = s.Animations
            ? new CompositePageTransition { PageTransitions = { new CrossFade(TimeSpan.FromMilliseconds(220)), new PageSlide(TimeSpan.FromMilliseconds(220), PageSlide.SlideAxis.Vertical) } }
            : null;
        if (_pad is not null) _pad.Enabled = s.ControllerEnabled;
    }

    private void ToggleFullscreen()
    {
        if (Vm is not { } vm) return;
        vm.Services.Settings.Update(s => s.Fullscreen = WindowState != WindowState.FullScreen);
    }

    private void OnKey(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.F11) { ToggleFullscreen(); e.Handled = true; }
        else if (e.Key == Key.Escape && Vm?.DialogVisible == true) { Vm.DialogCancel(); e.Handled = true; }
        else if (e.Key == Key.Escape && WindowState == WindowState.FullScreen) { ToggleFullscreen(); e.Handled = true; }
    }

    /// <summary>Xbox controller: D-pad/stick moves focus, A activates, B backs out, LB/RB switch sections.</summary>
    private void OnPad(PadButton b)
    {
        if (Vm?.Services.Settings.Current.ControllerSwapAB == true)
            b = b switch { PadButton.A => PadButton.B, PadButton.B => PadButton.A, _ => b };
        if (Vm is not { } vm || vm.IsLoading || !IsActive) return;
        var focused = FocusManager?.GetFocusedElement() as Control;
        switch (b)
        {
            case PadButton.LeftShoulder: if (!vm.DialogVisible) vm.NavigateRelative(-1); break;
            case PadButton.RightShoulder: if (!vm.DialogVisible) vm.NavigateRelative(1); break;
            case PadButton.B:
                if (vm.DialogVisible) vm.DialogCancel();
                else Nav.Focus(NavigationMethod.Directional);
                break;
            case PadButton.Back: ToggleFullscreen(); break;
            case PadButton.A: Activate(focused); break;
            case PadButton.Up or PadButton.Left: MoveFocus(focused, NavigationDirection.Previous); break;
            case PadButton.Down or PadButton.Right: MoveFocus(focused, NavigationDirection.Next); break;
        }
    }

    private void MoveFocus(Control? from, NavigationDirection dir)
    {
        // Inside the navigation rail, up/down changes the section like a console dashboard.
        if (from is ListBoxItem { Parent: ListBox list } && list == Nav)
        {
            if (dir == NavigationDirection.Previous && Nav.SelectedIndex > 0) Nav.SelectedIndex--;
            else if (dir == NavigationDirection.Next && Nav.SelectedIndex < Nav.ItemCount - 1) Nav.SelectedIndex++;
            (Nav.ContainerFromIndex(Nav.SelectedIndex) as Control)?.Focus(NavigationMethod.Directional);
            return;
        }
        var start = from ?? (IInputElement?)Nav;
        var next = start is null ? null : KeyboardNavigationHandler.GetNext(start, dir);
        if (next is Control c)
        {
            c.Focus(NavigationMethod.Directional);
            c.BringIntoView();
        }
    }

    private static void Activate(Control? c)
    {
        switch (c)
        {
            case Button button when button.IsEffectivelyEnabled:
                if (button.Command?.CanExecute(button.CommandParameter) == true) button.Command.Execute(button.CommandParameter);
                else button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                break;
            case ToggleButton toggle: toggle.IsChecked = !toggle.IsChecked; break;
            case ListBoxItem item: item.IsSelected = true; break;
            case ComboBox combo: combo.IsDropDownOpen = !combo.IsDropDownOpen; break;
        }
    }
}
