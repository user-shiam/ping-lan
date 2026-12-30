using System.Net;
using Microsoft.AspNetCore.DataProtection;
using Ping.Core;
using Ping.UI;

var data = Environment.GetEnvironmentVariable("PING_DATA") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Ping");
if (args.Contains(AssistantHelper.Argument)) { await AssistantHelper.RunAsync(data, Console.OpenStandardInput(), Console.OpenStandardOutput()); return; }
var builder = WebApplication.CreateBuilder(args);
var uiPort = int.TryParse(Environment.GetEnvironmentVariable("PING_UI_PORT"), out var value) ? value : 5188;
// The management UI must never be exposed to the LAN. Only the authenticated TLS listener is public.
builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, uiPort));
var port = int.TryParse(Environment.GetEnvironmentVariable("PING_PORT"), out var peerPort) ? peerPort : 47821;
builder.Services.AddSingleton(new PingEngine(new EngineOptions(data, port, Assistants: true, DownloadDirectory: Environment.GetEnvironmentVariable("PING_DATA") is null ? DownloadFolder.ForThisUser() : null)));
var webProtection = builder.Services.AddDataProtection().PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(data, "WebKeys")));
if (OperatingSystem.IsWindows()) webProtection.ProtectKeysWithDpapi();
builder.Services.AddSingleton<IDeviceActions, BrowserDeviceActions>();
builder.Services.AddRazorComponents().AddInteractiveServerComponents(options => options.DetailedErrors = builder.Environment.IsDevelopment()).AddHubOptions(options => options.MaximumReceiveMessageSize = 1024 * 1024);
var app = builder.Build();
app.Use(async (context, next) =>
{
    // Reject DNS rebinding and cross-origin access to local management and download routes.
    if (context.Request.Host.Host is not ("127.0.0.1" or "localhost")) { context.Response.StatusCode = 403; return; }
    if (context.Request.Headers.TryGetValue("Origin", out var origin) && origin != $"http://{context.Request.Host}") { context.Response.StatusCode = 403; return; }
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    context.Response.Headers["Referrer-Policy"] = "no-referrer";
    context.Response.Headers["X-Frame-Options"] = "DENY";
    context.Response.Headers["Content-Security-Policy"] = "default-src 'self'; script-src 'self' 'unsafe-inline'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; connect-src 'self' ws:; frame-ancestors 'none'; object-src 'none'; base-uri 'self'";
    await next();
});
app.UseAntiforgery();
app.MapStaticAssets();
app.MapGet("/files/{id}", (string id, HttpContext context, PingEngine engine) =>
{
    // Fetch metadata is set by browsers and prevents another website from triggering a download.
    if (context.Request.Headers["Sec-Fetch-Site"] is var site && site != "same-origin" && site != "none") return Results.StatusCode(403);
    var file = engine.Snapshot.Messages.FirstOrDefault(m => m.Id == id && m.Kind == MessageKind.File && m.State == DeliveryState.Delivered);
    if (file?.LocalPath is null || !File.Exists(file.LocalPath)) return Results.NotFound();
    return Results.File(file.LocalPath, "application/octet-stream", file.FileName, enableRangeProcessing: true);
});
app.MapGet("/previews/{id}", (string id, HttpContext context, PingEngine engine) =>
{
    if (context.Request.Headers["Sec-Fetch-Site"] is var site && site != "same-origin" && site != "none") return Results.StatusCode(403);
    var file = engine.Snapshot.Messages.FirstOrDefault(m => m.Id == id && m.Kind == MessageKind.File && m.State == DeliveryState.Delivered && m.Size <= 8 * 1024 * 1024);
    if (file?.LocalPath is null || !File.Exists(file.LocalPath)) return Results.NotFound();
    var type = Path.GetExtension(file.FileName)?.ToLowerInvariant() switch { ".png" => "image/png", ".jpg" or ".jpeg" => "image/jpeg", ".gif" => "image/gif", ".webp" => "image/webp", _ => null };
    return type is null ? Results.NotFound() : Results.File(file.LocalPath, type);
});
app.MapRazorComponents<Ping.Desktop.Components.App>().AddInteractiveServerRenderMode().AddAdditionalAssemblies(typeof(PingShell).Assembly);
await app.Services.GetRequiredService<PingEngine>().StartAsync();
Console.WriteLine($"Ping is ready at http://127.0.0.1:{uiPort} — peer TLS port {port}");
await app.RunAsync();

sealed class BrowserDeviceActions : IDeviceActions
{
    public bool IsNative => false;
    public Task OpenFileAsync(string path, string name) => Task.CompletedTask;
    public Task OpenFolderAsync(string path) => Task.CompletedTask;
    public Task CopyAsync(string text) => Task.CompletedTask;
}
