using Avalonia;
using XboxPcX.App.Services;

namespace XboxPcX.App;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        AppServices services;
        try
        {
            services = AppServices.Create();
        }
        catch (Exception ex)
        {
            // Nothing is set up yet: write the error next to the exe as a last resort.
            File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "startup-error.txt"), ex.ToString());
            return 1;
        }
        App.Services = services;
        if (HeadlessCommands.TryRun(args, services, out var code))
        {
            services.Shutdown();
            return code;
        }
        try
        {
            return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        catch (Exception ex)
        {
            services.Crash.Write(ex, "Main");
            return 1;
        }
        finally
        {
            services.Shutdown();
        }
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
