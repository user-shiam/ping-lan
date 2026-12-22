#if ANDROID
using BarcodeScanning;
using Ping.Core;
namespace Ping.App;

/// <summary>Full-screen camera page that returns the first valid Ping invitation it sees.</summary>
public sealed class ScanPage : ContentPage
{
    private readonly TaskCompletionSource<string?> result = new();
    private readonly CameraView camera;
    private readonly Label hint;
    public Task<string?> Result => result.Task;

    public ScanPage()
    {
        BackgroundColor = Color.FromArgb("#141617");
        camera = new CameraView { BarcodeSymbologies = BarcodeFormats.QRCode, VibrationOnDetected = false };
        camera.OnDetectionFinished += (_, e) =>
        {
            foreach (var code in e.BarcodeResults)
            {
                var text = code.RawValue ?? code.DisplayValue;
                if (text is null) continue;
                try { PingEngine.ParseInvitation(text); }
                catch (ArgumentException ex) { MainThread.BeginInvokeOnMainThread(() => hint!.Text = ex.Message); continue; }
                Finish(text);
                return;
            }
        };
        hint = new Label { Text = "Point at the QR code on your other device", TextColor = Colors.White, FontSize = 16, HorizontalTextAlignment = TextAlignment.Center };
        var cancel = new Button { Text = "Cancel", BackgroundColor = Color.FromArgb("#3ECF9C"), TextColor = Color.FromArgb("#141617"), CornerRadius = 8, HeightRequest = 52 };
        cancel.Clicked += (_, _) => Finish(null);
        var panel = new VerticalStackLayout { Spacing = 18, Padding = new Thickness(24, 20, 24, 36), BackgroundColor = Color.FromArgb("#CC141617"), VerticalOptions = LayoutOptions.End, Children = { hint, cancel } };
        Content = new Grid { Children = { camera, panel } };
    }

    protected override void OnAppearing() { base.OnAppearing(); camera.CameraEnabled = true; }
    protected override void OnDisappearing() { camera.CameraEnabled = false; result.TrySetResult(null); base.OnDisappearing(); }
    protected override bool OnBackButtonPressed() { Finish(null); return true; }
    private void Finish(string? text)
    {
        if (!result.TrySetResult(text)) return;
        MainThread.BeginInvokeOnMainThread(async () => { camera.CameraEnabled = false; await Navigation.PopModalAsync(); });
    }
}
#endif
