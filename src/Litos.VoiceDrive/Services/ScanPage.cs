using ZXing.Net.Maui;
using ZXing.Net.Maui.Controls;

namespace Litos.VoiceDrive;

/// <summary>A full-screen camera that returns the first QR code it reads, or null if the user backs out.</summary>
public sealed class ScanPage : ContentPage
{
    readonly TaskCompletionSource<string?> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly CameraBarcodeReaderView _camera;

    ScanPage()
    {
        BackgroundColor = Color.FromArgb("#0B0E13");
        _camera = new CameraBarcodeReaderView
        {
            Options = new BarcodeReaderOptions { Formats = BarcodeFormat.QrCode, AutoRotate = true, Multiple = false },
        };
        _camera.BarcodesDetected += (_, e) =>
        {
            var text = e.Results.FirstOrDefault()?.Value;
            if (string.IsNullOrEmpty(text) || !_result.TrySetResult(text)) return;
            MainThread.BeginInvokeOnMainThread(async () => await Navigation.PopModalAsync());
        };
        var cancel = new Button { Text = "Cancel", Margin = new Thickness(16), HeightRequest = 52, BackgroundColor = Color.FromArgb("#161B23"), TextColor = Colors.White };
        cancel.Clicked += async (_, _) =>
        {
            _result.TrySetResult(null);
            await Navigation.PopModalAsync();
        };
        var hint = new Label { Text = "Point the camera at the code on the PC's Voice page.", TextColor = Color.FromArgb("#C9CED6"), Margin = new Thickness(16, 12), HorizontalTextAlignment = TextAlignment.Center };
        Content = new Grid
        {
            RowDefinitions = [new RowDefinition(GridLength.Auto), new RowDefinition(GridLength.Star), new RowDefinition(GridLength.Auto)],
            Children = { hint, _camera, cancel },
        };
        Grid.SetRow(_camera, 1);
        Grid.SetRow(cancel, 2);
    }

    protected override bool OnBackButtonPressed()
    {
        _result.TrySetResult(null);
        return base.OnBackButtonPressed();
    }

    public static async Task<string?> ScanAsync()
    {
        if (await Permissions.RequestAsync<Permissions.Camera>() != PermissionStatus.Granted) return null;
        var page = new ScanPage();
        await Application.Current!.Windows[0].Page!.Navigation.PushModalAsync(page);
        return await page._result.Task;
    }
}
