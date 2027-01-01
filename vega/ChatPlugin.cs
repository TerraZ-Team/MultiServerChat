using System.Text.Json;
using Vega.Contracts.Cluster;
using Vega.Contracts.Commands;
using Vega.Contracts.Messaging;
using Vega.Contracts.Modules;
using Vega.Contracts.Networking;
using Vega.Contracts.Players;
using Vega.PluginSdk;

namespace MultiServerChat;

[ApiVersion(1, 0)]
public sealed class ChatPlugin : VegaPlugin
{
    public override VegaModuleDescriptor Descriptor { get; } =
        new("MultiServerChat", "2.1.1", ["Vega.PluginSdk"]);

    private readonly Dictionary<PlayerSessionId, long> entered = [];
    private readonly Dictionary<string, Guid> lastReceived = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PeerOutbox> peers = new(StringComparer.Ordinal);
    private IPluginConfig<RelaySettings> settings = null!;
    private string localId = "";
    private long nextWarning;

    protected override void Configure()
    {
        settings = Configuration.Use<RelaySettings>("multiserverchat.json", value => value.Validate());
        Commands.Register("msc_reload", "msc.reload", ReloadAsync);
        if (!Cluster.IsAvailable || Cluster.LocalServerId is not { } self)
        {
            Log.Info("MultiServerChat is idle. No cluster transport configured.");
            return;
        }

        localId = self.Value;
        var topic = Cluster.Topic<RelayMessage>("chat");
        foreach (var peer in Cluster.Peers)
        {
            peers.Add(peer.Value, new PeerOutbox(
                work => Tasks.TryRunIo(work, "msc-send"),
                async (message, token) =>
                {
                    if (!settings.Current.CanSend(peer.Value, message.JoinLeave)) return ClusterDeliveryStatus.Rejected;
                    return (await topic.SendAsync(peer, message, token).ConfigureAwait(false)).Status;
                }, WarnDropped));
        }

        topic.Subscribe(ReceiveAsync);
        Chat.OnPublicChatAccepted(OnChat);
        Players.OnEnteredWorld(OnEntered);
        Players.OnLeft(OnLeft);
        Tasks.WhenReady(_ =>
        {
            // Hot reload may happen while players are already online. Do not announce them again.
            Tasks.Post(() =>
            {
                foreach (var player in Players.Snapshots)
                    if (player.WorldId == World.Current && player.SessionId is { } id &&
                        player.Connection?.LoginPhase == ConnectionLoginPhase.FullyConnected)
                        entered.TryAdd(id, Environment.TickCount64);
            }, "msc-existing");
            return ValueTask.CompletedTask;
        });
    }

    private void OnChat(PublicChatAcceptedObservation observation)
    {
        var config = settings.Current;
        if (observation.RoomLocal || !config.SendChat || config.Peers.Length == 0 || observation.RecipientCount == 0 ||
            !Players.TryGetSession(observation.PlayerId, observation.SessionId, observation.WorldId, out _))
            return;
        Relay(config, config.Chat(localId, observation.FormattedText, observation.Color));
    }

    private void OnEntered(PluginPlayer player)
    {
        if (player.WorldId != World.Current || player.SessionId is not { } id || !entered.TryAdd(id, Environment.TickCount64)) return;
        var config = settings.Current;
        Relay(config, config.Presence(localId, player.Name, joined: true));
    }

    private void OnLeft(PlayerSessionClosed player)
    {
        if (!entered.Remove(player.SessionId)) return;
        var config = settings.Current;
        Relay(config, config.Presence(localId, player.PlayerName, joined: false));
    }

    private void Relay(RelaySettings config, RelayMessage? message)
    {
        if (message is null) return;
        foreach (var id in config.Peers)
            if (!peers.TryGetValue(id, out var outbox) || !outbox.TryEnqueue(message))
                WarnDropped();
    }

    private ValueTask ReceiveAsync(PluginClusterMessage<RelayMessage> envelope, CancellationToken token)
    {
        var sender = envelope.Sender.Value;
        var message = envelope.Payload;
        if (token.IsCancellationRequested || !settings.Current.CanDisplay(sender, message)) return ValueTask.CompletedTask;
        long receivedAt = Environment.TickCount64;
        if (!Tasks.Post(() =>
        {
            if (!settings.Current.CanDisplay(sender, message)) return;
            // Each peer sends strictly in order. A lost acknowledgement may repeat the head.
            if (message.Id != Guid.Empty)
            {
                if (lastReceived.GetValueOrDefault(sender) == message.Id) return;
                lastReceived[sender] = message.Id;
            }
            foreach (var player in Players.Online)
                if (player.WorldId == World.Current && player.SessionId is { } id &&
                    entered.TryGetValue(id, out var since) && message.VisibleTo(since, receivedAt) &&
                    (message.JoinLeave || Sandboxes.UsesSharedChat(player.Observer)))
                    player.SendMessage(message.Text, message.Color);
        }, "msc-receive"))
            WarnDropped();
        return ValueTask.CompletedTask;
    }

    private void WarnDropped()
    {
        var now = Environment.TickCount64;
        var previous = Volatile.Read(ref nextWarning);
        if (now >= previous && Interlocked.CompareExchange(ref nextWarning, now + 30000, previous) == previous)
            Log.Warn("MultiServerChat dropped a message. Check cluster peers and load.");
    }

    private async ValueTask<CommandExecutionResult> ReloadAsync(PluginCommandContext cmd, CancellationToken token)
    {
        if (cmd.Arguments.Count != 0) return cmd.Usage();
        RelaySettings config;
        try { config = await settings.ReloadAsync(token).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
        {
            return cmd.Error(GetString("Could not load multiserverchat.json. The previous settings are still active."));
        }
        if (config.Peers.Length == 0 || peers.Count == 0)
            return cmd.Reply(GetString("Settings reloaded. Chat relay is inactive."));
        if (config.Peers.Any(id => !peers.ContainsKey(id)))
            return cmd.Reply(GetString("Settings reloaded. Some peers are missing from cluster.json."));
        return cmd.Success(GetString("MultiServerChat settings reloaded."));
    }
}
