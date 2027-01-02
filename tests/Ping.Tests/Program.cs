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
{
    string Dir(string name)=>Path.Combine(root,name); string[] Copies(string name)=>Directory.GetFiles(Path.Combine(Dir(name),"Outbox"));
    var hereSecrets=new MemorySecrets(); var goneSecrets=new MemorySecrets(); PingEngine Make(string name,MemorySecrets secrets,int port=0)=>new(new EngineOptions(Dir(name),port,false,"127.0.0.1"),secrets);
    var me=Make("me",hereSecrets); var near=Make("near",new MemorySecrets()); var gone=Make("gone",goneSecrets);
    await me.StartAsync(); await near.StartAsync(); await gone.StartAsync();
    await me.PairAsync(near.CreateInvitation("127.0.0.1")); await me.PairAsync(gone.CreateInvitation("127.0.0.1"));
    var (nearId,goneId,gonePort)=(near.DeviceId,gone.DeviceId,gone.Port);
    await Test("Quick messages arrive in the order they were sent", async () =>
    {
        for(var i=0;i<40;i++) await me.SendTextAsync([nearId],$"order {i}");
        await Wait(()=>near.Snapshot.Messages.Count(m=>m.Text.StartsWith("order "))==40,20000);
        var expected=Enumerable.Range(0,40).Select(i=>$"order {i}").ToArray(); var got=near.Snapshot.Messages.Where(m=>m.Text.StartsWith("order ")).ToArray();
        Assert(got.Select(m=>m.Text).SequenceEqual(expected),"Arrived out of order"); Assert(got.OrderBy(m=>m.Created).Select(m=>m.Text).SequenceEqual(expected),"Shown out of order");
    });
    await gone.DisposeAsync();
    for(var i=0;i<12;i++) await me.SendTextAsync([goneId],$"for later {i}");
    await me.QueueFileAsync([goneId],"later.bin",new MemoryStream(new byte[1000]));
    var queued=DateTimeOffset.UtcNow;
    await Test("A device that is closed does not hold up messages to others", async () =>
    {
        await Task.Delay(1500); await me.SendTextAsync([nearId],"past the closed one");
        await Wait(()=>near.Snapshot.Messages.Any(m=>m.Text=="past the closed one"),3000);
    });
    await Test("A device that stops answering does not hold up messages to others", async () =>
    {
        // Accepts connections and then says nothing, like a frozen computer.
        using var silent=new TcpListener(System.Net.IPAddress.Loopback,gonePort); silent.Start(); await Task.Delay(9000);
        for(var i=0;i<4;i++) { await me.SendTextAsync([nearId],$"past the silent one {i}"); await Wait(()=>near.Snapshot.Messages.Any(m=>m.Text==$"past the silent one {i}"),2500); await Task.Delay(1500); }
    });
    await Test("Messages that waited arrive in order with the time they were sent", async () =>
    {
        gone=Make("gone",goneSecrets,gonePort); await gone.StartAsync();
        await Wait(()=>gone.Snapshot.Messages.Count(m=>m.State==DeliveryState.Delivered)==13,45000);
        var got=gone.Snapshot.Messages.Where(m=>m.Kind==MessageKind.Text).OrderBy(m=>m.Created).ToArray();
        Assert(got.Select(m=>m.Text).SequenceEqual(Enumerable.Range(0,12).Select(i=>$"for later {i}")),"Out of order");
        Assert(gone.Snapshot.Messages.All(m=>m.Created<queued.AddSeconds(1)),"Arrival time shown instead of sent time");
    });
    await Test("Sent time does not depend on the other device's clock", () =>
    {
        foreach(var wrong in new[]{TimeSpan.FromHours(-9),TimeSpan.Zero,TimeSpan.FromDays(400)})
        {
            var clock=DateTimeOffset.UtcNow+wrong; var sent=PingEngine.SentAt(new Packet{Clock=clock,Message=new ChatMessage{Created=clock.AddMinutes(-10)}});
            Assert((DateTimeOffset.UtcNow.AddMinutes(-10)-sent).Duration()<TimeSpan.FromSeconds(5),"Wrong sent time");
        }
        foreach(var packet in new[]{new Packet{Message=new ChatMessage{Created=DateTimeOffset.UtcNow.AddDays(-3)}},new Packet{Clock=DateTimeOffset.UtcNow,Message=new ChatMessage{Created=DateTimeOffset.UtcNow.AddDays(3)}}}) Assert((DateTimeOffset.UtcNow-PingEngine.SentAt(packet)).Duration()<TimeSpan.FromSeconds(5),"Implausible time was used");
        return Task.CompletedTask;
    });
    await Test("Copies of sent files are removed with the last message that uses them", async () =>
    {
        await me.ClearHistoryAsync(); Assert(Copies("me").Length==0,"Copy left after clearing history");
        await me.QueueFileAsync([nearId,goneId],"shared.bin",new MemoryStream(new byte[5000]));
        await Wait(()=>me.Snapshot.Messages.Count(m=>m.FileName=="shared.bin" && m.State==DeliveryState.Delivered)==2);
        var ids=me.Snapshot.Messages.Where(m=>m.FileName=="shared.bin").Select(m=>m.Id).ToArray();
        Assert(Copies("me").Length==1,"The copy must stay available for previews and forwarding");
        await me.DeleteMessageAsync(ids[0]); Assert(Copies("me").Length==1,"Copy removed while another message uses it");
        await me.DeleteMessageAsync(ids[1]); Assert(Copies("me").Length==0,"Copy left after deleting its messages");
        Assert(File.Exists(near.Snapshot.Messages.Single(m=>m.FileName=="shared.bin").LocalPath),"The received file was removed");
        await near.ClearHistoryAsync(); Assert(Directory.GetFiles(Path.Combine(Dir("near"),"Downloads"),"*shared.bin",SearchOption.AllDirectories).Length==1,"Clearing history removed a received file");
    });
    await Test("A file that cannot be sent does not hold up the next one", async () =>
    {
        await me.QueueFileAsync([nearId],"broken.bin",new MemoryStream(new byte[100]),startPaused:true); var broken=me.Snapshot.Messages.Single(m=>m.FileName=="broken.bin");
        File.Delete(broken.LocalPath!); await me.SetTransferStateAsync(broken.Id,DeliveryState.Pending);
        await me.QueueFileAsync([nearId],"fine.bin",new MemoryStream(new byte[100]));
        await Wait(()=>near.Snapshot.Messages.Any(m=>m.FileName=="fine.bin" && m.State==DeliveryState.Delivered)); await me.DeleteMessageAsync(broken.Id);
    });
    await Test("Startup removes unused copies and keeps queued ones", async () =>
    {
        await gone.DisposeAsync(); await me.ClearHistoryAsync(); await me.QueueFileAsync([goneId],"waiting.bin",new MemoryStream(new byte[700])); await me.DisposeAsync();
        await File.WriteAllTextAsync(Path.Combine(Dir("me"),"Outbox",Guid.NewGuid().ToString("N")),"left by an earlier version");
        me=Make("me",hereSecrets); await me.StartAsync();
        var waiting=me.Snapshot.Messages.Single(m=>m.FileName=="waiting.bin"); Assert(Copies("me").SequenceEqual([waiting.LocalPath!]),"Wrong copies kept");
        gone=Make("gone",goneSecrets,gonePort); await gone.StartAsync(); await Wait(()=>gone.Snapshot.Messages.Any(m=>m.FileName=="waiting.bin" && m.State==DeliveryState.Delivered),20000);
    });
    await me.DisposeAsync(); await near.DisposeAsync(); await gone.DisposeAsync();
}
{
    string Dir(string name)=>Path.Combine(root,name); var home=Path.Combine(Dir("assistant"),"Data","Ping");
    var here=new PingEngine(new EngineOptions(home,0,false,"127.0.0.1",true,Dir("assistant")),new MemorySecrets()); var phone=new PingEngine(new EngineOptions(Dir("assistant-phone"),0,false,"127.0.0.1"),new MemorySecrets());
    // Speaks to the helper exactly as an assistant does: JSON lines in, JSON lines out.
    async Task<JsonElement[]> Talk(params string[] lines)
    {
        using var input=new MemoryStream(Encoding.UTF8.GetBytes(string.Join("\n",lines)+"\n")); using var output=new MemoryStream(); await AssistantHelper.RunAsync(home,input,output);
        return Encoding.UTF8.GetString(output.ToArray()).Split('\n',StringSplitOptions.RemoveEmptyEntries).Select(l=>JsonDocument.Parse(l).RootElement).ToArray();
    }
    async Task<(string Text,bool Failed)> Call(string tool,object arguments)
    {
        var result=(await Talk(JsonSerializer.Serialize(new{jsonrpc="2.0",id=7,method="tools/call",@params=new{name=tool,arguments}}))).Single().GetProperty("result");
        return (result.GetProperty("content")[0].GetProperty("text").GetString()!,result.GetProperty("isError").GetBoolean());
    }
    await Test("The assistant helper follows the protocol and offers only three actions", async () =>
    {
        var hello=(await Talk("{\"jsonrpc\":\"2.0\",\"id\":\"a\",\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-06-18\"}}","{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}")).Single();
        Assert(hello.GetProperty("id").GetString()=="a" && hello.GetProperty("result").GetProperty("protocolVersion").GetString()=="2025-06-18","Handshake failed");
        var tools=(await Talk("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/list\"}")).Single().GetProperty("result").GetProperty("tools").EnumerateArray().Select(t=>t.GetProperty("name").GetString()).ToArray();
        Assert(tools.SequenceEqual(["list_devices","send_text","send_file"]),"Unexpected tools");
        int Code(JsonElement e)=>e.GetProperty("error").GetProperty("code").GetInt32();
        Assert(Code((await Talk("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"resources/list\"}")).Single())==-32601 && Code((await Talk("nonsense")).Single())==-32700,"Wrong error");
    });
    await Test("An assistant needs a running Ping and the user's permission", async () =>
    {
        var closed=await Call("list_devices",new{}); Assert(closed.Failed && closed.Text.Contains("not running"),"Missing hint that Ping is closed");
        await here.StartAsync(); await phone.StartAsync(); await here.PairAsync(phone.CreateInvitation("127.0.0.1")); await here.RenamePeerAsync(phone.DeviceId,"My Phone");
        var refused=await Call("send_text",new{device="My Phone",text="not allowed"}); Assert(refused.Failed && refused.Text.Contains("turned off") && here.Snapshot.Messages.Count==0,"Sent without permission");
        await here.UpdateSettingsAsync(here.Snapshot.Settings with { AssistantAccess=true });
        var list=await Call("list_devices",new{}); Assert(!list.Failed && list.Text.Contains("My Phone") && list.Text.Contains("online"),"Device not listed");
    });
    await Test("Nothing an assistant asks for is sent without the user's approval", async () =>
    {
        async Task<AssistantAsk> Asked() { await Wait(()=>here.AssistantAsks.Count>0); return here.AssistantAsks[0]; }
        var noWindow=await Call("send_text",new{device="My Phone",text="nobody there"}); Assert(noWindow.Failed && noWindow.Text.Contains("no window"),noWindow.Text);
        void Window(){} here.AssistantAsked+=Window;
        var call=Call("send_text",new{device="My Phone",text="refuse me"}); var ask=await Asked();
        Assert(ask.Content=="refuse me" && ask.PeerId==here.Snapshot.Peers.Single().Id && here.Snapshot.Messages.Count==0,"Wrong question, or sent before the answer");
        here.AnswerAssistant("something else",true); Assert(here.AssistantAsks.Count==1,"A different answer was accepted");
        here.AnswerAssistant(ask.Id,false); var no=await call; Assert(no.Failed && no.Text.Contains("chose not to"),no.Text);
        here.AssistantWait=TimeSpan.FromMilliseconds(400); var late=await Call("send_text",new{device="My Phone",text="ignore me"}); Assert(late.Failed && late.Text.Contains("did not answer") && here.AssistantAsks.Count==0,late.Text); here.AssistantWait=TimeSpan.FromSeconds(45);
        call=Call("send_text",new{device="My Phone",text="too late"}); ask=await Asked(); await here.UpdateSettingsAsync(here.Snapshot.Settings with { AssistantAccess=false }); here.AnswerAssistant(ask.Id,true);
        Assert((await call).Failed,"Sent after the setting was turned off"); await here.UpdateSettingsAsync(here.Snapshot.Settings with { AssistantAccess=true });
        var path=Path.Combine(root,"approved.txt"); await File.WriteAllTextAsync(path,"approved"); var file=Call("send_file",new{device="My Phone",path}); ask=await Asked();
        Assert(ask.Kind==MessageKind.File && ask.Content==path && ask.Size==8,"The question does not show the real file");
        if(OperatingSystem.IsWindows()) await ThrowsAny(()=>File.WriteAllTextAsync(path,"swapped!"));
        here.AnswerAssistant(ask.Id,true); Assert(!(await file).Failed,"Approved file was not sent");
        Assert(await File.ReadAllTextAsync(phone.Snapshot.Messages.Single(m=>m.FileName=="approved.txt").LocalPath!)=="approved" && phone.Snapshot.Messages.Count==1,"Something unapproved arrived");
        here.AssistantAsked-=Window; here.AssistantAsked+=()=>{ foreach(var next in here.AssistantAsks) here.AnswerAssistant(next.Id,true); };
    });
    await Test("An assistant can send text and files", async () =>
    {
        var text=await Call("send_text",new{device="my phone",text="Grüße 👋\nline two"}); Assert(!text.Failed && text.Text.Contains("delivered"),text.Text);
        Assert(phone.Snapshot.Messages.Any(m=>m.Text=="Grüße 👋\nline two" && !m.Outgoing),"Text differs");
        var bytes=RandomNumberGenerator.GetBytes(300_000); var path=Path.Combine(root,"holiday photo.bin"); await File.WriteAllBytesAsync(path,bytes);
        var file=await Call("send_file",new{device=here.Snapshot.Peers.Single().Id[..12],path}); Assert(!file.Failed && file.Text.Contains("delivered"),file.Text);
        Assert((await File.ReadAllBytesAsync(phone.Snapshot.Messages.Single(m=>m.FileName=="holiday photo.bin").LocalPath!)).SequenceEqual(bytes) && File.Exists(path),"File differs or the original is gone");
    });
    await Test("An assistant gets clear errors and cannot send Ping's own data", async () =>
    {
        var count=here.Snapshot.Messages.Count;
        foreach(var (arguments,expected) in new (object,string)[]{(new{device="Tablet",path=Path.Combine(root,"holiday photo.bin")},"My Phone"),(new{device="My Phone",path="notes.txt"},"full path"),(new{device="My Phone",path=Path.Combine(root,"missing.txt")},"no file"),(new{device="My Phone",path=root},"folder"),(new{device="My Phone",path=Path.Combine(home,"history.ping")},"own data"),(new{device="My Phone"},"full path")})
        { var answer=await Call("send_file",arguments); Assert(answer.Failed && answer.Text.Contains(expected),answer.Text); }
        Assert((await Call("send_text",new{text="to whom?"})).Failed && here.Snapshot.Messages.Count==count,"Something was queued");
    });
    await Test("An assistant cannot reach Ping's keys, but can send a download", async () =>
    {
        // The Windows app keeps its keys in a folder beside the data folder.
        var keys=Path.Combine(Dir("assistant"),"Settings"); Directory.CreateDirectory(keys); var key=Path.Combine(keys,"securestorage.dat"); await File.WriteAllTextAsync(key,"secret");
        var tries=new List<string>{key,Path.Combine(home,"Downloads","..","..","..","Settings","securestorage.dat"),Path.Combine(home,"Downloads","..","history.ping")};
        if(OperatingSystem.IsWindows())
        {
            var link=Path.Combine(root,"shortcut"); using var make=System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe",$"/c mklink /J \"{link}\" \"{keys}\""){CreateNoWindow=true,RedirectStandardOutput=true})!; await make.WaitForExitAsync();
            Assert(File.Exists(Path.Combine(link,"securestorage.dat")),"The test link was not made"); tries.Add(Path.Combine(link,"securestorage.dat")); tries.Add(@"\\?\"+key); tries.Add(key.ToUpperInvariant());
        }
        var count=here.Snapshot.Messages.Count;
        foreach(var path in tries) { var answer=await Call("send_file",new{device="My Phone",path}); Assert(answer.Failed && (answer.Text.Contains("own data") || answer.Text.Contains("normal file path")),path+": "+answer.Text); }
        Assert(here.Snapshot.Messages.Count==count,"A key file was queued");
        var download=Path.Combine(home,"Downloads","received.txt"); await File.WriteAllTextAsync(download,"fine"); var sent=await Call("send_file",new{device="My Phone",path=download}); Assert(!sent.Failed,sent.Text);
    });
    await Test("An assistant is told when a device is offline", async () =>
    {
        var phoneId=phone.DeviceId; await phone.DisposeAsync(); await Wait(()=>!here.IsOnline(phoneId),30000);
        var later=await Call("send_text",new{device="My Phone",text="for later"}); Assert(!later.Failed && later.Text.Contains("offline") && later.Text.Contains("queued"),later.Text);
    });
    await here.DisposeAsync();
}
await Test("Received files get their own names in the Downloads folder and never replace one", async () =>
{
    var folder=Path.Combine(root,"real downloads"); Directory.CreateDirectory(folder); await File.WriteAllTextAsync(Path.Combine(folder,"report.txt"),"mine");
    await using var from=new PingEngine(new EngineOptions(Path.Combine(root,"dl-from"),0,false,"127.0.0.1"),new MemorySecrets());
    var data=Path.Combine(root,"dl-to"); var secrets=new MemorySecrets(); var options=new EngineOptions(data,0,false,"127.0.0.1");
    // First as an earlier version would have left it: in Ping's own folder, with the message ID in the name.
    var to=new PingEngine(options,secrets); await from.StartAsync(); await to.StartAsync(); await from.PairAsync(to.CreateInvitation("127.0.0.1"));
    async Task Send(string name,string text) { using var input=new MemoryStream(Encoding.UTF8.GetBytes(text)); await from.QueueFileAsync([to.DeviceId],name,input); await Wait(()=>to.Snapshot.Messages.Any(m=>m.FileName==name&&m.State==DeliveryState.Delivered&&File.ReadAllText(m.LocalPath!)==text)); }
    await Send("old.txt","from before"); var id=to.DeviceId; var before=to.Snapshot.Messages.Single(); await to.DisposeAsync();
    var oldPath=Path.Combine(data,"Downloads",from.DeviceId,before.Id+"-old.txt"); Directory.CreateDirectory(Path.GetDirectoryName(oldPath)!); File.Move(before.LocalPath!,oldPath);
    var orphan=Path.Combine(data,"Downloads",from.DeviceId,Guid.NewGuid().ToString("N")+"-deleted message.txt"); await File.WriteAllTextAsync(orphan,"orphan"); await File.WriteAllTextAsync(orphan+".ping-part","half");
    var store=new EncryptedStateStore(data,secrets); var saved=await store.LoadAsync(); saved.Messages.Single().LocalPath=oldPath; await store.SaveAsync(saved);
    to=new PingEngine(options with { DownloadDirectory=folder },secrets); await to.StartAsync(); Assert(to.DeviceId==id,"Identity changed");
    await Wait(()=>to.Snapshot.Messages.Single().LocalPath==Path.Combine(folder,"old.txt") && File.Exists(Path.Combine(folder,"deleted message.txt")));
    Assert(await File.ReadAllTextAsync(Path.Combine(folder,"old.txt"))=="from before" && !File.Exists(oldPath) && File.Exists(orphan+".ping-part"),"Old files moved wrongly");
    await from.PairAsync(to.CreateInvitation("127.0.0.1"));
    await Send("report.txt","theirs"); await Send("photo.jpg","new");
    Assert(await File.ReadAllTextAsync(Path.Combine(folder,"report.txt"))=="mine","An existing file was replaced");
    Assert(to.Snapshot.Messages.Single(m=>m.FileName=="report.txt").LocalPath==Path.Combine(folder,"report (1).txt"),"Second name wrong");
    Assert(Directory.GetFiles(folder).Select(Path.GetFileName).Order().SequenceEqual(new[]{"deleted message.txt","old.txt","photo.jpg","report (1).txt","report.txt"}.Order()),"Unexpected files: "+string.Join(", ",Directory.GetFiles(folder)));
    // A folder that cannot be used must not lose the file.
    var blocked=Path.Combine(root,"blocked"); Directory.CreateDirectory(blocked); await to.UpdateSettingsAsync(to.Snapshot.Settings with { DownloadDirectory=blocked }); Directory.Delete(blocked); await File.WriteAllTextAsync(blocked,"a file, not a folder");
    await Send("safe.txt","kept"); Assert(to.Snapshot.Messages.Single(m=>m.FileName=="safe.txt").LocalPath==Path.Combine(data,"Downloads","safe.txt"),"Fallback folder not used");
    // The user's own choice survives a restart.
    var chosen=Path.Combine(root,"chosen"); await to.UpdateSettingsAsync(to.Snapshot.Settings with { DownloadDirectory=chosen }); await to.DisposeAsync();
    to=new PingEngine(options with { DownloadDirectory=folder },secrets); await to.StartAsync(); Assert(to.Snapshot.Settings.DownloadDirectory==chosen,"Chosen folder replaced"); await to.DisposeAsync();
});
await Test("A file that does not fit is refused before it is sent, and can be resumed", async () =>
{
    Assert(DownloadFolder.FreeSpace(root) is > 0,"Free space unknown");
    var small=Path.Combine(root,"small disk"); var large=Path.Combine(root,"large disk"); const long mb=1024*1024; long free=17*mb;
    await using var from=new PingEngine(new EngineOptions(Path.Combine(root,"full-from"),0,false,"127.0.0.1"),new MemorySecrets());
    await using var to=new PingEngine(new EngineOptions(Path.Combine(root,"full-to"),0,false,"127.0.0.1",DownloadDirectory:small),new MemorySecrets());
    to.FreeSpace=folder=>folder==small?free:1000*mb;
    await from.StartAsync(); await to.StartAsync(); await to.UpdateSettingsAsync(to.Snapshot.Settings with { DeviceName="Phone" }); await from.PairAsync(to.CreateInvitation("127.0.0.1"));
    var bytes=new byte[3*mb]; Random.Shared.NextBytes(bytes);
    async Task Send(string name) { using var input=new MemoryStream(bytes); await from.QueueFileAsync([to.DeviceId],name,input); await Wait(()=>from.Snapshot.Messages.Any(m=>m.FileName==name&&m.State==DeliveryState.Paused)); }
    ChatMessage Sent(string name)=>from.Snapshot.Messages.Single(m=>m.FileName==name); ChatMessage Got(string name)=>to.Snapshot.Messages.Single(m=>m.FileName==name);
    await Send("big.bin");
    Assert(Sent("big.bin").Error=="Not enough space on Phone",Sent("big.bin").Error??"no reason"); Assert(Got("big.bin") is { State:DeliveryState.Paused, Error:"Not enough space on this device" },"Receiver not told");
    Assert(Directory.GetFiles(small).Length==0,"Something was left behind"); await Task.Delay(6000); Assert(Sent("big.bin").State==DeliveryState.Paused,"Tried again by itself");
    await from.SendTextAsync([to.DeviceId],"still works"); await Wait(()=>to.Snapshot.Messages.Any(m=>m.Text=="still works"));
    free=100*mb; await from.SetTransferStateAsync(Sent("big.bin").Id,DeliveryState.Pending); await Wait(()=>Sent("big.bin").State==DeliveryState.Delivered);
    Assert(Got("big.bin") is { State:DeliveryState.Delivered, Error:null } && File.ReadAllBytes(Got("big.bin").LocalPath!).SequenceEqual(bytes),"Resumed file differs");
    free=mb; await Send("other.bin"); await to.UpdateSettingsAsync(to.Snapshot.Settings with { DownloadDirectory=large }); await from.SetTransferStateAsync(Sent("other.bin").Id,DeliveryState.Pending);
    await Wait(()=>Got("other.bin").State==DeliveryState.Delivered); Assert(Got("other.bin").LocalPath==Path.Combine(large,"other.bin"),"New folder not used");
    // Pausing by hand must not show the old reason.
    await Send2(); async Task Send2() { await to.UpdateSettingsAsync(to.Snapshot.Settings with { DownloadDirectory=small }); await Send("third.bin"); await from.SetTransferStateAsync(Sent("third.bin").Id,DeliveryState.Cancelled); Assert(Sent("third.bin").Error is null,"Old reason kept"); }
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
