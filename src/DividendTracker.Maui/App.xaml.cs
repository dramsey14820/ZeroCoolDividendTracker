using DividendTracker.Core.Infrastructure.Persistence;

namespace DividendTracker.Maui;

public partial class App : Application
{
    private readonly IDatabaseInitializer _databaseInitializer;

    public App(IDatabaseInitializer databaseInitializer)
    {
        ArgumentNullException.ThrowIfNull(databaseInitializer);
        _databaseInitializer = databaseInitializer;
        InitializeComponent();
    }

    protected override Window CreateWindow(IActivationState? activationState)
    {
        return new Window(new MainPage(_databaseInitializer)) { Title = "ZeroCool Dividend Tracker" };
    }
}

