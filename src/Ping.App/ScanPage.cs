#if ANDROID || MACCATALYST
using BarcodeScanning;
using Ping.Core;
namespace Ping.App;

/// <summary>Full-screen camera page that returns the first valid Ping invitation it sees.</summary>
public sealed class ScanPage : ContentPage
{
    private readonly TaskCompletionSource<string?> result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CameraView camera;
    private readonly Label hint;
    private Window? owner;
    private int finishing;
    private long nextHint;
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
                catch (ArgumentException ex)
                {
                    var now = Environment.TickCount64;
                    if (now >= Interlocked.Read(ref nextHint))
                    {
                        Interlocked.Exchange(ref nextHint, now + 1000);
                        MainThread.BeginInvokeOnMainThread(() => { if (!result.Task.IsCompleted) hint!.Text = ex.Message; });
                    }
                    continue;
                }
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

    protected override void OnAppearing()
    {
        base.OnAppearing();
        owner = Window;
        if (owner is not null) { owner.Activated += ResumeCamera; owner.Deactivated += PauseCamera; }
        camera.CameraEnabled = !result.Task.IsCompleted;
    }
    protected override void OnDisappearing()
    {
        camera.CameraEnabled = false;
        if (owner is not null) { owner.Activated -= ResumeCamera; owner.Deactivated -= PauseCamera; owner = null; }
        if (Volatile.Read(ref finishing) == 0) result.TrySetResult(null);
        base.OnDisappearing();
    }
    private void ResumeCamera(object? sender, EventArgs e) { if (Volatile.Read(ref finishing) == 0 && !result.Task.IsCompleted) camera.CameraEnabled = true; }
    private void PauseCamera(object? sender, EventArgs e) => camera.CameraEnabled = false;
    protected override bool OnBackButtonPressed() { Finish(null); return true; }
    private void Finish(string? text)
    {
        if (Interlocked.Exchange(ref finishing, 1) != 0 || result.Task.IsCompleted) return;
        MainThread.BeginInvokeOnMainThread(async () =>
        {
            camera.CameraEnabled = false;
            try { await Navigation.PopModalAsync(); result.TrySetResult(text); }
            catch (Exception ex) { result.TrySetException(ex); }
        });
    }
}
#endif
