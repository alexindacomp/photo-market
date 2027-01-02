using Microsoft.UI.Xaml;

namespace PhotoMarket.App;

public partial class App : Application
{
    private Window? _window;

    public App()
    {
        SafeContext.Install();
        InitializeComponent();
        UnhandledException += (_, e) => ErrorLog.Write(e.Exception);
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        _window = new MainWindow();
        _window.Activate();
    }
}