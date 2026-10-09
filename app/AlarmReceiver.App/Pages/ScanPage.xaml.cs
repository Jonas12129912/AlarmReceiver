using AlarmReceiver.AppContracts;
using ZXing.Net.Maui;

namespace AlarmReceiver.App.Pages;

/// <summary>Scannt den QR-Code zur Kopplung (rein lokal, ZXing); fremde QR-Codes werden ignoriert.</summary>
public partial class ScanPage : ContentPage
{
    private int _done;

    public ScanPage()
    {
        InitializeComponent();
        Reader.Options = new BarcodeReaderOptions { Formats = BarcodeFormat.QrCode, AutoRotate = true, Multiple = false };
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();
        _done = 0;
        Reader.IsDetecting = true;
    }

    protected override void OnDisappearing()
    {
        base.OnDisappearing();
        Reader.IsDetecting = false;
    }

    private void OnBarcodesDetected(object? sender, BarcodeDetectionEventArgs e)
    {
        var link = e.Results.Select(r => AppPairingLink.TryParse(r.Value)).FirstOrDefault(l => l is not null);
        if (link is null)
        {
            MainThread.BeginInvokeOnMainThread(() => Hint.Text = "Kein QR-Code eines AlarmReceivers. Bitte den Code aus „Mein Konto“ → „App verbinden …“ verwenden.");
            return;
        }
        if (Interlocked.Exchange(ref _done, 1) == 1) return;
        MainThread.BeginInvokeOnMainThread(async () =>
        {
            Reader.IsDetecting = false;
            await Shell.Current.GoToAsync("..");
            await LinkHandler.PairAsync(link);
        });
    }
}
