using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using XboxPcX.App.Services;
using XboxPcX.App.ViewModels;
using XboxPcX.App.Views;

namespace XboxPcX.App;

public partial class App : Application
{
    public static AppServices Services { get; set; } = null!;

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var vm = new MainWindowViewModel(Services);
            var window = new MainWindow { DataContext = vm };
            desktop.MainWindow = window;
            UiHost.Top = window;
            _ = vm.InitializeAsync();
        }
        base.OnFrameworkInitializationCompleted();
    }
}
