using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text.Json;
using VelaShell.PluginSdk;
using VelaShell.PluginSdk.Hosting;
using VelaShell.PluginSdk.Rpc;
using VelaShell.PluginSdk.Testing;
using VelaShell.Rdp;

namespace VelaShell.Plugin.Rdp.Tests;

[TestClass]
public sealed class RdpWorkerProcessTests
{
    [TestMethod]
    public async Task ChildProcessCarriesFramesAndInputAndCanBeRecreatedAfterCrash()
    {
        var workers = new ProcessWorkers();
        using var context = new TestPluginContext();
        await using var pool = new RdpWorkerPool(workers);
        await using IRdpSession first = await RdpWorkerSession.ConnectAsync(pool, context, new() { Host = "first" }, null, null, default);
        ProcessClient child = workers.Clients.Single();
        Assert.AreNotEqual(Environment.ProcessId, child.ProcessId);
        var end = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        first.Disconnected += error => end.TrySetResult(error);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        RdpFrame? frame;
        while ((frame = first.TakeFrame()) is null) { await Task.Delay(10, timeout.Token); }
        Assert.AreEqual(2, frame.Width);
        Assert.AreSequenceEqual([.. Enumerable.Repeat((byte)255, 16)], frame.Pixels);
        await first.KeyAsync(42, true);
        JsonElement state = await child.InvokeAsync("fixture-state");
        Assert.AreEqual(1, state[0].GetProperty("Keys").GetInt32());
        child.Process.Kill();
        await child.Process.WaitForExitAsync(timeout.Token);
        Exception? failure = await end.Task.WaitAsync(timeout.Token);
        Assert.IsInstanceOfType<RdpConnectionLostException>(failure);
        await using IRdpSession next = await RdpWorkerSession.ConnectAsync(pool, context, new() { Host = "next" }, null, null, timeout.Token);
        Assert.HasCount(2, workers.Clients);
        Assert.AreNotEqual(child.ProcessId, workers.Clients[1].ProcessId);
        await first.DisposeAsync();
        await next.KeyAsync(7, false);
        Assert.IsTrue(next.IsConnected);
        await next.DisposeAsync();
        Assert.IsFalse(workers.Clients[1].IsRunning);
    }

    [TestMethod]
    public async Task CancellingConnectDoesNotTerminateSharedChildProcess()
    {
        var workers = new ProcessWorkers();
        using var context = new TestPluginContext();
        await using var pool = new RdpWorkerPool(workers);
        var sessions = new List<IRdpSession>();
        try
        {
            for (int i = 0; i < 5; i++)
            {
                IRdpSession session = await RdpWorkerSession.ConnectAsync(pool, context, new() { Host = $"session-{i}" }, null, null, default);
                sessions.Add(session);
            }
            using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
            await Assert.ThrowsAsync<OperationCanceledException>(() => RdpWorkerSession.ConnectAsync(pool, context, new() { Host = "pending" }, null, null, stop.Token));
            Assert.HasCount(4, workers.Clients);
            Assert.IsTrue(workers.Clients.All(static client => client.IsRunning));
            foreach (IRdpSession session in sessions) { await session.KeyAsync(1, true); }
        }
        finally { foreach (IRdpSession session in sessions) { await session.DisposeAsync(); } }
        Assert.IsTrue(workers.Clients.All(static client => !client.IsRunning));
    }

    [TestMethod]
    public async Task RealPluginHostLoadsWorkerAndRoutesEngineNegotiationThroughHostNetwork()
    {
        string? host = Environment.GetEnvironmentVariable("VELASHELL_RDP_PLUGIN_HOST");
        if (string.IsNullOrWhiteSpace(host)) { Assert.Inconclusive("Set VELASHELL_RDP_PLUGIN_HOST to a built PluginHost DLL to run the real host integration."); }
        await using var server = new FakeRdpServer(static connection => connection.RefuseAsync(5));
        using var tcp = new System.Net.Sockets.TcpClient();
        await tcp.ConnectAsync(System.Net.IPAddress.Loopback, server.Port);
        using var context = new TestPluginContext();
        context.FakeNetwork.Responses.Enqueue(tcp.GetStream());
        var workers = new ProcessWorkers(host);
        await using var pool = new RdpWorkerPool(workers);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        RdpConnectionException failure = await Assert.ThrowsAsync<RdpConnectionException>(() => RdpWorkerSession.ConnectAsync(pool, context,
            new() { Host = "via-host", Port = server.Port, Security = RdpSecurity.Tls }, null, null, timeout.Token));
        Assert.AreEqual(RdpNegotiationFailure.HybridRequiredByServer, failure.NegotiationFailure);
        Assert.AreEqual("via-host", context.FakeNetwork.Connected.Single().Host);
        Assert.AreNotEqual(Environment.ProcessId, workers.Clients.Single().ProcessId);
        Assert.IsFalse(workers.Clients.Single().IsRunning);
        Assert.AreEqual(0, context.FakeNetwork.ActiveConnections);
    }

