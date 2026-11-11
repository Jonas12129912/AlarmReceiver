using AlarmReceiver.App.ViewModels;

namespace AlarmReceiver.App.Pages;

public partial class PushPage : ContentPage
{
    public PushPage(PushViewModel vm)
    {
        InitializeComponent();
        BindingContext = vm;
    }
}
