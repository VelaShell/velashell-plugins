using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless;
using VelaShell.PluginSdk.Hosting;
using VelaShell.PluginSdk.Packaging;
using VelaShell.PluginSdk.Testing;
using VelaShell.Rdp;
using VelaShell.Rdp.Pdu;
using VelaShell.Rdp.Wire;

namespace VelaShell.Plugin.Rdp.Tests;

[TestClass]
public sealed class RdpWorkerTests
{
    [TestMethod]
    public async Task PoolBalancesBeyondFourConnectionsAndReleasesOnlyIdleWorkers()
    {
        var workers = new Workers();
        await using var pool = new RdpWorkerPool(workers);
        var leases = new List<RdpWorkerPool.Lease>();
        for (int i = 0; i < 9; i++)
        {
            RdpWorkerPool.Lease lease = await pool.RentAsync(default);
            leases.Add(lease);
        }
        Assert.HasCount(4, workers.Clients);
        int[] counts = [.. leases.GroupBy(static lease => lease.Client).Select(static group => group.Count()).Order()];
        Assert.AreSequenceEqual([2, 2, 2, 3], counts);
        await leases[0].DisposeAsync();
        Assert.IsTrue(workers.Clients[0].IsRunning);
        foreach (RdpWorkerPool.Lease lease in leases) { await lease.DisposeAsync(); }
        Assert.IsTrue(workers.Clients.All(static client => !client.IsRunning));
        Assert.IsTrue(workers.Clients.All(static client => client._disposeCount == 1));
    }

    [TestMethod]
    public async Task DeadWorkerIsReplacedWithoutReusingItsLeases()
    {
        var workers = new Workers();
        await using var pool = new RdpWorkerPool(workers);
        await using RdpWorkerPool.Lease first = await pool.RentAsync(default);
        workers.Clients[0]._running = false;
        await using RdpWorkerPool.Lease next = await pool.RentAsync(default);
        Assert.AreNotSame(first.Client, next.Client);
        Assert.HasCount(2, workers.Clients);
        Assert.IsTrue(next.Client.IsRunning);
    }

    [TestMethod]
    public async Task BinaryFramesTransferOnlyTheDirtyRectangleAndValidateBounds()
    {
        byte[] surface = [.. Enumerable.Range(0, 64).Select(static i => (byte)i)];
        using var stream = new MemoryStream();
        await RdpWorkerPipes.WriteFrameAsync(stream, 4, 4, new(1, 2, 2, 1), surface, default);
        Assert.AreEqual(28 + 8, stream.Length);
        stream.Position = 0;
        (int width, int height, RdpFrameRegion region, byte[]? pixels) = await RdpWorkerPipes.ReadFrameAsync(stream, default);
        Assert.AreEqual(new RdpFrameRegion(1, 2, 2, 1), region);
        byte[] expected = surface[36..44];
        Assert.AreSequenceEqual(expected, pixels);
        Assert.Throws<InvalidDataException>(() => RdpWorkerPipes.Validate(8193, 1, new(0, 0, 1, 1)));
        Assert.Throws<InvalidDataException>(() => RdpWorkerPipes.Validate(10, 10, new(int.MaxValue, 0, 1, 1)));
    }

    [TestMethod]
    public void ErrorRoundTripPreservesCertificateAuthenticationDowngradeAndRedirectionTypes()
    {
        var errors = new Exception[]
        {
            new RdpAuthenticationException("Rejected", 0xC000006D),
            new RdpNlaUnavailableException(), new RdpNlaRefusedException(0x80090302, null),
            new RdpDisconnectException(0x112F), new RdpConnectionLostException("Lost"),
            new RdpCertificateRejectedException([1, 2, 3], new IOException("TLS"), true) { RevocationUnknown = true },
            new RdpServerRedirectionException(new(7, 0, "target", null, null, [], 3, 0, 0, false, false, [3, 2, 1]))
        };
        foreach (Exception error in errors)
        {
            JsonElement encoded = RdpWorkerJson.Encode(RdpWorkerFailure.From(error));
            Exception restored = RdpWorkerJson.Decode<RdpWorkerFailure>(encoded).Restore();
            Assert.AreEqual(error.GetType(), restored.GetType());
        }
        var certificate = (RdpCertificateRejectedException)RdpWorkerFailure.From(errors[5])!.Restore();
        Assert.IsTrue(certificate.PinMismatch);
        Assert.IsTrue(certificate.RevocationUnknown);
        Assert.AreSequenceEqual(new byte[] { 1, 2, 3 }, certificate.Pem);
        var redirected = (RdpServerRedirectionException)RdpWorkerFailure.From(errors[6])!.Restore();
        Assert.AreSequenceEqual(new byte[] { 3, 2, 1 }, redirected.Redirection.LoadBalanceInfo!);
    }

