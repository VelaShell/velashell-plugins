using System.Collections.Concurrent;
using System.Text.Json;
using VelaShell.PluginSdk;
using VelaShell.PluginSdk.Hosting;

namespace VelaShell.Plugin.Rdp;

/// <summary>Hosts RDP engines without creating workspace controls or an Avalonia dispatcher.</summary>
public sealed class RdpWorker : IPluginWorker
{
    private readonly ConcurrentDictionary<string, Task> _sessions = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _gate = new();
    private bool _stopping;

    internal RdpConnectOperation? Connect { get; init; }

    /// <inheritdoc />
    public Task ActivateAsync(IPluginContext context, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows()) { AppContext.SetSwitch("System.Net.Security.UseManagedNtlm", true); }
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<JsonElement> InvokeAsync(string method, JsonElement? payload, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_stopping, this);
            if (method == "status") { return Task.FromResult(RdpWorkerJson.Encode(new { Environment.ProcessId, Sessions = _sessions.Count })); }
            if (method != "open") { throw new ArgumentException("Unknown RDP worker operation.", nameof(method)); }
            RdpWorkerOpen open = RdpWorkerJson.Decode<RdpWorkerOpen>(payload);
            if (_sessions.ContainsKey(open.Id)) { throw new InvalidOperationException("Duplicate RDP worker session."); }
            Task task = new RdpWorkerHostSession(open, Connect).RunAsync(_stop.Token);
            _sessions[open.Id] = task;
            _ = ObserveAsync(open.Id, task);
            return Task.FromResult(RdpWorkerJson.Encode(new { Environment.ProcessId }));
        }
    }

    private async Task ObserveAsync(string id, Task task)
    {
        try { await task.ConfigureAwait(false); }
        catch (Exception) { }
        finally { _sessions.TryRemove(id, out _); }
    }

    /// <inheritdoc />
    public async Task DeactivateAsync(CancellationToken cancellationToken)
    {
        Task[] tasks;
        lock (_gate)
        {
            if (_stopping) { return; }
            _stopping = true;
            _stop.Cancel();
            tasks = [.. _sessions.Values];
        }
        try { await Task.WhenAll(tasks).ConfigureAwait(false); }
        catch (Exception) when (_stop.IsCancellationRequested) { }
        _stop.Dispose();
    }
}
