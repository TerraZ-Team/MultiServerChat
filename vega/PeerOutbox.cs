namespace MultiServerChat;

// A slow or unavailable peer must not hold up chat on another one.
internal sealed class PeerOutbox(
    Func<Func<CancellationToken, ValueTask>, bool> schedule,
    Func<RelayMessage, CancellationToken, ValueTask<bool>> deliver,
    Action warn)
{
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
                if (Environment.TickCount64 - item.Started > 5000 ||
                    !await deliver(item.Message, token).ConfigureAwait(false))
                    warn();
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
