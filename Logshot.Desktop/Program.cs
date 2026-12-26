using System;
using Avalonia;

namespace Logshot.Desktop;

sealed class Program
{
    // Initialization code. Don't use any Avalonia, third-party APIs or any
    // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
    // yet and stuff might break.
    [STAThread]
    public static void Main(string[] args)
    {
        global::Logshot.ViewModels.MainViewModel.PlatformVersion =
            typeof(Program).Assembly.GetName().Version?.ToString(3);

        Logshot.Services.PdfExportServiceRegistry.Instance = new Logshot.Desktop.Services.PdfExportService();

        BuildAvaloniaApp()
            .StartWithClassicDesktopLifetime(args);
    }

    // Avalonia configuration, don't remove; also used by visual designer.
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
