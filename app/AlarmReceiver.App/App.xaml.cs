namespace AlarmReceiver.App;

public partial class App : Application
{
    public App()
    {
        InitializeComponent();
        // Zustandsfarben und Hinterlegungen sind wie in der Weboberfläche auf hellen Hintergrund abgestimmt
        UserAppTheme = AppTheme.Light;
    }

    protected override Window CreateWindow(IActivationState? activationState) => new(new AppShell());
}
