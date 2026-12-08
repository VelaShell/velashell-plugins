using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using VelaShell.ElevatedTerminal;
using VelaShell.PluginSdk.Logging;
using VelaShell.PluginSdk.Protocols;
using static VelaShell.ElevatedTerminal.ElevatedPtyProtocol;

namespace VelaShell.Plugin.ElevatedTerminal;

/// <summary>
/// 一条以管理员身份运行的本地终端会话(#854):<see cref="IProtocolTerminalSession" /> 的实现,
/// 字节经命名管道在插件与 UAC 拉起的提权宿主之间转发。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么要多一个进程</b>:Windows 上提权只有一条正规的路 —— <c>ShellExecuteEx(runas)</c> 由 AppInfo 服务弹 UAC。
/// 这个接口不收 <c>STARTUPINFOEX</c>,伪控制台属性传不过去,句柄也继承不过去;所以「把 ConPTY 里的 shell 直接提权」做不到。
/// 这里用 UAC 拉起插件目录里的 <c>VelaShell.ElevatedTerminal.Host.exe</c>,伪控制台与 shell 都建在<b>宿主自己</b>里面,
/// 字节经命名管道转发(帧格式见 <see cref="ElevatedPtyProtocol" />)。
/// </para>
/// <para>
/// <b>两边怎么认人</b>:管道由本进程建(高完整性级别的宿主建的对象,普通权限的本进程打不开),ACL 只放当前用户与
/// <c>BUILTIN\Administrators</c>(后者是给「标准用户输入另一个管理员的凭据」这种提权:那时宿主以那个管理员身份运行),
/// 显式拒绝网络登录。宿主连上来后,本进程核对「对端进程 Id = UAC 拉起的那个进程」与一次性随机数;宿主那边同样核对
/// 「管道服务端 = 命令行里的父进程」。双方都认过,宿主才启动 shell。
/// </para>
/// <para>
/// <b>生命周期</b>:一个标签一个宿主、一次 UAC,没有常驻的提权进程。普通权限的本进程杀不掉提权进程,
/// 所以收场只靠两条:关标签时发 <see cref="FrameType.Terminate" />;或者宿主发现管道断了(VelaShell 退出、崩溃)自己终止 Job。
/// 两条都会经 Job Object 把整棵进程树一起带走。
/// </para>
/// <para>
/// <b>剩下的风险要说清楚</b>(手册里也写了):与 Windows sudo 的 inline 模式同级 —— 同一用户下能注入 VelaShell 进程的
/// 恶意程序,可以借这个管理员 shell 执行命令。所以协议声明了 <see cref="ProtocolFeatures.Elevated" />:
/// 宿主不让这种标签进同步输入频道、不对其它插件 / AI 开放读写;企业可以用策略整体禁用(<see cref="ElevatedTerminalSupport" />)。
/// </para>
/// </remarks>
[SupportedOSPlatform("windows")]
internal sealed class ElevatedTerminalSession : IProtocolTerminalSession
{
    /// <summary>UAC 同意之后,等宿主连上管道的上限(单文件宿主冷启动要解压 + 杀软扫描,可能要几秒)。</summary>
    internal static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(30);

    /// <summary>连上之后,每一步握手(Hello、Started)的上限。</summary>
    internal static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(15);

    /// <summary>关标签时发 Terminate 的上限:宿主卡住也不拖住 UI,超时就直接关管道(宿主随之自尽)。</summary>
    private static readonly TimeSpan TerminateSendTimeout = TimeSpan.FromSeconds(2);

    private const int ErrorCancelled = 1223;

    private readonly NamedPipeServerStream _pipe;
    private readonly Process _host;
    private readonly IPluginLogger _log;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly Stopwatch _lifetime = Stopwatch.StartNew();
    private byte[] _pending = [];
    private int _pendingOffset;
    private volatile bool _closed;
    private volatile bool _disposed;

    private ElevatedTerminalSession(NamedPipeServerStream pipe, Process host, int shellProcessId, IPluginLogger log)
    {
        _pipe = pipe;
        _host = host;
        _log = log;
        ShellProcessId = shellProcessId;
    }

    /// <summary>宿主里那个 shell 的进程 Id(诊断用)。</summary>
    public int ShellProcessId { get; }

    /// <summary>shell 的退出码;还没退出、或宿主没报就断开时为 null。</summary>
    public int? ExitCode { get; private set; }

