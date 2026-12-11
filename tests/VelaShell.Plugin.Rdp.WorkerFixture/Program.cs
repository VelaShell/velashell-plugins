using System.Collections.Concurrent;
using System.IO.Pipes;
using VelaShell.Plugin.Rdp;
using VelaShell.Plugin.Rdp.Tests;
using VelaShell.PluginSdk.Rpc;
using VelaShell.PluginSdk.Testing;
using VelaShell.Rdp;

var engines = new ConcurrentDictionary<string, FakeRdpSession>();
using var context = new TestPluginContext();
var worker = new RdpWorker
{
    Connect = async (options, _, _, ct) =>
    {
        if (options.Host == "pending") { await Task.Delay(Timeout.Infinite, ct); }
        var engine = new FakeRdpSession { IsRemoteApp = options.RemoteApp is not null };
        engine.Emit(new(2, 2, [.. Enumerable.Repeat((byte)255, 16)]));
        engines[options.Host] = engine;
        return engine;
    }
};
await worker.ActivateAsync(context, default);
await using NamedPipeClientStream pipe = await RdpWorkerPipes.ConnectAsync(args[0], Convert.FromBase64String(Environment.GetEnvironmentVariable("VELA_RDP_TEST_TOKEN")!), default);
await using var rpc = new RpcConnection(pipe);
var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
rpc.Disconnected += () => stopped.TrySetResult();
rpc.SetRequestHandler(async (method, payload, ct) =>
{
    if (method == "fixture-state")
    {
        return engines.Select(static pair => new { Host = pair.Key, Keys = pair.Value._keys.Count, Disposed = pair.Value._disposeCount }).ToArray();
    }
    if (method == "fixture-disconnect")
    {
        string host = payload!.Value.GetString()!;
        engines[host].Disconnect(new RdpDisconnectException(0x0C));
        return null;
    }
    return await worker.InvokeAsync(method, payload, ct);
});
rpc.Start();
await stopped.Task;
await worker.DeactivateAsync(default);
