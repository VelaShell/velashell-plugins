using VelaShell.PluginSdk.Hosting;

namespace VelaShell.Plugin.Rdp;

internal sealed class RdpWorkerPool(IPluginWorkers workers) : IAsyncDisposable
{
    internal const int Capacity = 4;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly List<Slot> _slots = [];
    private bool _disposed;

    internal async Task<Lease> RentAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            foreach (Slot dead in _slots.Where(static slot => !slot.Client.IsRunning).ToArray())
            {
                _slots.Remove(dead);
                await dead.Client.DisposeAsync().ConfigureAwait(false);
            }
            Slot slot;
            if (_slots.Count < Capacity)
            {
                IPluginWorkerClient client = await workers.StartAsync(typeof(RdpWorker).FullName!, cancellationToken).ConfigureAwait(false);
                slot = new(client);
                _slots.Add(slot);
            }
            else
            {
                slot = _slots.MinBy(static candidate => candidate.Count)!;
            }
            slot.Count++;
            return new(this, slot);
        }
        finally { _gate.Release(); }
    }

    private async ValueTask ReleaseAsync(Slot slot)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (--slot.Count == 0 && _slots.Remove(slot))
            {
                await slot.Client.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally { _gate.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) { return; }
            _disposed = true;
            Slot[] slots = [.. _slots];
            _slots.Clear();
            await Task.WhenAll(slots.Select(static async slot => await slot.Client.DisposeAsync().ConfigureAwait(false))).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    internal sealed class Slot(IPluginWorkerClient client)
    {
        internal IPluginWorkerClient Client { get; } = client;
        internal int Count { get; set; }
    }

    internal sealed class Lease(RdpWorkerPool pool, Slot slot) : IAsyncDisposable
    {
        private int _disposed;
        internal IPluginWorkerClient Client => slot.Client;
        public ValueTask DisposeAsync() => Interlocked.Exchange(ref _disposed, 1) == 0 ? pool.ReleaseAsync(slot) : ValueTask.CompletedTask;
    }
}