    /// <summary>
    /// 弹 UAC、拉起提权宿主、握手,返回一条已经连着管理员 shell 的会话。
    /// </summary>
    /// <param name="hostPath">提权宿主的绝对路径(<see cref="ElevatedTerminalSupport.HostPath" />)。</param>
    /// <param name="shellId">白名单里的 shell 标识(<see cref="AllowedShellIds" />)。</param>
    /// <param name="workingDirectory">起始目录;宿主会再核实一遍,不存在就落到用户主目录。</param>
    /// <param name="columns">初始列数。</param>
    /// <param name="rows">初始行数。</param>
    /// <param name="log">插件日志。</param>
    /// <param name="launcher">启动方式;null = <see cref="Process.Start(ProcessStartInfo)" />。测试里换成不弹 UAC 的普通启动,走的仍是同一套管道与握手。</param>
    /// <param name="useRunAs">是否用 runas 动词(弹 UAC)。测试里为 false。</param>
    /// <param name="cancellationToken">取消。UAC 弹窗本身取消不了,取消发生在它之后的等待上。</param>
    /// <returns>已连上的会话。</returns>
    /// <exception cref="ElevationCanceledException">用户在 UAC 上点了「否」。</exception>
    internal static async Task<ElevatedTerminalSession> StartAsync(
        string hostPath,
        string shellId,
        string? workingDirectory,
        int columns,
        int rows,
        IPluginLogger log,
        Func<ProcessStartInfo, Process?>? launcher = null,
        bool useRunAs = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(hostPath);
        ArgumentNullException.ThrowIfNull(shellId);
        ArgumentNullException.ThrowIfNull(log);
        launcher ??= Process.Start;
        if (!AllowedShellIds.Contains(shellId))
        {
            throw new ArgumentException($"Shell '{shellId}' cannot be run elevated.", nameof(shellId));
        }
        if (!File.Exists(hostPath))
        {
            throw new FileNotFoundException($"{HostExecutableName} not found ({hostPath}).", hostPath);
        }

        string pipeName = "vse-" + Guid.NewGuid().ToString("N")[..24];
        string nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        NamedPipeServerStream pipe = CreatePipe(pipeName);
        Process? host = null;
        try
        {
            var startInfo = new ProcessStartInfo(hostPath)
            {
                UseShellExecute = useRunAs,
                Verb = useRunAs ? "runas" : "",
                WorkingDirectory = Path.GetDirectoryName(hostPath)!,
                Arguments = BuildHostArguments(pipeName, shellId, workingDirectory, columns, rows, nonce, Environment.ProcessId),
            };
            var elevation = Stopwatch.StartNew();
            try
            {
                // ShellExecuteEx(runas) 要等用户在 UAC 上点完才返回:不能占着 UI 线程。
                // Process.Start 在非 STA 线程上会自己另起一个 STA 线程调 ShellExecuteEx,这里放心丢给线程池。
                host = await Task.Run(() => launcher(startInfo), CancellationToken.None).ConfigureAwait(false);
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
            {
                log.Info($"elevated {shellId}: UAC declined after {elevation.ElapsedMilliseconds} ms");
                throw new ElevationCanceledException();
            }
            if (host is null)
            {
                throw new InvalidOperationException($"{HostExecutableName} did not start.");
            }
            int hostPid = host.Id;
            log.Info($"elevated {shellId}: host pid={hostPid} started after {elevation.ElapsedMilliseconds} ms (includes the UAC prompt)");

            await WaitForHostConnectionAsync(pipe, host, cancellationToken).ConfigureAwait(false);

            // 管道名谁都猜不到,但同一用户下谁都能连 —— 按内核给的对端进程 Id 认人。
            int? clientPid = PipePeer.GetClientProcessId(pipe);
            if (clientPid != hostPid)
            {
                throw new InvalidOperationException(
                    $"Unexpected process {clientPid?.ToString() ?? "?"} connected to the elevated terminal pipe (expected {hostPid}).");
            }

            Frame hello = await ReadHandshakeFrameAsync(pipe, cancellationToken).ConfigureAwait(false);
            if (hello.Type != FrameType.Hello
                || !TryDecodeHello(hello.Payload, out byte version, out byte[] echoed)
                || version != ElevatedPtyProtocol.Version
                || !CryptographicOperations.FixedTimeEquals(echoed, Encoding.UTF8.GetBytes(nonce)))
            {
                throw new InvalidOperationException("The elevated terminal host failed the handshake (protocol version or nonce mismatch).");
            }
            await pipe.WriteAsync(Encode(FrameType.Accept, []), cancellationToken).ConfigureAwait(false);
            await pipe.FlushAsync(cancellationToken).ConfigureAwait(false);

            Frame started = await ReadHandshakeFrameAsync(pipe, cancellationToken).ConfigureAwait(false);
            if (started.Type == FrameType.Failed)
            {
                throw new InvalidOperationException(Encoding.UTF8.GetString(started.Payload));
            }
            if (started.Type != FrameType.Started || !TryDecodeInt32(started.Payload, out int shellPid))
            {
                throw new InvalidOperationException($"The elevated terminal host sent {started.Type} instead of Started.");
            }
            log.Info($"elevated {shellId}: started pid={shellPid} in host pid={hostPid} size={columns}x{rows}");
            return new ElevatedTerminalSession(pipe, host, shellPid, log);
        }
        catch
        {
            // 关掉管道就够了:宿主读到断管会自己终止 Job 退出(本进程反正也杀不动它)。
            await pipe.DisposeAsync().ConfigureAwait(false);
            host?.Dispose();
            throw;
        }
    }

    /// <inheritdoc />
    /// <remarks>Exited / Failed 帧、断管或协议错误都归一化为 EOF(返回 0),宿主据此把标签置为已断开。</remarks>
    public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        while (_pendingOffset >= _pending.Length)
        {
            if (_closed || _disposed)
            {
                return 0;
            }
            Frame? frame;
            try
            {
                frame = await ReadFrameAsync(_pipe, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException or InvalidDataException)
            {
                if (!_closed && !_disposed && ex is not OperationCanceledException)
                {
                    _log.Warn($"elevated pid={ShellProcessId} read failed, treating as EOF: {ex.GetType().Name}: {ex.Message}");
                }
                _closed = true;
                return 0;
            }
            switch (frame)
            {
                case null:
                    // 宿主没报 Exited 就断了:被杀、崩溃,或者用户在任务管理器里结束了它。
                    _log.Info($"elevated pid={ShellProcessId}: host pipe closed after {_lifetime.ElapsedMilliseconds} ms");
                    _closed = true;
                    return 0;
                case { Type: FrameType.Output } output:
                    _pending = output.Payload;
                    _pendingOffset = 0;
                    break;
                case { Type: FrameType.Exited } exited:
                    ExitCode = TryDecodeInt32(exited.Payload, out int code) ? code : null;
                    _log.Info($"elevated pid={ShellProcessId} exited code={(ExitCode is { } c ? $"{c} (0x{c:X8})" : "unknown")} after {_lifetime.ElapsedMilliseconds} ms");
                    _closed = true;
                    return 0;
                case { Type: FrameType.Failed } failed:
                    _log.Warn($"elevated pid={ShellProcessId}: host failed: {Encoding.UTF8.GetString(failed.Payload)}");
                    _closed = true;
                    return 0;
                default:
                    // 握手之后不该再有别的帧;版本内不认识的类型丢掉,不拿它当输出。
                    break;
            }
        }
        int n = Math.Min(buffer.Length, _pending.Length - _pendingOffset);
        _pending.AsMemory(_pendingOffset, n).CopyTo(buffer);
        _pendingOffset += n;
        return n;
    }

    /// <inheritdoc />
    /// <remarks>流已关闭时静默丢弃;大段粘贴按帧上限切开。</remarks>
    public async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
    {
        if (_closed || _disposed || data.IsEmpty)
        {
            return;
        }
        for (int sent = 0; sent < data.Length; sent += MaxPayload)
        {
            int chunk = Math.Min(MaxPayload, data.Length - sent);
            byte[] frame = Encode(FrameType.Input, data.Span.Slice(sent, chunk));
            await SendAsync(frame, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// 写侧与 <see cref="WriteAsync" /> 共用一把锁:按调用顺序写出,拖拽风暴里也不会让一个过期尺寸插在半帧中间。
    /// </remarks>
    public async ValueTask ResizeAsync(int columns, int rows, CancellationToken cancellationToken = default)
    {
        if (_closed || _disposed)
        {
            return;
        }
        await SendAsync(Encode(FrameType.Resize, EncodeResize(columns, rows)), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>关标签:请宿主终止整棵进程树,然后关管道(宿主读到断管同样会终止并退出)。</summary>
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }
        if (!_closed)
        {
            using var timeout = new CancellationTokenSource(TerminateSendTimeout);
            try
            {
                await SendAsync(Encode(FrameType.Terminate, []), timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 宿主卡着不收:直接关管道,它读到断管一样会收场。
            }
        }
        _disposed = true;
        _closed = true;
        try
        {
            await _pipe.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // 宿主已经走了:管道关不干净也无所谓。
        }
        _host.Dispose();
        // _writeLock 刻意不释放:没用过 AvailableWaitHandle 的 SemaphoreSlim 不持有内核对象,
        // 而释放它会让一个恰好并发进来的 ResizeAsync 在 WaitAsync 上抛 ObjectDisposedException。
    }

    /// <summary>拼宿主的命令行。UAC 的「显示详细信息」里看得到它,所以只放必要的几项,一眼能看懂。</summary>
    internal static string BuildHostArguments(string pipeName, string shellId, string? workingDirectory, int columns, int rows, string nonce, int parentProcessId)
    {
        var sb = new StringBuilder();
        sb.Append(Args.Shell).Append(' ').Append(QuoteArgument(shellId));
        if (!string.IsNullOrWhiteSpace(workingDirectory))
        {
            sb.Append(' ').Append(Args.WorkingDirectory).Append(' ').Append(QuoteArgument(Path.TrimEndingDirectorySeparator(workingDirectory.Trim())));
        }
        sb.Append(' ').Append(Args.Columns).Append(' ').Append(Math.Clamp(columns, 2, 500));
        sb.Append(' ').Append(Args.Rows).Append(' ').Append(Math.Clamp(rows, 2, 500));
        sb.Append(' ').Append(Args.Pipe).Append(' ').Append(QuoteArgument(pipeName));
        sb.Append(' ').Append(Args.Parent).Append(' ').Append(parentProcessId);
        sb.Append(' ').Append(Args.Nonce).Append(' ').Append(QuoteArgument(nonce));
        return sb.ToString();
    }

    /// <summary>
    /// 建管道:只此一个实例(FILE_FLAG_FIRST_PIPE_INSTANCE,同名管道已存在就失败,抢注的一方拿不到我们的连接),
    /// ACL = 当前用户全权 + Administrators 读写 + 拒绝网络登录。
    /// </summary>
    private static NamedPipeServerStream CreatePipe(string pipeName)
    {
        using var identity = WindowsIdentity.GetCurrent();
        SecurityIdentifier user = identity.User ?? throw new InvalidOperationException("Current user has no SID.");
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.FullControl, AccessControlType.Allow));
        // 标准用户输入另一个管理员的凭据提权时,宿主以那个管理员身份运行:按组放行。能走到这一步的人本来就是管理员。
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize,
            AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Deny));
        // FirstPipeInstance:同名管道已经存在(有人抢先占了这个名字)时直接失败,而不是成为别人那根管道的又一个实例。
        return NamedPipeServerStreamAcl.Create(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 0, 0, security);
    }

    private static async Task WaitForHostConnectionAsync(NamedPipeServerStream pipe, Process host, CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(ConnectTimeout);
        Task connect = pipe.WaitForConnectionAsync(cts.Token);
        Task exited = host.WaitForExitAsync(cts.Token);
        await Task.WhenAny(connect, exited).ConfigureAwait(false);
        Observe(connect);
        Observe(exited);
        if (connect.IsCompletedSuccessfully)
        {
            return;
        }
        if (HasExited(host))
        {
            throw new InvalidOperationException($"{HostExecutableName} exited before connecting (exit code {DescribeExitCode(host)}).");
        }
        cancellationToken.ThrowIfCancellationRequested();
        throw new TimeoutException($"{HostExecutableName} did not connect within {ConnectTimeout.TotalSeconds:0}s.");
    }

    private static async Task<Frame> ReadHandshakeFrameAsync(Stream pipe, CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(HandshakeTimeout);
        try
        {
            return await ReadFrameAsync(pipe, cts.Token).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"{HostExecutableName} closed the pipe during the handshake.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"{HostExecutableName} did not complete the handshake within {HandshakeTimeout.TotalSeconds:0}s.");
        }
    }

    private async Task SendAsync(byte[] frame, CancellationToken cancellationToken)
    {
        try
        {
            await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return;
        }
        try
        {
            await _pipe.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
            await _pipe.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // 宿主已经走了:丢弃,读端随后给出 EOF。
        }
        finally
        {
            _writeLock.Release();
        }
    }

    // UAC 拉起的进程,本进程拿到的句柄权限有限(等待与查询可以,结束不行);查询失败一律按「没退出」处理。
    private static bool HasExited(Process process)
    {
        try
        {
            return process.HasExited;
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            return false;
        }
    }

    private static string DescribeExitCode(Process process)
    {
        try
        {
            int code = process.ExitCode;
            return $"{code} (0x{code:X8})";
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            return "unknown";
        }
    }

    private static void Observe(Task task) =>
        _ = task.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
}

/// <summary>用户在 UAC 弹窗上点了「否」(或关掉了它)。<see cref="ElevatedTerminal" /> 把它翻成带说明的 <see cref="ProtocolConnectionException" />。</summary>
internal sealed class ElevationCanceledException : OperationCanceledException
{
    /// <summary>构造。</summary>
    public ElevationCanceledException()
        : base("The UAC prompt was declined.")
    {
    }
}
