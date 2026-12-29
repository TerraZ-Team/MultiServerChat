using System.Text.Json;
using MultiServerChat;
using Vega.Contracts.Cluster;
using Vega.Contracts.Messaging;

int checks = 0;
void Check(bool expected, string name)
{
    checks++;
    if (!expected) throw new Exception($"Check failed: {name}");
}

var defaults = new RelaySettings();
Check(defaults.Validate() is null, "valid defaults");
var settings = defaults with { Peers = ["lobby", "fun"], ServerName = "Survival" };
Check(settings.Validate() is null, "valid configuration");
foreach (string[] bad in new string[][] { ["."], [".."], ["Fun", "Fun"], [""], ["a/b"], [null!], null!,
    [new string('a', 97)], Enumerable.Range(0, 33).Select(i => $"world{i}").ToArray() })
    Check((settings with { Peers = bad }).Validate() is not null, "invalid peers");
foreach (string format in new[] { "{0,1000000}", "{2}", "{x}", "{{}", "}", "{0:x}", "\r", "   ", null!, new string('x', 257) })
    Check((settings with { JoinFormat = format }).Validate() is not null, "invalid format");
Check((settings with { ServerName = "Lobby\n" }).Validate() is not null, "invalid server name");
var style = settings with { ChatFormat = "{{{0}}} {1}" };
Check(style.Validate() is null && style.Chat("srv", "One: Привет!", null)?.Text == "{Survival} One: Привет!", "escaped braces");

var chat = settings.Chat("survival", "[VIP]One!: こんにちは {0}", new ChatColor(1, 2, 3))!;
Check(chat.Text == "[c/f44242:(Survival)] [VIP]One!: こんにちは {0}" && chat.Color == new ChatColor(1, 2, 3) && !chat.JoinLeave, "chat");
var presence = settings.Presence("srv", "One", true)!;
Check(presence.Text == "[c/f44242:(Survival)] One has joined." && presence.JoinLeave && presence.Color == new ChatColor(255, 255, 0), "join");
Check(defaults.Presence("survival", "One", false)?.Text == "[c/f44242:(survival)] One has left.", "leave and server id fallback");
Check((settings with { LeaveFormat = "[{0}] {1} ушёл." }).Presence("srv", "One", false)?.Text == "[Survival] One ушёл.", "override");
Check(!defaults.CanDisplay("fun", chat) && !defaults.CanSend("fun", false), "deny by default");
Check(!settings.CanDisplay("Fun", chat) && !settings.CanSend("build", false), "exact peer allowlist");
foreach (var text in new[] { null!, " ", "a\0b", "x\ny", "\u2028", "a\u2029b", new string('x', 1537) })
{
    Check(!settings.CanDisplay("fun", chat with { Text = text }), "unsafe incoming message");
    Check(settings.Chat("srv", text, null) is null, "unsafe outgoing message");
}
Check(settings.Chat("srv", new string('x', 1536), null) is null, "limit after formatting");
var worst = chat with { Text = new string('\u0300', 1536) };
var bytes = JsonSerializer.SerializeToUtf8Bytes(worst, JsonSerializerOptions.Web);
Check(bytes.Length < PluginClusterNotification.MaximumPayloadBytes &&
    JsonSerializer.Deserialize<RelayMessage>(bytes, JsonSerializerOptions.Web) == worst, "wire size and round-trip");
try { JsonSerializer.Deserialize<RelayMessage>("{}"); Check(false, "required fields"); }
catch (JsonException) { Check(true, "required fields"); }
for (int i = 0; i < 16; i++)
{
    var flags = settings with
    {
        SendChat = (i & 1) != 0, SendJoinLeave = (i & 2) != 0,
        DisplayChat = (i & 4) != 0, DisplayJoinLeave = (i & 8) != 0
    };
    Check((flags.Chat("srv", "Hi", null) is not null) == flags.SendChat &&
          flags.CanSend("fun", false) == flags.SendChat, "send chat switch");
    Check((flags.Presence("srv", "One", true) is not null) == flags.SendJoinLeave &&
          flags.CanSend("fun", true) == flags.SendJoinLeave, "send presence switch");
    Check(flags.CanDisplay("lobby", chat) == flags.DisplayChat, "display chat switch");
    Check(flags.CanDisplay("lobby", presence) == flags.DisplayJoinLeave, "display presence switch");
}

var workers = new Queue<Func<CancellationToken, ValueTask>>();
var sent = new List<string>();
bool admit = false;
int dropped = 0;
var outbox = new PeerOutbox(work =>
{
    if (!admit) return false;
    workers.Enqueue(work);
    return true;
}, (line, _) =>
{
    sent.Add(line.Text);
    if (line.Text == "2") throw new IOException();
    return ValueTask.FromResult(line.Text != "3" ? ClusterDeliveryStatus.Delivered : ClusterDeliveryStatus.Rejected);
}, () => dropped++);
Check(!outbox.TryEnqueue(chat) && workers.Count == 0, "full SDK work quota");
admit = true;
for (var i = 0; i < 32; i++) Check(outbox.TryEnqueue(chat with { Text = i.ToString() }), "bounded admission");
Check(!outbox.TryEnqueue(chat) && workers.Count == 1, "per-peer bound and single worker");
await workers.Dequeue()(CancellationToken.None);
Check(sent.SequenceEqual(Enumerable.Range(0, 32).Select(i => i.ToString())) && dropped == 2, "FIFO and failed sends");
Check(outbox.TryEnqueue(chat), "restart idle worker");
await workers.Dequeue()(new CancellationToken(canceled: true));
Check(sent.Count == 32 && workers.Count == 0, "retirement drops pending work");
Check(outbox.TryEnqueue(chat), "queue recovery");
await workers.Dequeue()(CancellationToken.None);
Check(sent.Last() == chat.Text, "delivery after transient failure");
var attempts = new List<RelayMessage>();
var retry = new PeerOutbox(job => { workers.Enqueue(job); return true; }, (message, _) =>
{
    attempts.Add(message);
    return ValueTask.FromResult(attempts.Count switch
    {
        1 => ClusterDeliveryStatus.Unavailable,
        2 => ClusterDeliveryStatus.TimedOut,
        3 => ClusterDeliveryStatus.Duplicate,
        _ => ClusterDeliveryStatus.Delivered
    });
}, () => throw new Exception("Unexpected drop"));
Check(retry.TryEnqueue(chat) && retry.TryEnqueue(presence), "restart admission");
await workers.Dequeue()(CancellationToken.None);
Check(chat.Id != Guid.Empty && chat.Id != presence.Id && attempts.Select(m => m.Id)
    .SequenceEqual(new[] { chat.Id, chat.Id, chat.Id, presence.Id }), "stable ID and FIFO across retries");
Check(attempts[2].AgeMs >= 450 && attempts[3].AgeMs >= attempts[2].AgeMs - 50, "queue age");
Check(attempts[2].VisibleTo(0, 10_000) && !attempts[2].VisibleTo(9_950, 10_000), "no backlog to later arrivals");
Check(!(chat with { AgeMs = -1 }).VisibleTo(0, 100) &&
      !(chat with { AgeMs = PeerOutbox.LifetimeMs }).VisibleTo(0, 100_000), "age bounds");
using var stop = new CancellationTokenSource();
attempts.Clear();
Check(retry.TryEnqueue(chat) && retry.TryEnqueue(presence), "retirement during retry");
var draining = workers.Dequeue()(stop.Token);
stop.Cancel();
await draining;
Check(attempts.Count == 1, "cancellation during backoff");
Console.WriteLine($"PASS: {checks} checks");
