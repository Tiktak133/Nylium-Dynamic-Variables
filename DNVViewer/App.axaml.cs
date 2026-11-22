using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using DNVViewer.Core;
using DNVViewer.Views;

namespace DNVViewer;

public partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            AppSettings.Load();
            var window = new MainWindow();
            desktop.MainWindow = window;
            desktop.ShutdownMode = Avalonia.Controls.ShutdownMode.OnMainWindowClose;

            window.Opened += async (_, _) =>
            {
                foreach (string file in Program.StartupFiles)
                    await window.OpenFileAsync(file);

                if (Program.SmokeTest)
                {
                    // Test dymny: daj oknu kilka klatek na wyrenderowanie i zakończ z kodem 0
                    await Task.Delay(1500);
                    desktop.Shutdown(window.SmokeTestResult());
                }
                else
                {
                    SingleInstance.Listen(files => Dispatcher.UIThread.Post(async () =>
                    {
                        window.BringToFront();
                        foreach (string file in files)
                            await window.OpenFileAsync(file);
                    }));
                }
            };
        }

        base.OnFrameworkInitializationCompleted();
    }
}
