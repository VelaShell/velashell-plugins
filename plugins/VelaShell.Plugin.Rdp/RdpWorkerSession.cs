using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using VelaShell.PluginSdk;
using VelaShell.PluginSdk.Network;
using VelaShell.PluginSdk.Rpc;
using VelaShell.Rdp;
using VelaShell.Rdp.Graphics;
using VelaShell.Rdp.Pdu;

namespace VelaShell.Plugin.Rdp;

internal sealed class RdpWorkerSession : IRdpSession, IRdpPointerSource, IRdpNetworkSource, IRdpRemoteAppSource, IRdpAudioSource
{
    private readonly RdpWorkerPool.Lease _lease;
    private readonly IPluginContext _context;
    private readonly NamedPipeServerStream _control;
    private readonly NamedPipeServerStream _frames;
    private readonly RpcConnection _rpc;
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentDictionary<Task, byte> _relays = new();
    private readonly Lock _frameGate = new();
    private readonly Lock _disposeGate = new();
    private Framebuffer? _surface;
    private bool _dirty;
    private Task? _framesTask;
    private Task? _disposeTask;
    private int _connected;
    private int _ended;
    private Exception? _audioFailure;
    private Action<Exception>? _audioHandlers;
    private readonly Lock _audioGate = new();

    private RdpWorkerSession(RdpWorkerPool.Lease lease, IPluginContext context, string control, string frames)
    {
        _lease = lease; _context = context;
        _control = RdpWorkerPipes.Server(control);
        _frames = RdpWorkerPipes.Server(frames);
        _rpc = new(_control);
        _rpc.SetRequestHandler(DialAsync);
        _rpc.SetOrderedNotificationHandler("event", payload =>
        {
            try { OnEvent(payload); }
            catch (Exception error) when (error is JsonException or InvalidDataException or ArgumentException)
            {
                End(new RdpProtocolException("Invalid RDP worker event."));
            }
        });
        _rpc.Disconnected += () => End(new RdpConnectionLostException(new IOException("RDP worker connection closed.")));
    }

    internal RdpWorkerState State { get; private set; } = new();
    internal int ProcessId => _lease.Client.ProcessId;
    public bool IsConnected => Volatile.Read(ref _connected) != 0;
    public bool SupportsClipboardLock => State.SupportsClipboardLock;
    public RdpNetworkStatus NetworkStatus { get; private set; } = new();
    public bool IsRemoteApp { get; private set; }
    public uint ActiveRemoteWindow { get; private set; }
    public IReadOnlyList<RemoteAppWindow> RemoteWindows { get; private set; } = [];
    public event Action? FrameAvailable;
    public event Action<Exception?>? Disconnected;
    public event Action<RdpClipboardEvent>? ClipboardEvent;
    public event Action<RdpPointer>? PointerChanged;
    public event Action<RdpNetworkStatus>? NetworkChanged;
    public event Action? RemoteWindowsChanged;
    public event Action<Exception>? AudioPlaybackFailed
    {
        add { Exception? failure; lock (_audioGate) { _audioHandlers += value; failure = _audioFailure; } if (failure is not null) { value?.Invoke(failure); } }
        remove { lock (_audioGate) { _audioHandlers -= value; } }
    }

