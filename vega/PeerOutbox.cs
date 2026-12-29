using Vega.Contracts.Cluster;

namespace MultiServerChat;

// A slow or unavailable peer must not hold up chat on another one.
internal sealed class PeerOutbox(
    Func<Func<CancellationToken, ValueTask>, bool> schedule,
    Func<RelayMessage, CancellationToken, ValueTask<ClusterDeliveryStatus>> deliver,
    Action warn)
{
    // Long enough for a local process restart. Work remains bounded per destination.
    internal const int LifetimeMs = 45_000;
    private readonly Lock gate = new();
    private readonly Queue<(RelayMessage Message, long Started)> pending = new();
    private bool draining;

    public bool TryEnqueue(RelayMessage message)
    {
        lock (gate)
        {
            if (pending.Count >= 32) return false;
            pending.Enqueue((message, Environment.TickCount64));
            if (draining) return true;
            draining = true;
            if (schedule(DrainAsync)) return true;
            draining = false;
            pending.Clear();
            return false;
        }
    }

    private async ValueTask DrainAsync(CancellationToken token)
    {
        while (true)
        {
            (RelayMessage Message, long Started) item;
            lock (gate)
            {
                if (token.IsCancellationRequested || !pending.TryDequeue(out item))
                {
                    draining = false;
                    pending.Clear();
                    return;
                }
            }

            try
            {
                int backoff = 200;
                while (true)
                {
                    long age = Environment.TickCount64 - item.Started;
                    if (age >= LifetimeMs) { warn(); break; }
                    var message = age == 0 ? item.Message : item.Message with { AgeMs = (int)age };
                    var status = await deliver(message, token).ConfigureAwait(false);
                    if (status is ClusterDeliveryStatus.Delivered or ClusterDeliveryStatus.Duplicate) break;
                    if (status is not (ClusterDeliveryStatus.Unavailable or ClusterDeliveryStatus.TimedOut or ClusterDeliveryStatus.Failed))
                    {
                        warn();
                        break;
                    }
                    long remaining = LifetimeMs - (Environment.TickCount64 - item.Started);
                    if (remaining <= 0) { warn(); break; }
                    await Task.Delay((int)Math.Min(remaining, backoff), token).ConfigureAwait(false);
                    backoff = Math.Min(backoff * 2, 2000);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // The next iteration discards the remaining messages on retirement.
            }
            catch (Exception)
            {
                // A transient transport failure cannot strand the rest of this peer's queue.
                warn();
            }
        }
    }
}
