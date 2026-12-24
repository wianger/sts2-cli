using System.Collections.Concurrent;

namespace Sts2Headless;

/// <summary>
/// Runs continuations at once on the thread that posts them, so that async engine code stays synchronous.
/// Posts made while one is running are queued and follow it. Effects that wait for the player continue on
/// pool threads, so posts can come from several threads.
/// </summary>
internal class InlineSynchronizationContext : SynchronizationContext
{
    private readonly ConcurrentQueue<(SendOrPostCallback Callback, object? State)> _queue = new();
    private volatile bool _executing;

    public override void Post(SendOrPostCallback d, object? state)
    {
        _queue.Enqueue((d, state));
        if (!_executing) Pump();
    }

    public override void Send(SendOrPostCallback d, object? state) => d(state);

    public void Pump()
    {
        while (_queue.TryDequeue(out var item))
        {
            _executing = true;
            try { item.Callback(item.State); }
            finally { _executing = false; }
        }
    }
}
