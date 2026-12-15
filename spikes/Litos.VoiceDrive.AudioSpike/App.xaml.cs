namespace Litos.VoiceDrive.AudioSpike;

public partial class App : Application
{
	public App()
	{
		InitializeComponent();
	}

	protected override Window CreateWindow(IActivationState? activationState)
	{
		return new Window(new MainPage()) { Title = "Litos.VoiceDrive.AudioSpike" };
	}
}
