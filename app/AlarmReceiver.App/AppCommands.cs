using System.Windows.Input;

namespace AlarmReceiver.App;

/// <summary>Befehle für gemeinsam genutzte Vorlagen (Resources/Styles/Lamps.xaml).</summary>
public static class AppCommands
{
    public static ICommand OpenSite { get; } = new Command<int>(async id => await Shell.Current.GoToAsync($"site?id={id}"));
}
