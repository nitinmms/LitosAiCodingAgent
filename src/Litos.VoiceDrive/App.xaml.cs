namespace Litos.VoiceDrive;

public partial class App : Application
{
	public App()
	{
		InitializeComponent();
		UserAppTheme = AppTheme.Dark; // the screens are dark, so the clock, battery and navigation icons must be light
	}

	protected override Window CreateWindow(IActivationState? activationState)
	{
		return new Window(new MainPage()) { Title = "Litos Voice Drive" };
	}
}
