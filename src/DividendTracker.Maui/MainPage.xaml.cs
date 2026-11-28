using DividendTracker.Core.Infrastructure.Persistence;
using Microsoft.AspNetCore.Components.WebView;
using Microsoft.AspNetCore.Components.WebView.Maui;

namespace DividendTracker.Maui;

public partial class MainPage : ContentPage
{
    private readonly IDatabaseInitializer _databaseInitializer;
    private bool _isMounted;

    public MainPage(IDatabaseInitializer databaseInitializer)
    {
        ArgumentNullException.ThrowIfNull(databaseInitializer);
        _databaseInitializer = databaseInitializer;
        InitializeComponent();
        blazorWebView.BlazorWebViewInitializing += OnBlazorWebViewInitializing;
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();

        if (_isMounted)
        {
            return;
        }

        _isMounted = true;

        try
        {
            await _databaseInitializer.InitializeAsync().ConfigureAwait(true);
            blazorWebView.RootComponents.Add(new RootComponent
            {
                Selector = "#app",
                ComponentType = typeof(DividendTracker.Shared.UI.Routes),
            });
        }
        catch (Exception ex)
        {
            _isMounted = false;
            await DisplayAlertAsync("Startup Error", $"Failed to initialize local database: {ex.Message}", "OK")
                .ConfigureAwait(true);
        }
    }

    private static void OnBlazorWebViewInitializing(object? sender, BlazorWebViewInitializingEventArgs e)
    {
#if WINDOWS
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var userDataFolder = Path.Combine(localAppData, "ZeroCoolDividendTracker", "WebView2");
        Directory.CreateDirectory(userDataFolder);
        e.UserDataFolder = userDataFolder;
#endif
    }
}