    private sealed class ProcessWorkers(string? pluginHost = null) : IPluginWorkers
    {
        internal List<ProcessClient> Clients { get; } = [];
        public async Task<IPluginWorkerClient> StartAsync(string entryType, CancellationToken cancellationToken = default)
        {
            Assert.AreEqual(typeof(RdpWorker).FullName, entryType);
            ProcessClient client = pluginHost is null
                ? await ProcessClient.StartAsync(cancellationToken)
                : await ProcessClient.StartPluginHostAsync(pluginHost, cancellationToken);
            Clients.Add(client);
            return client;
        }
    }

    private sealed class ProcessClient(Process process, RpcConnection rpc, int processId, bool pluginHost = false) : IPluginWorkerClient
    {
        private int _disposed;
        internal Process Process { get; } = process;
        public int ProcessId { get; } = processId;
        public bool IsRunning => Volatile.Read(ref _disposed) == 0 && !Process.HasExited;
        public Task<JsonElement> InvokeAsync(string method, JsonElement? payload = null, CancellationToken cancellationToken = default) =>
            rpc.RequestAsync<JsonElement>(pluginHost ? PluginRpc.WorkerInvoke : method,
                pluginHost ? new PluginWorkerInvocation(method, payload) : payload, TimeSpan.FromSeconds(10), cancellationToken);

        internal static async Task<ProcessClient> StartPluginHostAsync(string host, CancellationToken cancellationToken)
        {
            string name = RdpWorkerPipes.Name(), token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            NamedPipeServerStream pipe = RdpWorkerPipes.Server(name);
            var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet") { UseShellExecute = false, CreateNoWindow = true };
            start.ArgumentList.Add(host);
            start.Environment["VELA_PLUGIN_PIPE"] = name;
            start.Environment["VELA_PLUGIN_TOKEN"] = token;
            start.Environment["VELA_PLUGIN_ID"] = "velashell.rdp";
            start.Environment["VELA_PLUGIN_VERSION"] = "test";
            start.Environment["VELA_PLUGIN_ENTRY"] = typeof(RdpWorker).Assembly.Location;
            start.Environment["VELA_PLUGIN_DATA_DIR"] = Path.GetTempPath();
            start.Environment["VELA_PLUGIN_WORKER_TYPE"] = typeof(RdpWorker).FullName;
            start.Environment["VELA_PARENT_PID"] = Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            Process? process = null;
            RpcConnection? rpc = null;
            try
            {
                process = Process.Start(start) ?? throw new IOException("Could not launch PluginHost.");
                await pipe.WaitForConnectionAsync(cancellationToken).WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
                rpc = new(pipe);
                var handshake = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                rpc.SetRequestHandler((method, payload, _) =>
                {
                    Assert.AreEqual(PluginRpc.Handshake, method);
                    HandshakeRequest request = payload!.Value.Deserialize<HandshakeRequest>()!;
                    Assert.AreEqual(token, request.Token);
                    Assert.AreEqual("velashell.rdp", request.PluginId);
                    handshake.TrySetResult();
                    return Task.FromResult<object?>(new HandshakeResponse(VelaPluginApi.Level, "test", "en", "dark"));
                });
                rpc.Start();
                await handshake.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
                await rpc.RequestAsync<JsonElement>(PluginRpc.PluginActivate, null, TimeSpan.FromSeconds(15), cancellationToken);
                return new(process, rpc, process.Id, true);
            }
            catch
            {
                if (rpc is not null) { await rpc.DisposeAsync(); } else { pipe.Dispose(); }
                if (process is not null)
                {
                    if (!process.HasExited) { process.Kill(); }
                    process.Dispose();
                }
                throw;
            }
        }

        internal static async Task<ProcessClient> StartAsync(CancellationToken cancellationToken)
        {
            string name = RdpWorkerPipes.Name();
            byte[] token = RandomNumberGenerator.GetBytes(32);
            NamedPipeServerStream pipe = RdpWorkerPipes.Server(name);
            Process? process = null;
            try
            {
                string fixture = Path.Combine(AppContext.BaseDirectory, "worker-fixture", "VelaShell.Plugin.Rdp.WorkerFixture.dll");
                var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                start.ArgumentList.Add(fixture);
                start.ArgumentList.Add(name);
                start.Environment["VELA_RDP_TEST_TOKEN"] = Convert.ToBase64String(token);
                process = Process.Start(start) ?? throw new IOException("Could not start RDP worker fixture.");
                await RdpWorkerPipes.AcceptAsync(pipe, token, cancellationToken);
                var rpc = new RpcConnection(pipe);
                rpc.Start();
                return new(process, rpc, process.Id);
            }
            catch
            {
                pipe.Dispose();
                if (process is not null)
                {
                    if (!process.HasExited) { process.Kill(); }
                    process.Dispose();
                }
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) { return; }
            if (pluginHost && !Process.HasExited)
            {
                try { await rpc.RequestAsync<JsonElement>(PluginRpc.PluginDeactivate, null, TimeSpan.FromSeconds(3)); }
                catch (Exception error) when (error is IOException or TimeoutException) { }
            }
            await rpc.DisposeAsync();
            try { await Process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (TimeoutException) { Process.Kill(); await Process.WaitForExitAsync(); }
            Process.Dispose();
        }
    }
}
