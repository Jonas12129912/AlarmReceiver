using Android.App;
using Android.Runtime;

namespace AlarmReceiver.App;

[Application]
public class MainApplication : MauiApplication
{
	public MainApplication(IntPtr handle, JniHandleOwnership ownership)
		: base(handle, ownership)
	{
	}

	protected override MauiApp CreateMauiApp() => MauiProgram.CreateMauiApp();

	public override void OnCreate()
	{
		base.OnCreate();
		// vor jedem Dienst des Prozesses, also auch bevor eine eingehende Push-Benachrichtigung verarbeitet wird
		AndroidPushPlatform.InitializeStored(this);
		PushMessagingService.CreateChannels(this);
	}
}