    [TestMethod]
    public void OptionsAndReconnectCookieRoundTripWithoutDelegates()
    {
        var options = new RdpClientOptions
        {
            Host = "host",
            Password = "test-password",
            GraphicsLog = static _ => { },
            Dialer = static (_, _, _) => throw new NotSupportedException(),
            RemoteApp = new() { Program = "||notepad" },
            MonitorLayout = RdpMonitorLayout.Single(1920, 1080),
            Drives = [new("test", Path.GetTempPath())],
            Ports = [new("COM3")],
            Printers = [new("Printer", "Driver", true)],
            Camera = new("camera-id", "Camera"),
            WpdDevices = ["device-id"],
            Gateway = new() { Host = "gateway", Password = "gateway-test-password" }
        };
        JsonElement json = RdpWorkerJson.Encode(options);
        Assert.IsFalse(json.TryGetProperty("Dialer", out _));
        Assert.IsFalse(json.TryGetProperty("GraphicsLog", out _));
        RdpClientOptions restored = RdpWorkerJson.Decode<RdpClientOptions>(json);
        Assert.AreEqual(options.Password, restored.Password);
        Assert.AreEqual(options.RemoteApp, restored.RemoteApp);
        Assert.AreEqual(1920, restored.MonitorLayout!.DesktopWidth);
        Assert.AreSequenceEqual([.. options.MonitorLayout!.Monitors], [.. restored.MonitorLayout.Monitors]);
        Assert.AreEqual(options.Printers.Single(), restored.Printers.Single());
        Assert.AreEqual(options.Ports.Single(), restored.Ports.Single());
        Assert.AreEqual(options.Drives.Single(), restored.Drives.Single());
        Assert.AreEqual(options.Camera, restored.Camera);
        Assert.AreEqual(options.Gateway, restored.Gateway);
        Assert.AreSequenceEqual([.. options.WpdDevices], [.. restored.WpdDevices]);
        byte[] packet = new byte[28];
        packet[0] = 28; packet[4] = 1; packet[8] = 42;
        var reader = new ByteReader(packet);
        var cookie = AutoReconnectCookie.Parse(ref reader);
        AutoReconnectCookie roundTrip = RdpWorkerJson.Cookie(cookie.Export())!;
        Assert.AreSequenceEqual(cookie.BuildClientPacket(), roundTrip.BuildClientPacket());
    }

