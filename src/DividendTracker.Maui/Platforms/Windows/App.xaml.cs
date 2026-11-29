namespace DividendTracker.Maui.WinUI;

public partial class App : MauiWinUIApplication
{
    public App()
    {
        // Unpackaged per-machine installs live under read-only Program Files.
        // WinUI 3 WebView2 does not reliably honor BlazorWebViewInitializingEventArgs.UserDataFolder,
        // so redirect WebView2's user data folder via environment variable before any WebView2 initializes.
        var userDataFolder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ZeroCoolDividendTracker",
            "WebView2");
        Directory.CreateDirectory(userDataFolder);
        Environment.SetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER", userDataFolder);

        InitializeComponent();
    }

    protected override MauiApp CreateMauiApp() => MauiProgram.CreateMauiApp();
}

