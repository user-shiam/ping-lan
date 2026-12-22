using System.Buffers.Binary;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ping.Core;

var results = new List<(string Name, bool Passed, string? Error)>();
var root = Path.Combine(Path.GetTempPath(), "ping-tests-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
await Test("Control frame roundtrip and version rejection", async () =>
{
    using var stream = new MemoryStream();
    await Wire.WriteAsync(stream, new Packet { Type = "Text", Message = new ChatMessage { Text = "Hello 👋\nline two" } }, default);
    stream.Position = 0;
    Assert((await Wire.ReadAsync(stream, default)).Message?.Text == "Hello 👋\nline two", "Roundtrip differs");
    stream.SetLength(0); await Wire.WriteAsync(stream, new Packet { Version = 42, Type="Hello" }, default); stream.Position = 0;
    await Throws<InvalidDataException>(() => Wire.ReadAsync(stream, default));
});
await Test("Reject oversized, negative, and truncated frames", async () =>
{
    foreach(var size in new[] { -1, 0, 1, Wire.MaxControlBytes + 1 })
    {
        var buffer = new byte[4]; BinaryPrimitives.WriteInt32BigEndian(buffer, size);
        using var stream = new MemoryStream(buffer); await Throws<InvalidDataException>(() => Wire.ReadAsync(stream, default));
    }
    using var truncated = new MemoryStream(new byte[] { 0, 0, 0, 20, 1 }); await Throws<EndOfStreamException>(() => Wire.ReadAsync(truncated, default));
    foreach(var json in new[] { "{\"type\":\"Hello\"}", "{\"version\":1}", "{\"version\":1,\"type\":null}" })
    {
        var data=Encoding.UTF8.GetBytes(json); using var frame=new MemoryStream(); var header=new byte[4]; BinaryPrimitives.WriteInt32BigEndian(header,data.Length); frame.Write(header); frame.Write(data); frame.Position=0;
        await ThrowsAny(()=>Wire.ReadAsync(frame,default));
    }
});
await Test("Validate cross-platform attachment destinations", () =>
{
    foreach(var name in new[] { "../secret", "..\\secret", "C:evil", "CON.txt", "NUL", "com1.zip", ".", "..", "x\0y", "trailing.", "path|bad" })
        ThrowsSync<InvalidDataException>(() => PingEngine.ValidateFileName(name));
    PingEngine.ValidateFileName("holiday photo (2).jpg"); PingEngine.ValidateFileName("project.tar.gz");
    return Task.CompletedTask;
});
await Test("Encrypted history survives restart and rejects changed bytes", async () =>
{
    var dir = Path.Combine(root, "store"); var secrets = new MemorySecrets();
    var store = new EncryptedStateStore(dir, secrets); var state = await store.LoadAsync();
    state.Messages.Add(new ChatMessage { Text = "private-message-not-visible-in-file" }); await store.SaveAsync(state);
    var path = Path.Combine(dir, "history.ping"); var bytes = await File.ReadAllBytesAsync(path);
    Assert(!Encoding.UTF8.GetString(bytes).Contains("private-message-not-visible-in-file"), "Plaintext persisted");
    var next = new EncryptedStateStore(dir, secrets); Assert((await next.LoadAsync()).Messages.Single().Text == state.Messages.Single().Text, "History missing");
    bytes[^1] ^= 1; await File.WriteAllBytesAsync(path, bytes);
    await Throws<CryptographicException>(() => new EncryptedStateStore(dir, secrets).LoadAsync());
});
await Test("Missing history key preserves the existing history", async () =>
{
    var dir = Path.Combine(root,"missing-key"); var store = new EncryptedStateStore(dir,new MemorySecrets());
    await store.LoadAsync(); await store.SaveAsync(new AppState()); var original = await File.ReadAllBytesAsync(Path.Combine(dir,"history.ping"));
    await Throws<CryptographicException>(() => new EncryptedStateStore(dir,new MemorySecrets()).LoadAsync());
    var unchanged = await File.ReadAllBytesAsync(Path.Combine(dir,"history.ping"));
    Assert(original.SequenceEqual(unchanged),"History overwritten");
});

var aSecrets = new MemorySecrets(); var bSecrets = new MemorySecrets();
var aDir = Path.Combine(root,"a"); var bDir = Path.Combine(root,"b");
await using var a = new PingEngine(new EngineOptions(aDir,0,false,"127.0.0.1"),aSecrets);
var b = new PingEngine(new EngineOptions(bDir,0,false,"127.0.0.1"),bSecrets);
await a.StartAsync(); await b.StartAsync();
await Test("First launch creates a stable device identity", async () =>
{
    Assert(a.DeviceId.Length == 64 && b.DeviceId != a.DeviceId,"Identity invalid");
    using var reloaded = await Identity.LoadAsync(aSecrets); Assert(Identity.Fingerprint(reloaded)==a.DeviceId,"Identity changed");
});
await Test("Malformed, expired and self-pairing invitations are rejected", async () =>
{
    foreach(var value in new[] { "", "https://example.com", "ping://pair/invalid" }) ThrowsSync<ArgumentException>(()=>PingEngine.ParseInvitation(value));
    var text = a.CreateInvitation("127.0.0.1"); var parsed = PingEngine.ParseInvitation(text);
    Assert(parsed.Fingerprint==a.DeviceId && parsed.Port==a.Port,"Invitation details wrong");
    await Throws<InvalidOperationException>(() => a.PairAsync(text));
    var expired = parsed with { Expires = DateTimeOffset.UtcNow.AddSeconds(-1) };
    ThrowsSync<ArgumentException>(()=>PingEngine.ParseInvitation(Encode(expired)));
});
await Test("Pairing pins both identities and invitations are single-use", async () =>
{
    var text = a.CreateInvitation("127.0.0.1"); await b.PairAsync(text);
    Assert(a.Snapshot.Peers.Single().Id==b.DeviceId && b.Snapshot.Peers.Single().Id==a.DeviceId,"Trust not mutual");
    await ThrowsAny(()=>b.PairAsync(text));
});
await Test("Text and code are acknowledged and delivered exactly once", async () =>
{
    await a.SendTextAsync([b.DeviceId],"hello from A");
    await Wait(()=>a.Snapshot.Messages.Any(m=>m.Text=="hello from A" && m.State==DeliveryState.Delivered));
    Assert(b.Snapshot.Messages.Count(m=>m.Text=="hello from A")==1,"Duplicate or missing message");
    await b.SendTextAsync([a.DeviceId],"var answer = 42;\nConsole.WriteLine(answer);", MessageKind.Code);
    await Wait(()=>a.Snapshot.Messages.Any(m=>m.Kind==MessageKind.Code && !m.Outgoing));
});
await Test("Acknowledgements are idempotent and preserve local deletion", async () =>
{
    var message = new ChatMessage { PeerId=b.DeviceId,Text="dedup replay",Outgoing=true };
    for(var i=0;i<3;i++)
    {
        if(i==2) await b.DeleteMessageAsync(message.Id);
        using var client = new TcpClient(); await client.ConnectAsync("127.0.0.1",b.Port);
        using var cert = await Identity.LoadAsync(aSecrets);
        await using var tls = new SslStream(client.GetStream(),false,(_,c,_,_)=>c is not null && Identity.Fingerprint(c)==b.DeviceId);
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost="Ping Device", ClientCertificates=new(){cert}, EnabledSslProtocols=SslProtocols.Tls12|SslProtocols.Tls13 });
        await Wire.WriteAsync(tls,new Packet { Type="Text",Message=message },default);
        Assert((await Wire.ReadAsync(tls,default)).Type=="Ack","Missing acknowledgement");
        Assert(b.Snapshot.Messages.Count(m=>m.Id==message.Id)==(i==2?0:1),"Duplicate received or deleted message resurrected");
    }
});
await Test("Binary file transfer verifies contents and supports zero-byte files", async () =>
{
    var data=RandomNumberGenerator.GetBytes(2*1024*1024+71);
    await using var input=new MemoryStream(data); await a.QueueFileAsync([b.DeviceId],"test.bin",input);
    await Wait(()=>b.Snapshot.Messages.Any(m=>m.FileName=="test.bin" && m.State==DeliveryState.Delivered));
    var received=b.Snapshot.Messages.Single(m=>m.FileName=="test.bin");
    var actual = await File.ReadAllBytesAsync(received.LocalPath!);
    Assert(data.SequenceEqual(actual),"File bytes differ");
    await using var empty=new MemoryStream(); await b.QueueFileAsync([a.DeviceId],"empty.txt",empty);
    await Wait(()=>a.Snapshot.Messages.Any(m=>m.FileName=="empty.txt" && m.State==DeliveryState.Delivered));
    Assert(new FileInfo(a.Snapshot.Messages.Single(m=>m.FileName=="empty.txt").LocalPath!).Length==0,"Empty file differs");
});
await Test("Pause and resume retain queue state", async () =>
{
    await a.SendTextAsync([b.DeviceId],"paused message");
    var id=a.Snapshot.Messages.Single(m=>m.Text=="paused message").Id;
    await a.SetTransferStateAsync(id,DeliveryState.Paused); await Task.Delay(750);
    Assert(!b.Snapshot.Messages.Any(m=>m.Id==id),"Paused item sent");
    await a.SetTransferStateAsync(id,DeliveryState.Pending);
    await Wait(()=>b.Snapshot.Messages.Any(m=>m.Id==id));
});
await Test("Interrupted file resumes from persisted receiver offset", async () =>
{
    var data=RandomNumberGenerator.GetBytes(1024*1024+53);
    await using var input=new MemoryStream(data); await a.QueueFileAsync([b.DeviceId],"resumable.bin",input,startPaused:true);
    var message=a.Snapshot.Messages.Single(m=>m.FileName=="resumable.bin");
    using(var client=new TcpClient())
    {
        await client.ConnectAsync("127.0.0.1",b.Port); using var cert=await Identity.LoadAsync(aSecrets);
        await using var tls=new SslStream(client.GetStream(),false,(_,c,_,_)=>c is not null && Identity.Fingerprint(c)==b.DeviceId);
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost="Ping Device",ClientCertificates=new(){cert},AllowTlsResume=false,EnabledSslProtocols=SslProtocols.Tls12|SslProtocols.Tls13 });
        await Wire.WriteAsync(tls,new Packet { Type="File", Message=message with { LocalPath=null } },default);
        var ready=await Wire.ReadAsync(tls,default); Assert(ready.Type=="Ready" && ready.Offset==0,"Invalid initial offset");
        await tls.WriteAsync(data.AsMemory(0,98304)); await tls.FlushAsync();
    }
    await Wait(()=>b.Snapshot.Messages.Any(m=>m.Id==message.Id && m.State==DeliveryState.Paused));
    var partial=b.Snapshot.Messages.Single(m=>m.Id==message.Id).LocalPath+".ping-part";
    Assert(new FileInfo(partial).Length==98304,"Partial file not retained");
    await a.SetTransferStateAsync(message.Id,DeliveryState.Pending);
    await Wait(()=>a.Snapshot.Messages.Single(m=>m.Id==message.Id).State==DeliveryState.Delivered);
    var received=b.Snapshot.Messages.Single(m=>m.Id==message.Id); var actual=await File.ReadAllBytesAsync(received.LocalPath!);
    Assert(data.SequenceEqual(actual),"Resumed contents differ"); Assert(!File.Exists(partial),"Partial file left after completion");
});
await Test("An unpaired identity cannot submit messages", async () =>
{
    var strangerSecrets=new MemorySecrets(); using var cert=await Identity.LoadAsync(strangerSecrets);
    var count=b.Snapshot.Messages.Count; using var client=new TcpClient(); await client.ConnectAsync("127.0.0.1",b.Port);
    await using var tls=new SslStream(client.GetStream(),false,(_,c,_,_)=>c is not null && Identity.Fingerprint(c)==b.DeviceId);
    await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost="Ping Device",ClientCertificates=new(){cert},AllowTlsResume=false,EnabledSslProtocols=SslProtocols.Tls12|SslProtocols.Tls13 });
    await Wire.WriteAsync(tls,new Packet {Type="Text",Message=new ChatMessage {Text="untrusted"}},default);
    await ThrowsAny(()=>Wire.ReadAsync(tls,default)); Assert(b.Snapshot.Messages.Count==count,"Unpaired message accepted");
});
await Test("Offline queue is delivered after peer restart", async () =>
{
    var bId=b.DeviceId; var bPort=b.Port; await b.DisposeAsync();
    await a.SendTextAsync([bId],"deliver after reconnect");
    await Task.Delay(750); Assert(a.Snapshot.Messages.Single(m=>m.Text=="deliver after reconnect").State!=DeliveryState.Delivered,"Offline item marked delivered");
    b=new PingEngine(new EngineOptions(bDir,bPort,false,"127.0.0.1"),bSecrets); await b.StartAsync();
    Assert(b.DeviceId==bId,"Restart changed identity");
    await Wait(()=>a.Snapshot.Messages.Any(m=>m.Text=="deliver after reconnect" && m.State==DeliveryState.Delivered),20000);
    Assert(b.Snapshot.Messages.Count(m=>m.Text=="deliver after reconnect")==1,"Queue reconciliation failed");
});
await Test("Unread markers are set on arrival, stay local and clear when read", async () =>
{
    await a.SendTextAsync([b.DeviceId],"please notice me");
    await Wait(()=>b.Snapshot.Messages.Any(m=>m.Text=="please notice me"));
    Assert(b.Snapshot.Messages.Single(m=>m.Text=="please notice me").Unread,"Arrival was not marked unread");
    Assert(!a.Snapshot.Messages.Single(m=>m.Text=="please notice me").Unread,"Sender copy marked unread");
    Assert(!JsonSerializer.Serialize(new ChatMessage(),EncryptedStateStore.Json).Contains("unread",StringComparison.OrdinalIgnoreCase),"Marker leaks into serialized messages");
    await b.MarkReadAsync("someone-else"); Assert(b.Snapshot.Messages.Single(m=>m.Text=="please notice me").Unread,"Another chat cleared the marker");
    await b.MarkReadAsync(a.DeviceId); Assert(!b.Snapshot.Messages.Any(m=>m.Unread),"Marker not cleared");
});
await Test("Code keeps its leading indentation", async () =>
{
    await a.SendTextAsync([b.DeviceId],"\r\n    if (ready)\n        go();\n\n",MessageKind.Code);
    await Wait(()=>b.Snapshot.Messages.Any(m=>m.Text=="    if (ready)\n        go();"));
    var count=a.Snapshot.Messages.Count; await a.SendTextAsync([b.DeviceId],"  \n ",MessageKind.Code); Assert(a.Snapshot.Messages.Count==count,"Blank code was queued");
});
await Test("A moved device is found again only after proving its identity", async () =>
{
    var bId=b.DeviceId; var oldPort=b.Port; await b.DisposeAsync();
    // An impostor advertises B's identity. The pinned certificate must stop its address being saved.
    await using(var impostor=new PingEngine(new EngineOptions(Path.Combine(root,"impostor"),0,false,"127.0.0.1"),new MemorySecrets()))
    {
        await impostor.StartAsync();
        a.AddNearbyHint(new NearbyDevice(bId,"B","Windows","127.0.0.1",impostor.Port,DateTimeOffset.UtcNow));
        await a.DiagnoseAsync(); Assert(a.Snapshot.Peers.Single(p=>p.Id==bId).Port==oldPort,"Impostor address was saved");
    }
    using var blocker=new TcpListener(System.Net.IPAddress.Loopback,oldPort); blocker.Start();
    b=new PingEngine(new EngineOptions(bDir,0,false,"127.0.0.1"),bSecrets); await b.StartAsync(); Assert(b.Port!=oldPort,"Test needs a new port");
    a.AddNearbyHint(new NearbyDevice(bId,"B","Windows","127.0.0.1",b.Port,DateTimeOffset.UtcNow));
    await a.SendTextAsync([bId],"found you again");
    await Wait(()=>a.Snapshot.Messages.Any(m=>m.Text=="found you again" && m.State==DeliveryState.Delivered),30000);
    Assert(a.Snapshot.Peers.Single(p=>p.Id==bId).Port==b.Port,"New address was not saved");
});
await Test("Pin, local delete, settings and history are persisted", async () =>
{
    var message=a.Snapshot.Messages.First(m=>m.Text=="hello from A");
    await a.PinAsync(message.Id); Assert(a.Snapshot.Messages.First(m=>m.Id==message.Id).Pinned,"Not pinned");
    await a.DeleteMessageAsync(message.Id); Assert(!a.Snapshot.Messages.Any(m=>m.Id==message.Id),"Delete failed");
    Assert(b.Snapshot.Messages.Any(m=>m.Id==message.Id),"Local deletion affected remote");
    await a.UpdateSettingsAsync(a.Snapshot.Settings with { DeviceName="My workstation",Theme="light",Onboarded=true });
    var persisted=await new EncryptedStateStore(aDir,aSecrets).LoadAsync(); Assert(persisted.Settings.DeviceName=="My workstation","Settings missing");
});
await Test("Revoked device can no longer deliver content", async () =>
{
    await b.RevokeAsync(a.DeviceId); var count=b.Snapshot.Messages.Count;
    await a.SendTextAsync([b.DeviceId],"must never be delivered"); await Task.Delay(1500);
    Assert(b.Snapshot.Messages.Count==count,"Revoked device delivered content");
    Assert(a.Snapshot.Messages.Single(m=>m.Text=="must never be delivered").State!=DeliveryState.Delivered,"Unauthorized message acknowledged");
});
await b.DisposeAsync();
Directory.CreateDirectory("TestResults");
await File.WriteAllTextAsync("TestResults/results.json",JsonSerializer.Serialize(results.Select(r=>new {name=r.Name,passed=r.Passed,error=r.Error}),new JsonSerializerOptions { WriteIndented=true }));
Console.WriteLine($"\n{results.Count(r=>r.Passed)}/{results.Count} tests passed.");
// Test data is intentionally left in a unique OS temp directory to aid failure diagnosis.
Console.WriteLine($"Test workspace: {root}");
return results.All(r=>r.Passed)?0:1;

