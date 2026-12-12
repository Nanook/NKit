using Avalonia;
using Avalonia.Dialogs;
using Avalonia.X11;
using NkdsUi.Services;
using ReactiveUI.Avalonia;
using System.Text;

namespace NkdsUi;

static class Program
{
    // Initialization code. Don't use any Avalonia, third-party APIs or any
    // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
    // yet and stuff might break.
    [STAThread]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    [System.Runtime.Versioning.SupportedOSPlatform("macos")]
    public static void Main(string[] args)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

        using SingleInstanceGuard guard = new SingleInstanceGuard();

        if (!guard.IsFirstInstance())
        {
            // Another instance is running - forward args and exit
            guard.SendArgsToRunningInstance(args);
            return;
        }

        // We are the first instance - start listening for args from future instances
        guard.StartListening(remoteArgs =>
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(async () =>
            {
                if (Avalonia.Application.Current is App app)
                {
                    await app.ProcessRemoteArgsAsync(remoteArgs);
                }
            });
        });

        BuildAvaloniaApp()
            .StartWithClassicDesktopLifetime(args);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    [System.Runtime.Versioning.SupportedOSPlatform("macos")]
    public static AppBuilder BuildAvaloniaApp()
    {
        AppBuilder builder = AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace()
            .UseReactiveUI(_ => { })
            .UseManagedSystemDialogs();

        // Use software rendering on Linux to prevent the owner window freezing after a
        // modal dialog closes - the EGL swapchain fails to present the final frame on
        // X11/XWayland with GPU rendering (Avalonia issue #22195, unfixed in 12.2.1).
        if (OperatingSystem.IsLinux())
            builder = builder.With(new X11PlatformOptions { RenderingMode = new[] { X11RenderingMode.Software } });

        return builder;
    }
}