    [TestMethod]
    public async Task SessionPipesForwardFramesInputClipboardRemoteAppAndDisconnect()
    {
        var engine = new FakeRdpSession { IsRemoteApp = true, SupportsClipboardLock = true };
        engine.Emit(new(2, 2, [.. Enumerable.Repeat((byte)255, 16)]));
        var workers = new Workers((_, _, _, _) => Task.FromResult<IRdpSession>(engine));
        using var context = new TestPluginContext();
        await using var pool = new RdpWorkerPool(workers);
        await using IRdpSession proxy = await RdpWorkerSession.ConnectAsync(pool, context,
            new() { Host = "test", RemoteApp = new() { Program = "||test" } }, null, null, default);
        await UntilAsync(() => proxy.TakeFrame() is { Width: 2, Height: 2 });
        await proxy.KeyAsync(0x1d, true);
        await proxy.UnicodeAsync("test");
        await proxy.KeyAsync(0x1d, false);
        Assert.AreSequenceEqual(["1d+", "'test'", "1d-"], engine._input);
        await proxy.RequestResizeAsync(1280, 720, 150);
        Assert.AreEqual((1280, 720), engine._resizes.Single());
        Assert.AreEqual(150, engine._resizeScales.Single());
        var clipboard = new TaskCompletionSource<RdpClipboardEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        proxy.ClipboardEvent += value => clipboard.TrySetResult(value);
        engine.EmitClipboard(new(7, 8, 9, [1, 2, 3]) { ResponseFlags = 1 });
        await UntilAsync(() => proxy.SupportsClipboardLock);
        RdpClipboardEvent received = await clipboard.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreSequenceEqual(new byte[] { 1, 2, 3 }, received.Data);
        Assert.AreEqual((ushort)1, received.ResponseFlags);
        var apps = (IRdpRemoteAppSource)proxy;
        engine.EmitWindows(new RemoteAppWindow(42) { Title = "Window", Width = 100, Height = 100 });
        await UntilAsync(() => apps.RemoteWindows.Count == 1);
        await apps.CloseWindowAsync(42);
        Assert.AreEqual("close:42", engine._remoteCommands.Single());
        var pointerChanged = new TaskCompletionSource<RdpPointer>(TaskCreationOptions.RunContinuationsAsynchronously);
        ((IRdpPointerSource)proxy).PointerChanged += pointer => pointerChanged.TrySetResult(pointer);
        engine.EmitPointer(new(RdpPointerKind.Image, 1, 1, bgra: [10, 20, 30, 255]));
        RdpPointer pointer = await pointerChanged.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreSequenceEqual(new byte[] { 10, 20, 30, 255 }, pointer.Bgra);
        engine.SetNetwork(new(RoundTripMilliseconds: 71));
        await UntilAsync(() => ((IRdpNetworkSource)proxy).NetworkStatus.RoundTripMilliseconds == 71);
        var audioFailed = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        ((IRdpAudioSource)proxy).AudioPlaybackFailed += failure => audioFailed.TrySetResult(failure);
        engine.FailAudio(new IOException("audio failed"));
        Exception audioFailure = await audioFailed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual("audio failed", audioFailure.Message);
        Exception? replayed = null;
        ((IRdpAudioSource)proxy).AudioPlaybackFailed += failure => replayed = failure;
        Assert.AreSame(audioFailure, replayed);
        var ended = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        proxy.Disconnected += error => ended.TrySetResult(error);
        engine.Disconnect(new RdpDisconnectException(0x0C));
        Exception? reason = await ended.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsInstanceOfType<RdpDisconnectException>(reason);
        Assert.IsFalse(proxy.IsConnected);
        await proxy.DisposeAsync();
        Assert.AreEqual(1, engine._disposeCount);
        Assert.IsFalse(workers.Clients.Single().IsRunning);
    }

