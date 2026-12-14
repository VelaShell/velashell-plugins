using System.IO.Pipes;
using System.Net;
using System.Text.Json;
using System.Threading.Channels;
using VelaShell.PluginSdk.Rpc;
using VelaShell.Rdp;

namespace VelaShell.Plugin.Rdp;

internal sealed class RdpWorkerHostSession(RdpWorkerOpen open, RdpConnectOperation? connect = null)
{
    private readonly Lock _connectionGate = new();
    private Task<IRdpSession>? _connection;
    private bool _closing;
    private readonly CancellationTokenSource _stop = new();
    private readonly Channel<(RdpWorkerEvent Event, int Bytes)> _events = Channel.CreateBounded<(RdpWorkerEvent, int)>(64);
    private readonly Channel<bool> _frames = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    private long _queuedBytes;
    private RpcConnection? _rpc;
    private int _connecting;

    internal async Task RunAsync(CancellationToken cancellationToken)
    {
        using CancellationTokenRegistration registration = cancellationToken.Register(_stop.Cancel);
        try
        {
            await using NamedPipeClientStream control = await RdpWorkerPipes.ConnectAsync(open.ControlPipe, open.Token, _stop.Token).ConfigureAwait(false);
            await using NamedPipeClientStream frames = await RdpWorkerPipes.ConnectAsync(open.FramePipe, open.Token, _stop.Token).ConfigureAwait(false);
            await using var rpc = new RpcConnection(control);
            _rpc = rpc;
            rpc.SetRequestHandler(HandleAsync);
            rpc.Disconnected += _stop.Cancel;
            rpc.Start();
            Task events = EventsAsync(rpc);
            Task pictures = FramesAsync(frames);
            try { await Task.Delay(Timeout.Infinite, _stop.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
            await rpc.DisposeAsync().ConfigureAwait(false);
            frames.Dispose();
            try { await Task.WhenAll(events, pictures).ConfigureAwait(false); }
            catch (Exception) when (_stop.IsCancellationRequested) { }
        }
        finally
        {
            _stop.Cancel();
            Task<IRdpSession>? connection;
            lock (_connectionGate) { _closing = true; connection = _connection; }
            if (connection is not null)
            {
                try
                {
                    IRdpSession session = await connection.ConfigureAwait(false);
                    await session.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception) when (_stop.IsCancellationRequested) { }
            }
        }
    }

    private async Task<object?> HandleAsync(string method, JsonElement? payload, CancellationToken cancellationToken)
    {
        try
        {
            object? result = null;
            if (method == "connect")
            {
                if (Interlocked.Exchange(ref _connecting, 1) != 0) { throw new InvalidOperationException("RDP session already initialized."); }
                RdpWorkerConnect request = RdpWorkerJson.Decode<RdpWorkerConnect>(payload);
                RdpClientOptions options = RdpWorkerJson.Decode<RdpClientOptions>(request.Options) with
                {
                    Dialer = DialAsync,
                    GraphicsLog = value => Enqueue("log", value),
                    DriveRedirectionLog = value => Enqueue("log", value)
                };
                Task<IRdpSession> connection;
                lock (_connectionGate)
                {
                    ObjectDisposedException.ThrowIf(_closing, this);
                    connection = _connection = (connect ?? ConnectAsync)(options, RdpWorkerJson.Cookie(request.Cookie),
                        request.Redirection is { } redirection ? new(redirection) : null, _stop.Token);
                }
                IRdpSession session = await connection.ConfigureAwait(false);
                Session = session;
                _stop.Token.ThrowIfCancellationRequested();
                session.FrameAvailable += () => _frames.Writer.TryWrite(true);
                session.Disconnected += failure => Enqueue("disconnected", new RdpWorkerEnd(RdpWorkerState.From(session), RdpWorkerFailure.From(failure)));
                session.ClipboardEvent += value =>
                {
                    // Clipboard capabilities arrive after the worker connect reply. Publish the
                    // refreshed state before the event so the bridge sees lock support in time.
                    Enqueue("state", RdpWorkerState.From(session));
                    Enqueue("clipboard", value);
                };
                if (session is IRdpPointerSource pointer) { pointer.PointerChanged += value => Enqueue("pointer", new RdpWorkerPointer(value.Kind, value.Width, value.Height, value.HotspotX, value.HotspotY, value.Bgra)); }
                if (session is IRdpNetworkSource network) { network.NetworkChanged += value => Enqueue("network", value); }
                if (session is IRdpAudioSource audio) { audio.AudioPlaybackFailed += value => Enqueue("audio", RdpWorkerFailure.From(value)); }
                if (session is IRdpRemoteAppSource app) { app.RemoteWindowsChanged += () => Enqueue("windows", new RdpWorkerWindows(app.IsRemoteApp, app.ActiveRemoteWindow, app.RemoteWindows)); }
                if (!session.IsConnected) { throw new RdpConnectionLostException(new IOException("RDP session ended while connecting.")); }
                result = RdpWorkerState.From(session);
            }
            else if (method == "start")
            {
                IRdpSession session = Session;
                if (session is IRdpNetworkSource network) { Enqueue("network", network.NetworkStatus); }
                if (session is IRdpRemoteAppSource app) { Enqueue("windows", new RdpWorkerWindows(app.IsRemoteApp, app.ActiveRemoteWindow, app.RemoteWindows)); }
                _frames.Writer.TryWrite(true);
            }
            else
            {
                IRdpSession session = Session;
                JsonElement p = payload ?? throw new InvalidDataException("Missing RDP command.");
                uint U(string name) => p.GetProperty(name).GetUInt32();
                int I(string name) => p.GetProperty(name).GetInt32();
                bool B(string name) => p.GetProperty(name).GetBoolean();
                byte[] Data() => p.GetProperty("data").GetBytesFromBase64();
                IRdpRemoteAppSource App() => session as IRdpRemoteAppSource ?? throw new NotSupportedException("RemoteApp is unavailable.");
                CancellationToken ct = _stop.Token;
                switch (method)
                {
                    case "key": await session.KeyAsync(U("code"), B("down"), ct).ConfigureAwait(false); break;
                    case "unicode": await session.UnicodeAsync(p.GetProperty("text").GetString()!, ct).ConfigureAwait(false); break;
                    case "mouse": await session.MouseAsync(U("flags"), U("x"), U("y"), ct).ConfigureAwait(false); break;
                    case "resize": await session.RequestResizeAsync(I("width"), I("height"), I("scale"), ct).ConfigureAwait(false); break;
                    case "monitors": await session.RequestMonitorLayoutAsync(RdpWorkerJson.Decode<RdpMonitorLayout>(p.GetProperty("layout")), I("scale"), ct).ConfigureAwait(false); break;
                    case "display": await session.SetDisplayUpdatesAsync(B("visible"), ct).ConfigureAwait(false); break;
                    case "formats": await session.OfferFormatsAsync(p.GetProperty("formats").GetString()!, ct).ConfigureAwait(false); break;
                    case "format": await session.RequestFormatAsync(U("format"), ct).ConfigureAwait(false); break;
                    case "formatResponse": await session.RespondFormatAsync(Data(), B("success"), ct).ConfigureAwait(false); break;
                    case "file": await session.RequestFileVersionAsync(U("stream"), U("index"), U("flags"), p.GetProperty("offset").GetUInt64(), U("length"), p.GetProperty("version").Deserialize<uint?>(), ct).ConfigureAwait(false); break;
                    case "fileResponse": await session.RespondFileAsync(U("stream"), Data(), B("success"), ct).ConfigureAwait(false); break;
                    case "lock": await session.LockClipboardAsync(U("id"), B("locked"), ct).ConfigureAwait(false); break;
                    case "activate": await App().ActivateWindowAsync(U("id"), B("active"), ct).ConfigureAwait(false); break;
                    case "closeWindow": await App().CloseWindowAsync(U("id"), ct).ConfigureAwait(false); break;
                    case "moveWindow": await App().MoveWindowAsync(U("id"), I("x"), I("y"), I("width"), I("height"), ct).ConfigureAwait(false); break;
                    case "windowState": await App().SetWindowStateAsync(U("id"), B("maximized"), ct).ConfigureAwait(false); break;
                    case "abort": ((RdpManagedSession)session).AbortConnection(p.GetProperty("reason").GetString()!); break;
                    default: throw new ArgumentException("Unknown RDP worker operation.", nameof(method));
                }
            }
            return new RdpWorkerReply(result is null ? null : RdpWorkerJson.Encode(result));
        }
        catch (Exception error) { return new RdpWorkerReply(Failure: RdpWorkerFailure.From(error)); }
    }

    private IRdpSession Session { get => field ?? throw new InvalidOperationException("RDP session is not connected."); set; }

    private static async Task<IRdpSession> ConnectAsync(RdpClientOptions options, VelaShell.Rdp.Pdu.AutoReconnectCookie? cookie,
        RdpServerRedirectionException? redirection, CancellationToken cancellationToken) => redirection is not null
        ? await RdpManagedSession.ConnectRedirectedAsync(options, redirection, cancellationToken).ConfigureAwait(false)
        : await RdpManagedSession.ConnectAsyncWithCookie(options, cookie, cancellationToken).ConfigureAwait(false);

    private async Task<RdpDialedConnection> DialAsync(string host, int port, CancellationToken cancellationToken)
    {
        RdpWorkerReply reply = await _rpc!.RequestAsync<RdpWorkerReply>("dial", new RdpWorkerDial(host, port),
            Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false) ?? throw new IOException("Host network bridge is unavailable.");
        if (reply.Failure is { } failure) { throw failure.Restore(); }
        RdpWorkerDialResult result = RdpWorkerJson.Decode<RdpWorkerDialResult>(reply.Value);
        NamedPipeClientStream pipe = await RdpWorkerPipes.ConnectAsync(result.Pipe, result.Token, cancellationToken).ConfigureAwait(false);
        return new(pipe, result.ViaProxy, result.Address is null ? null : new IPEndPoint(IPAddress.Parse(result.Address), result.Port));
    }

    private void Enqueue<T>(string kind, T value)
    {
        if (_stop.IsCancellationRequested) { return; }
        JsonElement payload = RdpWorkerJson.Encode(value);
        int bytes = System.Text.Encoding.UTF8.GetByteCount(payload.GetRawText());
        if (bytes > 32 * 1024 * 1024 || Interlocked.Add(ref _queuedBytes, bytes) > 64 * 1024 * 1024 ||
            !_events.Writer.TryWrite((new(kind, payload), bytes)))
        {
            _stop.Cancel();
        }
    }

    private async Task EventsAsync(RpcConnection rpc)
    {
        try
        {
            await foreach ((RdpWorkerEvent @event, int bytes) in _events.Reader.ReadAllAsync(_stop.Token).ConfigureAwait(false))
            {
                try { await rpc.NotifyAsync("event", @event).ConfigureAwait(false); }
                finally { Interlocked.Add(ref _queuedBytes, -bytes); }
            }
        }
        catch (Exception) { _stop.Cancel(); }
    }

    private async Task FramesAsync(Stream pipe)
    {
        byte[] pixels = [];
        int width = 0, height = 0;
        try
        {
            await foreach (bool _ in _frames.Reader.ReadAllAsync(_stop.Token).ConfigureAwait(false))
            {
                await Task.Delay(16, _stop.Token).ConfigureAwait(false);
                RdpFrameCopy copy = Session.CopyFrame(pixels, width * 4, width, height);
                if (copy.SizeChanged)
                {
                    RdpWorkerPipes.Validate(copy.Width, copy.Height, new(0, 0, copy.Width, copy.Height));
                    width = copy.Width; height = copy.Height;
                    pixels = new byte[checked(width * height * 4)];
                    copy = Session.CopyFrame(pixels, width * 4, width, height, true);
                }
                if (!copy.Changed.IsEmpty)
                {
                    await RdpWorkerPipes.WriteFrameAsync(pipe, width, height, copy.Changed, pixels, _stop.Token).ConfigureAwait(false);
                }
            }
        }
        catch (Exception) { _stop.Cancel(); }
    }
}
