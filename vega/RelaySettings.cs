using System.Globalization;
using System.Text.Json.Serialization;
using Vega.Contracts.Cluster;
using Vega.Contracts.Messaging;

namespace MultiServerChat;

internal sealed record RelaySettings
{
    private const string DefaultFormat = "[c/f44242:({0})] {1}";

    public string ServerName { get; init; } = "";
    public string[] Peers { get; init; } = [];
    public string ChatFormat { get; init; } = DefaultFormat;
    public string JoinFormat { get; init; } = DefaultFormat + " has joined.";
    public string LeaveFormat { get; init; } = DefaultFormat + " has left.";
    public bool SendChat { get; init; } = true;
    public bool SendJoinLeave { get; init; } = true;
    public bool DisplayChat { get; init; } = true;
    public bool DisplayJoinLeave { get; init; } = true;

    internal string? Validate()
    {
        if (ServerName is not { Length: <= 128 } || ServerName.Length > 0 && !RelayMessage.IsLine(ServerName))
            return "ServerName must be empty or a single line of up to 128 characters.";
        if (Peers is not { Length: <= 32 } || Peers.Any(id => !PluginClusterNotification.ValidName(id, 96))
            || Peers.Distinct(StringComparer.Ordinal).Count() != Peers.Length)
            return "Peers must contain at most 32 distinct cluster server IDs.";
        if (!ValidFormat(ChatFormat) || !ValidFormat(JoinFormat) || !ValidFormat(LeaveFormat))
            return "Use a single line of up to 256 characters with {0}, {1} and doubled literal braces.";
        return null;
    }

    // Reject format specifiers and unbounded alignment before calling string.Format.
    private static bool ValidFormat(string format)
    {
        if (!RelayMessage.IsLine(format) || format.Length > 256) return false;
        for (var i = 0; i < format.Length; i++)
        {
            if (format[i] is not ('{' or '}')) continue;
            if (i + 1 < format.Length && format[i] == format[i + 1]) { i++; continue; }
            if (i + 2 >= format.Length || format[i] != '{' || format[i + 1] is not ('0' or '1') ||
                format[i + 2] != '}') return false;
            i += 2;
        }
        return true;
    }

    internal bool CanSend(string peer, bool presence) =>
        (presence ? SendJoinLeave : SendChat) && Peers.Contains(peer, StringComparer.Ordinal);

    internal bool CanDisplay(string peer, RelayMessage message) =>
        (message.JoinLeave ? DisplayJoinLeave : DisplayChat) &&
        Peers.Contains(peer, StringComparer.Ordinal) && RelayMessage.IsLine(message.Text);

    internal RelayMessage? Chat(string localId, string? line, ChatColor? color) =>
        SendChat && line is not null && RelayMessage.IsLine(line)
            ? Format(localId, ChatFormat, line, false, color ?? new(255, 255, 255)) : null;

    internal RelayMessage? Presence(string localId, string name, bool joined) =>
        SendJoinLeave && RelayMessage.IsLine(name)
            ? Format(localId, joined ? JoinFormat : LeaveFormat, name, true, new(255, 255, 0)) : null;

    private RelayMessage? Format(string localId, string format, string value, bool presence, ChatColor color)
    {
        var text = string.Format(CultureInfo.InvariantCulture, format, ServerName.Length > 0 ? ServerName : localId, value);
        return RelayMessage.IsLine(text) ? new(text, presence, color) { Id = Guid.NewGuid() } : null;
    }
}

internal sealed record RelayMessage(
    [property: JsonRequired] string Text,
    [property: JsonRequired] bool JoinLeave,
    [property: JsonRequired] ChatColor Color)
{
    // Optional for peers still running the previous wire format.
    public Guid Id { get; init; }
    public int AgeMs { get; init; }

    internal bool VisibleTo(long enteredAt, long receivedAt) =>
        AgeMs is >= 0 and < PeerOutbox.LifetimeMs && receivedAt - enteredAt >= AgeMs;

    // Under the cluster's 16 KiB limit even when JSON escapes each character as a Unicode literal.
    internal static bool IsLine(string? text) =>
        text is { Length: <= 1536 } && !string.IsNullOrWhiteSpace(text) &&
        !text.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029');
}
