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
await Test("Beacons reach every private network and its gateway", () =>
{
    Assert(PingEngine.LastAddress(System.Net.IPAddress.Parse("192.168.43.17"),24).ToString()=="192.168.43.255","Wrong broadcast for /24");
    Assert(PingEngine.LastAddress(System.Net.IPAddress.Parse("172.20.10.2"),28).ToString()=="172.20.10.15","Wrong broadcast for a hotspot");
    var targets=PingEngine.BeaconTargets(); Assert(targets.Contains(System.Net.IPAddress.Broadcast) && targets.Count<=16,"General broadcast missing");
    return Task.CompletedTask;
});
{
    // A phone that can dial and a computer that can only answer, as with Bluetooth.
    string phoneDir=Path.Combine(root,"phone"),pcDir=Path.Combine(root,"pc"); var phoneSecrets=new MemorySecrets(); var pcSecrets=new MemorySecrets(); var air=new Air();
    PingEngine Phone()=>new(new EngineOptions(phoneDir,0,false,"127.0.0.1"),phoneSecrets,new SimulatedLink(air,null));
    PingEngine Pc()=>new(new EngineOptions(pcDir,0,false,"127.0.0.1"),pcSecrets,new SimulatedLink(air,"A1B2C3D4E5F6"));
    var phone=Phone(); var pc=Pc(); await phone.StartAsync(); await pc.StartAsync(); await phone.PairAsync(pc.CreateInvitation("127.0.0.1"));
    var (phoneId,pcId)=(phone.DeviceId,pc.DeviceId);
    await Test("The fallback address is learned from the device itself", async () =>
    {
        await phone.DiagnoseAsync(); await Wait(()=>phone.Snapshot.Peers.Single().Bluetooth=="A1B2C3D4E5F6");
        Assert(pc.Snapshot.Peers.Single().Bluetooth is null && !phone.IsOnFallback(pcId) && air.Dials==0,"Fallback used while the network works");
    });
    // New ports on both sides: each device's saved address is now wrong, as if they had left the network.
    async Task Separate() { await phone.DisposeAsync(); await pc.DisposeAsync(); using var x=new TcpListener(System.Net.IPAddress.Loopback,phone.Port); phone=Phone(); pc=Pc(); await phone.StartAsync(); await pc.StartAsync(); }
    await Separate();
    var fileBytes=RandomNumberGenerator.GetBytes(700_001);
    await Test("Without a shared network, messages travel both ways over the fallback", async () =>
    {
        await phone.SendTextAsync([pcId],"from phone, no network"); await pc.SendTextAsync([phoneId],"from pc, no network");
        await Wait(()=>pc.Snapshot.Messages.Any(m=>m.Text=="from phone, no network" && !m.Outgoing) && phone.Snapshot.Messages.Any(m=>m.Text=="from pc, no network" && !m.Outgoing),45000);
        await Wait(()=>phone.Snapshot.Messages.Concat(pc.Snapshot.Messages).Where(m=>m.Outgoing).All(m=>m.State==DeliveryState.Delivered));
        Assert(phone.IsOnFallback(pcId) && pc.IsOnFallback(phoneId) && phone.IsOnline(pcId) && pc.IsOnline(phoneId),"Fallback is not shown");
    });
    await Test("Files arrive intact both ways over the fallback", async () =>
    {
        await phone.QueueFileAsync([pcId],"up.bin",new MemoryStream(fileBytes)); await pc.QueueFileAsync([phoneId],"down.bin",new MemoryStream(fileBytes));
        await Wait(()=>pc.Snapshot.Messages.Any(m=>m.FileName=="up.bin" && m.State==DeliveryState.Delivered) && phone.Snapshot.Messages.Any(m=>m.FileName=="down.bin" && m.State==DeliveryState.Delivered),45000);
        foreach(var path in new[]{pc.Snapshot.Messages.Single(m=>m.FileName=="up.bin").LocalPath!,phone.Snapshot.Messages.Single(m=>m.FileName=="down.bin").LocalPath!}) Assert((await File.ReadAllBytesAsync(path)).SequenceEqual(fileBytes),"File differs");
        Assert(air.MostAtOnce==1,"The link was used by two conversations at once");
    });
    await Test("A broken fallback connection is retried without duplicates", async () =>
    {
        air.CutAfter=20_000; await pc.QueueFileAsync([phoneId],"cut.bin",new MemoryStream(fileBytes));
        await Wait(()=>air.CutAfter==0,45000); await phone.SendTextAsync([pcId],"after the cut");
        await Wait(()=>phone.Snapshot.Messages.Any(m=>m.FileName=="cut.bin" && m.State==DeliveryState.Delivered) && pc.Snapshot.Messages.Any(m=>m.Text=="after the cut"),60000);
        Assert(phone.Snapshot.Messages.Count(m=>m.FileName=="cut.bin")==1 && pc.Snapshot.Messages.Count(m=>m.Text=="after the cut")==1,"Duplicate after a cut");
    });
    await Test("Strangers cannot pair or deliver over the fallback", async () =>
    {
        using var cert=await Identity.LoadAsync(new MemorySecrets()); var before=pc.Snapshot;
        var token=PingEngine.ParseInvitation(pc.CreateInvitation("127.0.0.1")).Token;
        foreach(var packet in new[]{new Packet{Type="Pair",Token=token,Name="Stranger",Port=5000},new Packet{Type="Text",Message=new ChatMessage{Text="intruder"}},new Packet{Type="Collect"}})
        {
            await using var raw=await air.Dial("A1B2C3D4E5F6"); await using var tls=new SslStream(raw,false,(_,_,_,_)=>true);
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions{TargetHost="ping-device",ClientCertificates=new(){cert}});
            await Wire.WriteAsync(tls,packet,default); await ThrowsAny(()=>Wire.ReadAsync(tls,default));
        }
        Assert(pc.Snapshot.Peers.Count==before.Peers.Count && !pc.Snapshot.Messages.Any(m=>m.Text=="intruder"),"Stranger was accepted");
    });
    await Test("Devices return to the network as soon as it is back", async () =>
    {
        phone.AddNearbyHint(new NearbyDevice(pcId,"PC","Windows","127.0.0.1",pc.Port,DateTimeOffset.UtcNow));
        await Wait(()=>!phone.IsOnFallback(pcId) && phone.IsOnline(pcId),30000);
        // The computer finds the phone too, from the phone's own authenticated hello.
        await Wait(()=>pc.Snapshot.Peers.Single().Port==phone.Port,30000);
        var dials=air.Dials; await phone.SendTextAsync([pcId],"fast again"); await pc.SendTextAsync([phoneId],"fast too");
        await Wait(()=>pc.Snapshot.Messages.Any(m=>m.Text=="fast again") && phone.Snapshot.Messages.Any(m=>m.Text=="fast too"),40000);
        Assert(air.Dials==dials,"Still using the fallback");
    });
    await Test("A resting phone is left alone but still gets messages at once", async () =>
    {
        phone.Resting=true; await Task.Delay(12000);
        var calls=(phone.CheckIns,pc.CheckIns); await Task.Delay(22000);
        Assert((phone.CheckIns,pc.CheckIns)==calls,"Still checking in often");
        Assert(phone.IsOnline(pcId) && pc.IsOnline(phoneId),"A resting device looks offline");
        await pc.SendTextAsync([phoneId],"wake up"); await Wait(()=>phone.Snapshot.Messages.Any(m=>m.Text=="wake up"),4000);
        phone.Resting=false; await Wait(()=>phone.CheckIns>calls.Item1,4000);
        var normal=pc.CheckIns; await Wait(()=>pc.CheckIns>=normal+2,25000);
    });
    await phone.DisposeAsync(); await pc.DisposeAsync();
}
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
sealed class Air
{
    public readonly Dictionary<string,Func<Stream,Task>> Listening=[]; public int Dials,MostAtOnce,CutAfter; private int active;
    public async Task<Stream> Dial(string address)
    {
        Func<Stream,Task>? accept; lock(Listening) if(!Listening.TryGetValue(address,out accept)) throw new IOException("Out of range");
        using var listener=new TcpListener(System.Net.IPAddress.Loopback,0); listener.Start(); var near=new TcpClient(); var pending=listener.AcceptTcpClientAsync(); await near.ConnectAsync((System.Net.IPEndPoint)listener.LocalEndpoint); var far=await pending;
        Interlocked.Increment(ref Dials); MostAtOnce=Math.Max(MostAtOnce,Interlocked.Increment(ref active)); _=accept(far.GetStream());
        return new Cut(this,near.GetStream(),()=>{ Interlocked.Decrement(ref active); near.Dispose(); });
    }
    // Ends the connection part way through, as walking out of range does.
    private sealed class Cut(Air air,Stream inner,Action closed):Stream
    {
        private int read,done;
        public override bool CanRead=>true; public override bool CanWrite=>true; public override bool CanSeek=>false; public override long Length=>0; public override long Position{get=>0;set{}}
        public override void Flush(){} public override long Seek(long o,SeekOrigin s)=>0; public override void SetLength(long v){}
        public override int Read(byte[] b,int o,int c)=>inner.Read(b,o,c); public override void Write(byte[] b,int o,int c)=>inner.Write(b,o,c);
        public override async ValueTask<int> ReadAsync(Memory<byte> b,CancellationToken ct=default) { var n=await inner.ReadAsync(b,ct); read+=n; if(air.CutAfter>0 && read>air.CutAfter) { air.CutAfter=0; Dispose(); throw new IOException("Out of range"); } return n; }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> b,CancellationToken ct=default)=>inner.WriteAsync(b,ct);
        protected override void Dispose(bool d) { if(Interlocked.Exchange(ref done,1)==0) closed(); base.Dispose(d); }
    }
}
sealed class SimulatedLink(Air air,string? address):IFallbackLink
{
    public string? Address=>address; public bool CanDial=>address is null;
    public Task StartAsync(Func<Stream,Task> accept,CancellationToken ct) { if(address is not null) lock(air.Listening) air.Listening[address]=accept; return Task.CompletedTask; }
    public Task<Stream> ConnectAsync(string to,CancellationToken ct)=>air.Dial(to);
    public ValueTask DisposeAsync() { if(address is not null) lock(air.Listening) air.Listening.Remove(address); return ValueTask.CompletedTask; }
}