    internal static async Task<IRdpSession> ConnectAsync(RdpWorkerPool pool, IPluginContext context, RdpClientOptions options,
        AutoReconnectCookie? cookie, RdpServerRedirectionException? redirection, CancellationToken cancellationToken)
    {
        RdpWorkerPool.Lease lease = await pool.RentAsync(cancellationToken).ConfigureAwait(false);
        RdpWorkerSession? session = null;
        try
        {
            var open = new RdpWorkerOpen(Guid.NewGuid().ToString("N"), RdpWorkerPipes.Name(), RdpWorkerPipes.Name(), RandomNumberGenerator.GetBytes(32));
            session = new(lease, context, open.ControlPipe, open.FramePipe);
            Task control = RdpWorkerPipes.AcceptAsync(session._control, open.Token, cancellationToken);
            Task frames = RdpWorkerPipes.AcceptAsync(session._frames, open.Token, cancellationToken);
            try
            {
                await lease.Client.InvokeAsync("open", RdpWorkerJson.Encode(open), cancellationToken).ConfigureAwait(false);
                await Task.WhenAll(control, frames).ConfigureAwait(false);
            }
            catch
            {
                session._control.Dispose(); session._frames.Dispose();
                try { await Task.WhenAll(control, frames).ConfigureAwait(false); } catch (Exception) { }
                throw;
            }
            session._rpc.Start();
            var request = new RdpWorkerConnect(RdpWorkerJson.Encode(options), cookie?.Export(), redirection?.Redirection);
            JsonElement? state = await session.CallAsync("connect", request, cancellationToken).ConfigureAwait(false);
            session.State = RdpWorkerJson.Decode<RdpWorkerState>(state);
            session.IsRemoteApp = options.RemoteApp is not null;
            Volatile.Write(ref session._connected, 1);
            session._framesTask = session.ReadFramesAsync();
            await session.CallAsync("start", new { }, cancellationToken).ConfigureAwait(false);
            if (Volatile.Read(ref session._ended) != 0) { throw new RdpConnectionLostException(new IOException("RDP worker stopped during connection.")); }
            return session;
        }
        catch
        {
            if (session is not null) { await session.DisposeAsync().ConfigureAwait(false); }
            else { await lease.DisposeAsync().ConfigureAwait(false); }
            throw;
        }
    }

    private async Task<JsonElement?> CallAsync(string method, object payload, CancellationToken cancellationToken)
    {
        try
        {
            RdpWorkerReply response = await _rpc.RequestAsync<RdpWorkerReply>(method, RdpWorkerJson.Encode(payload),
                Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false) ?? throw new IOException("Missing RDP worker reply.");
            if (response.Failure is { } failure) { throw failure.Restore(); }
            return response.Value;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            End(new RdpConnectionLostException(new IOException("RDP session operation was cancelled.")));
            throw;
        }
    }

    private void OnEvent(JsonElement? payload)
    {
        RdpWorkerEvent item = RdpWorkerJson.Decode<RdpWorkerEvent>(payload);
        switch (item.Kind)
        {
            case "disconnected":
                RdpWorkerEnd end = RdpWorkerJson.Decode<RdpWorkerEnd>(item.Value);
                State = end.State;
                End(end.Failure?.Restore());
                break;
            case "state": State = RdpWorkerJson.Decode<RdpWorkerState>(item.Value); break;
            case "log": _context.Log.Info(RdpWorkerJson.Decode<string>(item.Value)); break;
            case "clipboard": ClipboardEvent?.Invoke(RdpWorkerJson.Decode<RdpClipboardEvent>(item.Value)); break;
            case "pointer":
                RdpWorkerPointer pointer = RdpWorkerJson.Decode<RdpWorkerPointer>(item.Value);
                if (!Enum.IsDefined(pointer.Kind) || pointer.Kind == RdpPointerKind.Image &&
                    (pointer.Width is < 1 or > 96 || pointer.Height is < 1 or > 96 ||
                    pointer.HotspotX < 0 || pointer.HotspotX >= pointer.Width || pointer.HotspotY < 0 || pointer.HotspotY >= pointer.Height ||
                    pointer.Bgra.Length != pointer.Width * pointer.Height * 4))
                {
                    throw new InvalidDataException("Invalid RDP worker pointer.");
                }
                PointerChanged?.Invoke(new(pointer.Kind, pointer.Width, pointer.Height, pointer.HotspotX, pointer.HotspotY, pointer.Bgra));
                break;
            case "network":
                NetworkStatus = RdpWorkerJson.Decode<RdpNetworkStatus>(item.Value);
                NetworkChanged?.Invoke(NetworkStatus);
                break;
            case "windows":
                RdpWorkerWindows windows = RdpWorkerJson.Decode<RdpWorkerWindows>(item.Value);
                IsRemoteApp = windows.IsRemoteApp; ActiveRemoteWindow = windows.Active; RemoteWindows = windows.Windows;
                RemoteWindowsChanged?.Invoke();
                break;
            case "audio":
                Exception failure = RdpWorkerJson.Decode<RdpWorkerFailure>(item.Value).Restore();
                Action<Exception>? handlers;
                lock (_audioGate) { _audioFailure = failure; handlers = _audioHandlers; }
                handlers?.Invoke(failure);
                break;
        }
    }