    [TestMethod]
    public async Task CancellingOneSharedSessionDoesNotKillItsNeighbours()
    {
        var engines = new ConcurrentDictionary<string, FakeRdpSession>();
        var workers = new Workers(async (options, _, _, ct) =>
        {
            if (options.Host == "cancel") { await Task.Delay(Timeout.Infinite, ct); }
            return engines.GetOrAdd(options.Host, static _ => new());
        });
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
            using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
            await Assert.ThrowsAsync<OperationCanceledException>(() => RdpWorkerSession.ConnectAsync(pool, context, new() { Host = "cancel" }, null, null, stop.Token));
            Assert.HasCount(4, workers.Clients);
            Assert.IsTrue(workers.Clients.All(static client => client.IsRunning));
            foreach (IRdpSession session in sessions) { await session.KeyAsync(1, true); Assert.IsTrue(session.IsConnected); }
        }
        finally { foreach (IRdpSession session in sessions) { await session.DisposeAsync(); } }
        Assert.IsTrue(engines.Values.All(static engine => engine._disposeCount == 1));
    }

    [TestMethod]
    public async Task CancellingInFlightSessionOperationDoesNotDisconnectSession()
    {
        var lockEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var offerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseOffer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var engine = new FakeRdpSession
        {
            SupportsClipboardLock = true,
            LockClipboardHook = async (_, _, _) =>
            {
                lockEntered.TrySetResult();
                await releaseLock.Task;
            },
            OfferFormatsHook = async (_, _) =>
            {
                offerEntered.TrySetResult();
                await releaseOffer.Task;
            }
        };
        var workers = new Workers((_, _, _, _) => Task.FromResult<IRdpSession>(engine));
        using var context = new TestPluginContext();
        await using var pool = new RdpWorkerPool(workers);
        await using IRdpSession proxy = await RdpWorkerSession.ConnectAsync(pool, context, new() { Host = "host" }, null, null, default);
        bool disconnected = false;
        proxy.Disconnected += _ => disconnected = true;

        using var cancelLock = new CancellationTokenSource();
        Task lockTask = proxy.LockClipboardAsync(1, true, cancelLock.Token);
        await lockEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancelLock.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => lockTask);
        releaseLock.SetResult();

        Assert.IsFalse(disconnected);
        Assert.IsTrue(proxy.IsConnected);
        await proxy.KeyAsync(0x1d, true);

        using var cancelOffer = new CancellationTokenSource();
        Task offerTask = proxy.OfferFormatsAsync("13\t\n", cancelOffer.Token);
        await offerEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancelOffer.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => offerTask);
        releaseOffer.SetResult();

        Assert.IsFalse(disconnected);
        Assert.IsTrue(proxy.IsConnected);
        await proxy.KeyAsync(0x1d, false);
        Assert.AreSequenceEqual(["1d+", "1d-"], engine._input);
    }

    [TestMethod]
    public void SupersededRemoteFileClipboardOverWorkerSessionDoesNotDisconnectOrInvertUnlock()
    {
        var headless = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RdpHeadlessApp).Assembly);
        _ = headless.Dispatch(async () =>
        {
            var lock1Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var allowLock1Finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var engine = new FakeRdpSession { SupportsClipboardLock = true };
            engine.LockClipboardHook = async (id, locked, _) =>
            {
                if (id == 1 && locked)
                {
                    lock1Entered.TrySetResult();
                    await allowLock1Finish.Task;
                }
            };
            engine.RequestFormatHook = (format, _) =>
            {
                if (format == 49160)
                {
                    engine.EmitClipboard(new(5, 1, 49160, RdpClipboardCodec.EncodeFiles([new("latest.bin", false, 4)])));
                }
                return Task.CompletedTask;
            };
            var workers = new Workers((_, _, _, _) => Task.FromResult<IRdpSession>(engine));
            using var context = new TestPluginContext();
            await using var pool = new RdpWorkerPool(workers);
            await using IRdpSession proxy = await RdpWorkerSession.ConnectAsync(pool, context, new() { Host = "host" }, null, null, default);
            bool disconnected = false;
            proxy.Disconnected += _ => disconnected = true;

            var window = new Window { Content = new Border() };
            window.Show();
            await window.Clipboard!.ClearAsync();
            var virtualClipboard = new TestVirtualClipboard();
            await using var bridge = new RdpClipboardBridge(proxy, context, (Control)window.Content, true, () => virtualClipboard);

            engine.EmitClipboard(new(2, 0, 0, []));
            await UntilAsync(() => { lock (engine._formatOffers) { return engine._formatOffers.Count > 0; } });

            byte[] fileFormatList = Encoding.UTF8.GetBytes("49160\tFileGroupDescriptorW\n");
            engine.EmitClipboard(new(3, 0, 0, fileFormatList));
            await lock1Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Second FormatList arrives while operation=1's LOCK RPC is in flight in the worker.
            engine.EmitClipboard(new(3, 0, 0, fileFormatList));
            await Task.Delay(50);
            Assert.IsFalse(disconnected);
            Assert.IsTrue(proxy.IsConnected);
            lock (engine._clipboardLocks)
            {
                Assert.DoesNotContain((1u, false), engine._clipboardLocks);
            }

            allowLock1Finish.SetResult();
            await UntilAsync(() => virtualClipboard.Source is not null);
            await UntilAsync(() =>
            {
                lock (engine._clipboardLocks)
                {
                    return engine._clipboardLocks.Contains((1u, false)) && engine._clipboardLocks.Contains((2u, true));
                }
            });

            Assert.IsFalse(disconnected);
            Assert.IsTrue(proxy.IsConnected);
            lock (engine._clipboardLocks)
            {
                int lock1Index = engine._clipboardLocks.IndexOf((1u, true));
                int unlock1Index = engine._clipboardLocks.IndexOf((1u, false));
                Assert.IsGreaterThanOrEqualTo(0, lock1Index);
                Assert.IsGreaterThan(lock1Index, unlock1Index);
            }
            Assert.AreEqual("latest.bin", virtualClipboard.Source!.Files.Single().Name);
            await bridge.DisposeAsync();
            Assert.DoesNotContain(e => e.Exception is not null, ((CollectingLogger)context.Log).Entries);
            window.Close();
            return true;
        }, default).GetAwaiter().GetResult();
    }

    [TestMethod]
    public void SessionDisconnectStopsClipboardBridgeSynchronouslyWithoutRpcWarnings()
    {
        var headless = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RdpHeadlessApp).Assembly);
        _ = headless.Dispatch(async () =>
        {
            var engine = new FakeRdpSession { SupportsClipboardLock = true };
            engine.RequestFormatHook = (format, _) =>
            {
                if (format == 49160)
                {
                    engine.EmitClipboard(new(5, 1, 49160, RdpClipboardCodec.EncodeFiles([new("remote.bin", false, 4)])));
                }
                return Task.CompletedTask;
            };
            var workers = new Workers((_, _, _, _) => Task.FromResult<IRdpSession>(engine));
            using var context = new TestPluginContext();
            await using var pool = new RdpWorkerPool(workers);
            await using IRdpSession proxy = await RdpWorkerSession.ConnectAsync(pool, context, new() { Host = "host" }, null, null, default);
            var ended = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
            proxy.Disconnected += error => ended.TrySetResult(error);

            var window = new Window { Content = new Border() };
            window.Show();
            await window.Clipboard!.ClearAsync();
            var virtualClipboard = new TestVirtualClipboard();
            await using var bridge = new RdpClipboardBridge(proxy, context, (Control)window.Content, true, () => virtualClipboard);

            engine.EmitClipboard(new(2, 0, 0, []));
            await UntilAsync(() => { lock (engine._formatOffers) { return engine._formatOffers.Count > 0; } });
            engine.EmitClipboard(new(3, 0, 0, Encoding.UTF8.GetBytes("49160\tFileGroupDescriptorW\n")));
            await UntilAsync(() => virtualClipboard.Source is not null);

            engine.Disconnect(new RdpConnectionLostException("drop"));
            Exception? failure = await ended.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsInstanceOfType<RdpConnectionLostException>(failure);
            await Assert.ThrowsAsync<RdpConnectionLostException>(() => proxy.KeyAsync(0x1d, true));

            await bridge.DisposeAsync();
            Assert.DoesNotContain(e => e.Exception is not null, ((CollectingLogger)context.Log).Entries);
            window.Close();
            return true;
        }, default).GetAwaiter().GetResult();
    }

    [TestMethod]
    public async Task WorkerNetworkUsesTheHostProxyAndReleasesTheBridgedStream()
    {
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        using var client = new System.Net.Sockets.TcpClient();
        Task connect = client.ConnectAsync((System.Net.IPEndPoint)listener.LocalEndpoint);
        using System.Net.Sockets.TcpClient server = await listener.AcceptTcpClientAsync();
        await connect;
        using var context = new TestPluginContext();
        context.FakeNetwork.ViaProxy = true;
        context.FakeNetwork.Responses.Enqueue(client.GetStream());
        var echo = Task.Run(async () =>
        {
            byte[] bytes = new byte[4];
            await server.GetStream().ReadExactlyAsync(bytes);
            await server.GetStream().WriteAsync(bytes);
        });
        var workers = new Workers(async (options, _, _, ct) =>
        {
            RdpDialedConnection dialed = await options.Dialer!("through-host", 3389, ct);
            Assert.IsTrue(dialed.Tunneled);
            await using (dialed.Stream)
            {
                await dialed.Stream.WriteAsync(new byte[] { 4, 3, 2, 1 }, ct);
                byte[] bytes = new byte[4];
                await dialed.Stream.ReadExactlyAsync(bytes, ct);
                Assert.AreSequenceEqual(new byte[] { 4, 3, 2, 1 }, bytes);
            }
            return new FakeRdpSession();
        });
        await using var pool = new RdpWorkerPool(workers);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using IRdpSession session = await RdpWorkerSession.ConnectAsync(pool, context, new() { Host = "host" }, null, null, timeout.Token);
        await echo.WaitAsync(timeout.Token);
        Assert.AreEqual("through-host", context.FakeNetwork.Connected.Single().Host);
        await session.DisposeAsync();
        Assert.AreEqual(0, context.FakeNetwork.ActiveConnections);
    }

    [TestMethod]
    public void PackedWorkerIncludesTheEngineButNotSharedSdkOrUiAssemblies()
    {
        string? package = Environment.GetEnvironmentVariable("VELASHELL_RDP_VPX");
        if (string.IsNullOrWhiteSpace(package)) { Assert.Inconclusive("Set VELASHELL_RDP_VPX to a built RDP package to inspect its payload."); }
        using Stream payload = VpxContainer.OpenPayload(package);
        using var archive = new ZipArchive(payload);
        string[] names = [.. archive.Entries.Select(static entry => Path.GetFileName(entry.FullName))];
        foreach (string required in new[] { "VelaShell.Plugin.Rdp.dll", "VelaShell.Rdp.dll", "ManagedCodecs.H264.dll", "ManagedCodecs.Core.dll", "BouncyCastle.Cryptography.dll", "VelaShell.Rdp.THIRD-PARTY-NOTICES.txt" })
        {
            Assert.Contains(required, names);
        }
        Assert.DoesNotContain(static name => name.StartsWith("Avalonia", StringComparison.OrdinalIgnoreCase) ||
            name is "VelaShell.PluginSdk.dll" or "MicroCom.Runtime.dll", names);
        Assert.DoesNotContain(static name => name.Contains("WorkerFixture", StringComparison.Ordinal), names);
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition()) { await Task.Delay(10, timeout.Token); }
    }

    private sealed class TestVirtualClipboard : IRdpVirtualFileClipboard
    {
        internal RdpVirtualFiles? Source { get; private set; }
        public bool IsCurrent { get => field && Source is { Cancelled: false }; private set; }
        public Task PublishAsync(RdpVirtualFiles source, uint? expectedSequence, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Source?.Retire();
            Source = source;
            IsCurrent = true;
            return Task.CompletedTask;
        }
        public ValueTask DisposeAsync() { Source?.Dispose(); return ValueTask.CompletedTask; }
    }

    private sealed class Workers(RdpConnectOperation? connect = null) : IPluginWorkers
    {
        internal List<Client> Clients { get; } = [];
        public Task<IPluginWorkerClient> StartAsync(string entryType, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.AreEqual(typeof(RdpWorker).FullName, entryType);
            var client = new Client(new() { Connect = connect });
            Clients.Add(client);
            return Task.FromResult<IPluginWorkerClient>(client);
        }
    }
    private sealed class Client(RdpWorker worker) : IPluginWorkerClient
    {
        internal bool _running = true;
        internal int _disposeCount;
        public int ProcessId => Environment.ProcessId;
        public bool IsRunning => _running;
        public Task<JsonElement> InvokeAsync(string method, JsonElement? payload = null, CancellationToken cancellationToken = default) => worker.InvokeAsync(method, payload, cancellationToken);
        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposeCount, 1) != 0) { return; }
            _running = false;
            await worker.DeactivateAsync(default);
        }
    }
}