async Task Test(string name,Func<Task> run) { try { await run(); results.Add((name,true,null)); Console.WriteLine($"PASS  {name}"); } catch(Exception ex) { results.Add((name,false,ex.ToString())); Console.WriteLine($"FAIL  {name}: {ex.Message}"); } }
static void Assert(bool condition,string message) { if(!condition) throw new Exception(message); }
static async Task Wait(Func<bool> condition,int timeout=10000) { var start=DateTime.UtcNow; while(!condition()) { if((DateTime.UtcNow-start).TotalMilliseconds>timeout) throw new TimeoutException("Condition not met"); await Task.Delay(50); } }
static async Task Throws<T>(Func<Task> run) where T:Exception { try { await run(); } catch(T) { return; } throw new Exception("Expected "+typeof(T).Name); }
static async Task ThrowsAny(Func<Task> run) { try { await run(); } catch { return; } throw new Exception("Expected rejection"); }
static void ThrowsSync<T>(Action run) where T:Exception { try { run(); } catch(T) { return; } throw new Exception("Expected "+typeof(T).Name); }
static string Encode(PairingInvitation pair)=>"ping://pair/"+Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(pair,EncryptedStateStore.Json)).TrimEnd('=').Replace('+','-').Replace('/','_');
sealed class MemorySecrets:ISecretStore
{
    private readonly Dictionary<string,byte[]> values=[];
    public Task<byte[]?> ReadAsync(string name)=>Task.FromResult(values.GetValueOrDefault(name));
    public Task WriteAsync(string name,byte[] value) { values[name]=value; return Task.CompletedTask; }
}
