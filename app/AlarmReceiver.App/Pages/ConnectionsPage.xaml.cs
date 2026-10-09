using AlarmReceiver.App.ViewModels;

namespace AlarmReceiver.App.Pages;

public partial class ConnectionsPage : ContentPage
{
    public ConnectionsPage(ConnectionsViewModel vm)
    {
        InitializeComponent();
        BindingContext = vm;
    }
}
