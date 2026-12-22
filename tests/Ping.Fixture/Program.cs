using Ping.Core;
using System.Text;

// Optional, explicitly labelled UI fixture. No demonstration data is added by the product.
var root = Path.GetFullPath(Path.Combine(".ping-data", "ui-fixture"));
if(Directory.Exists(root)) throw new InvalidOperationException("UI fixture already exists. Use its existing data instead of overwriting it.");
await using var first = new PingEngine(new EngineOptions(Path.Combine(root,"first"),0,false,"127.0.0.1"));
await using var second = new PingEngine(new EngineOptions(Path.Combine(root,"second"),0,false,"127.0.0.1"));
await first.StartAsync(); await second.StartAsync();
await first.UpdateSettingsAsync(first.Snapshot.Settings with { DeviceName="UI review · test data",Theme="light",Onboarded=true });
await second.UpdateSettingsAsync(second.Snapshot.Settings with { DeviceName="Second instance · test",Onboarded=true });
await second.PairAsync(first.CreateInvitation("127.0.0.1"));
await second.SendTextAsync([first.DeviceId],"That thought from the other device? It's here now. 👋");
await Wait(()=>first.Snapshot.Messages.Count==1);
await first.SendTextAsync([second.DeviceId],"And I can send something straight back.");
await Wait(()=>first.Snapshot.Messages.Any(m=>m.Outgoing && m.State==DeliveryState.Delivered));
await second.SendTextAsync([first.DeviceId],"Try a file, a link, or a bit of code. Everything stays on this network.");
await Wait(()=>first.Snapshot.Messages.Count==3);
await first.SendTextAsync([second.DeviceId],"var message = \"Hello from Ping!\";\nConsole.WriteLine(message);",MessageKind.Code);
await Wait(()=>first.Snapshot.Messages.Any(m=>m.Kind==MessageKind.Code && m.State==DeliveryState.Delivered));
using var notes=new MemoryStream(Encoding.UTF8.GetBytes("# Ping UI review\n\nThis file was transferred between two real local Ping instances.\nThe conversation is synthetic test data.\n"));
await second.QueueFileAsync([first.DeviceId],"project-notes.md",notes);
await Wait(()=>first.Snapshot.Messages.Any(m=>m.Kind==MessageKind.File && m.State==DeliveryState.Delivered));
await Wait(()=>second.Snapshot.Messages.Where(m=>m.Outgoing).All(m=>m.State==DeliveryState.Delivered));
Console.WriteLine("UI fixture created by real TLS transfers: "+Path.Combine(root,"first"));
static async Task Wait(Func<bool> condition) { var start=DateTime.UtcNow; while(!condition()) { if((DateTime.UtcNow-start).TotalSeconds>15) throw new TimeoutException(); await Task.Delay(50); } }
