using VelaShell.Rdp;

namespace VelaShell.Plugin.Rdp.Tests;

internal sealed class FakeRdpSession : IRdpSession, IRdpAudioSource, IRdpNetworkSource, IRdpRemoteAppSource, IRdpPointerSource
{
    public bool IsRemoteApp { get; init; }
    public bool SupportsClipboardLock { get; init; }
    public IReadOnlyList<RemoteAppWindow> RemoteWindows { get; private set; } = [];
    public event Action? RemoteWindowsChanged;
    internal readonly List<string> _remoteCommands = [];
    internal void EmitWindows(params RemoteAppWindow[] windows) { RemoteWindows = windows; RemoteWindowsChanged?.Invoke(); }
    public Task ActivateWindowAsync(uint id, bool active, CancellationToken ct = default) { _remoteCommands.Add($"activate:{id}:{active}"); return Task.CompletedTask; }
    public Task CloseWindowAsync(uint id, CancellationToken ct = default) { _remoteCommands.Add($"close:{id}"); return Task.CompletedTask; }
    public Task MoveWindowAsync(uint id, int x, int y, int width, int height, CancellationToken ct = default) { _remoteCommands.Add($"move:{id}:{x}:{y}:{width}:{height}"); return Task.CompletedTask; }
    public Task SetWindowStateAsync(uint id, bool maximized, CancellationToken ct = default) { _remoteCommands.Add($"maximize:{id}:{maximized}"); return Task.CompletedTask; }
    public RdpNetworkStatus NetworkStatus { get; private set; } = new();
    public event Action<RdpNetworkStatus>? NetworkChanged;
    internal void SetNetwork(RdpNetworkStatus status) { NetworkStatus = status; NetworkChanged?.Invoke(status); }
    public event Action<Exception>? AudioPlaybackFailed;
    internal void FailAudio(Exception error) => AudioPlaybackFailed?.Invoke(error);
    public event Action<RdpPointer>? PointerChanged;
    internal void EmitPointer(RdpPointer pointer) => PointerChanged?.Invoke(pointer);
    public event Action? FrameAvailable;
    public event Action<Exception?>? Disconnected;
    public event Action<RdpClipboardEvent>? ClipboardEvent;
    public bool IsConnected { get; private set; } = true;
    internal int _disposeCount;
    internal readonly List<(uint Code, bool Down)> _keys = [];
    /// <summary>Keys ("1d+" / "1d-") and Unicode runs ("'text'") in the order they were sent.</summary>
    internal readonly List<string> _input = [];
    internal readonly List<(uint Flags, uint X, uint Y)> _mouse = [];
    internal readonly List<(int Width, int Height)> _resizes = [];
    internal readonly List<bool> _displayUpdates = [];
    internal readonly List<int> _resizeScales = [];
    internal readonly List<(uint Id, bool Locked)> _clipboardLocks = [];
    internal readonly List<uint> _formatRequests = [];
    internal readonly List<string> _formatOffers = [];
    internal Func<uint, bool, CancellationToken, Task>? LockClipboardHook { get; set; }
    internal Func<string, CancellationToken, Task>? OfferFormatsHook { get; set; }
    internal Func<uint, CancellationToken, Task>? RequestFormatHook { get; set; }
    private RdpFrame? _frame;
    private RdpFrame? _latest;
    private bool _pending;
    public RdpFrame? TakeFrame() => Interlocked.Exchange(ref _frame, null);
    internal void Emit(RdpFrame frame) { _frame = frame; _latest = frame; _pending = true; FrameAvailable?.Invoke(); }
    public RdpFrameCopy CopyFrame(Span<byte> destination, int stride, int width, int height, bool full = false)
    {
        if (_latest is not { } frame) { return new(width, height, default, false); }
        if (frame.Width != width || frame.Height != height) { return new(frame.Width, frame.Height, default, true); }
        if (!_pending && !full) { return new(width, height, default, false); }
        for (int row = 0; row < height; row++) { frame.Pixels.AsSpan(row * width * 4, width * 4).CopyTo(destination[(row * stride)..]); }
        _pending = false;
        return new(width, height, new(0, 0, width, height), false);
    }
    internal void Disconnect(Exception? failure = null) { IsConnected = false; Disconnected?.Invoke(failure); }
    internal void EmitClipboard(RdpClipboardEvent data) => ClipboardEvent?.Invoke(data);
    public Task KeyAsync(uint code, bool down, CancellationToken ct = default) { _keys.Add((code, down)); _input.Add($"{code:x}{(down ? "+" : "-")}"); return Task.CompletedTask; }
    public Task UnicodeAsync(string text, CancellationToken ct = default) { _input.Add($"'{text}'"); return Task.CompletedTask; }
    public Task MouseAsync(uint flags, uint x, uint y, CancellationToken ct = default) { _mouse.Add((flags, x, y)); return Task.CompletedTask; }
    public Task RequestResizeAsync(int width, int height, CancellationToken ct = default) { _resizes.Add((width, height)); return Task.CompletedTask; }
    public Task RequestResizeAsync(int width, int height, int scalePercent, CancellationToken ct = default) { _resizes.Add((width, height)); _resizeScales.Add(scalePercent); return Task.CompletedTask; }
    public Task SetDisplayUpdatesAsync(bool visible, CancellationToken ct = default) { _displayUpdates.Add(visible); return Task.CompletedTask; }
    public Task OfferFormatsAsync(string formats, CancellationToken cancellationToken)
    {
        lock (_formatOffers) { _formatOffers.Add(formats); }
        return OfferFormatsHook?.Invoke(formats, cancellationToken) ?? Task.CompletedTask;
    }
    public Task RequestFormatAsync(uint format, CancellationToken cancellationToken)
    {
        lock (_formatRequests) { _formatRequests.Add(format); }
        return RequestFormatHook?.Invoke(format, cancellationToken) ?? Task.CompletedTask;
    }
    public Task LockClipboardAsync(uint id, bool locked, CancellationToken cancellationToken)
    {
        lock (_clipboardLocks) { _clipboardLocks.Add((id, locked)); }
        return LockClipboardHook?.Invoke(id, locked, cancellationToken) ?? Task.CompletedTask;
    }
    public Task RespondFormatAsync(byte[] data, bool success, CancellationToken cancellationToken) => Task.CompletedTask;
    public Task RequestFileAsync(uint stream, uint index, uint flags, ulong offset, uint length, CancellationToken cancellationToken) => Task.CompletedTask;
    public Task RespondFileAsync(uint stream, byte[] data, bool success, CancellationToken cancellationToken) => Task.CompletedTask;
    public ValueTask DisposeAsync() { _disposeCount++; IsConnected = false; return ValueTask.CompletedTask; }
}