    private void End(Exception? failure)
    {
        if (Interlocked.Exchange(ref _ended, 1) != 0) { return; }
        Volatile.Write(ref _connected, 0);
        _stop.Cancel();
        _frames.Dispose();
        _ = _rpc.DisposeAsync().AsTask();
        Disconnected?.Invoke(failure);
    }

    private async Task ReadFramesAsync()
    {
        byte[]? buffer = null;
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                (int width, int height, RdpFrameRegion region, byte[] pixels) = await RdpWorkerPipes.ReadFrameAsync(_frames, buffer, _stop.Token).ConfigureAwait(false);
                buffer = pixels;
                lock (_frameGate)
                {
                    if (_surface is null || _surface.Width != width || _surface.Height != height)
                    {
                        if (region != new RdpFrameRegion(0, 0, width, height)) { throw new InvalidDataException("A new RDP worker surface requires a full frame."); }
                        _surface = new(width, height);
                    }
                    _surface.Blit(region.X, region.Y, region.Width, region.Height, pixels);
                    _dirty = true;
                }
                FrameAvailable?.Invoke();
            }
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException)
        {
            if (!_stop.IsCancellationRequested)
            {
                End(error is InvalidDataException ? new RdpProtocolException(error.Message) : new RdpConnectionLostException(error));
            }
        }
    }

    public RdpFrame? TakeFrame()
    {
        lock (_frameGate)
        {
            if (!_dirty || _surface is null) { return null; }
            _dirty = false;
            return new(_surface.Width, _surface.Height, _surface.Snapshot());
        }
    }
    public RdpFrameCopy CopyFrame(Span<byte> destination, int stride, int width, int height, bool full = false)
    {
        lock (_frameGate)
        {
            if (_surface is not { } surface) { return new(width, height, default, false); }
            if (surface.Width != width || surface.Height != height) { return new(surface.Width, surface.Height, default, true); }
            _dirty = false;
            return new(width, height, surface.CopyTo(destination, stride, full), false);
        }
    }

    public Task KeyAsync(uint code, bool down, CancellationToken ct = default) => CallAsync("key", new { code, down }, ct);
    public Task UnicodeAsync(string text, CancellationToken ct = default) => CallAsync("unicode", new { text }, ct);
    public Task MouseAsync(uint flags, uint x, uint y, CancellationToken ct = default) => CallAsync("mouse", new { flags, x, y }, ct);
    public Task RequestResizeAsync(int width, int height, CancellationToken ct = default) => RequestResizeAsync(width, height, 100, ct);
    public Task RequestResizeAsync(int width, int height, int scalePercent, CancellationToken ct = default) => CallAsync("resize", new { width, height, scale = scalePercent }, ct);
    public Task RequestMonitorLayoutAsync(RdpMonitorLayout layout, int scalePercent = 100, CancellationToken ct = default) => CallAsync("monitors", new { layout, scale = scalePercent }, ct);
    public Task SetDisplayUpdatesAsync(bool visible, CancellationToken ct = default) => CallAsync("display", new { visible }, ct);
    public Task OfferFormatsAsync(string formats, CancellationToken cancellationToken) => CallAsync("formats", new { formats }, cancellationToken);
    public Task RequestFormatAsync(uint format, CancellationToken cancellationToken) => CallAsync("format", new { format }, cancellationToken);
    public Task RespondFormatAsync(byte[] data, bool success, CancellationToken cancellationToken) => CallAsync("formatResponse", new { data, success }, cancellationToken);
    public Task RequestFileAsync(uint stream, uint index, uint flags, ulong offset, uint length, CancellationToken cancellationToken) => RequestFileVersionAsync(stream, index, flags, offset, length, null, cancellationToken);
    public Task RequestFileVersionAsync(uint stream, uint index, uint flags, ulong offset, uint length, uint? clipDataId, CancellationToken cancellationToken) => CallAsync("file", new { stream, index, flags, offset, length, version = clipDataId }, cancellationToken);
    public Task RespondFileAsync(uint stream, byte[] data, bool success, CancellationToken cancellationToken) => CallAsync("fileResponse", new { stream, data, success }, cancellationToken);
    public Task LockClipboardAsync(uint id, bool locked, CancellationToken cancellationToken) => CallAsync("lock", new { id, locked }, cancellationToken);
    public Task ActivateWindowAsync(uint windowId, bool active, CancellationToken ct = default) => CallAsync("activate", new { id = windowId, active }, ct);
    public Task CloseWindowAsync(uint windowId, CancellationToken ct = default) => CallAsync("closeWindow", new { id = windowId }, ct);
    public Task MoveWindowAsync(uint windowId, int x, int y, int width, int height, CancellationToken ct = default) => CallAsync("moveWindow", new { id = windowId, x, y, width, height }, ct);
    public Task SetWindowStateAsync(uint windowId, bool maximized, CancellationToken ct = default) => CallAsync("windowState", new { id = windowId, maximized }, ct);
    internal Task AbortAsync(string reason) => CallAsync("abort", new { reason }, _stop.Token);

    private async Task<object?> DialAsync(string method, JsonElement? payload, CancellationToken cancellationToken)
    {
        try
        {
            object result = await DialCoreAsync(method, payload, cancellationToken).ConfigureAwait(false);
            return new RdpWorkerReply(RdpWorkerJson.Encode(result));
        }
        catch (Exception error) { return new RdpWorkerReply(Failure: RdpWorkerFailure.From(error)); }
    }

    private async Task<object> DialCoreAsync(string method, JsonElement? payload, CancellationToken cancellationToken)
    {
        if (method != "dial") { throw new NotSupportedException("Unknown RDP host network operation."); }
        RdpWorkerDial request = RdpWorkerJson.Decode<RdpWorkerDial>(payload);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token);
        HostTcpConnection connection = await _context.Network.ConnectTcpAsync(request.Host, request.Port,
            new TcpConnectOptions { ConnectTimeout = TimeSpan.FromSeconds(120), KeepAliveIdle = TimeSpan.FromSeconds(30) }, linked.Token).ConfigureAwait(false);
        NamedPipeServerStream? pipe = null;
        try
        {
            string name = RdpWorkerPipes.Name();
            byte[] token = RandomNumberGenerator.GetBytes(32);
            pipe = RdpWorkerPipes.Server(name);
            Task relay = RelayAsync(pipe, token, connection.Stream);
            _relays.TryAdd(relay, 0);
            _ = ObserveRelayAsync(relay);
            IPEndPoint? endpoint = connection.RemoteEndPoint;
            return new RdpWorkerDialResult(name, token, connection.ViaProxy, endpoint?.Address.ToString(), endpoint?.Port ?? 0);
        }
        catch { pipe?.Dispose(); await connection.Stream.DisposeAsync().ConfigureAwait(false); throw; }
    }

    private async Task RelayAsync(NamedPipeServerStream pipe, byte[] token, Stream network)
    {
        await using (pipe.ConfigureAwait(false))
        await using (network.ConfigureAwait(false))
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            await RdpWorkerPipes.AcceptAsync(pipe, token, stop.Token).ConfigureAwait(false);
            Task outgoing = pipe.CopyToAsync(network, stop.Token), incoming = network.CopyToAsync(pipe, stop.Token);
            await Task.WhenAny(outgoing, incoming).ConfigureAwait(false);
            stop.Cancel();
            pipe.Dispose(); network.Dispose();
            try { await Task.WhenAll(outgoing, incoming).ConfigureAwait(false); }
            catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException) { }
        }
    }
    private async Task ObserveRelayAsync(Task task)
    {
        try { await task.ConfigureAwait(false); }
        catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException) { }
        finally { _relays.TryRemove(task, out _); }
    }
    public ValueTask DisposeAsync()
    {
        lock (_disposeGate) { return new(_disposeTask ??= DisposeCoreAsync()); }
    }
    private async Task DisposeCoreAsync()
    {
        Interlocked.Exchange(ref _ended, 1);
        Volatile.Write(ref _connected, 0);
        _stop.Cancel();
        _frames.Dispose();
        try
        {
            await _rpc.DisposeAsync().ConfigureAwait(false);
            if (_framesTask is { } frames) { await frames.ConfigureAwait(false); }
            try { await Task.WhenAll(_relays.Keys).ConfigureAwait(false); }
            catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException) { }
        }
        finally { await _lease.DisposeAsync().ConfigureAwait(false); }
    }
}
