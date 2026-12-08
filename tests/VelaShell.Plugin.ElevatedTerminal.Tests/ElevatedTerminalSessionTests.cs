using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using VelaShell.ElevatedTerminal;
using VelaShell.PluginSdk.Testing;

namespace VelaShell.Plugin.ElevatedTerminal.Tests;

/// <summary>
/// 管理员终端的端到端(#854):真实的 <c>VelaShell.ElevatedTerminal.Host.exe</c>(插件构建发布出来的单文件版)、
/// 真实的命名管道、真实的握手与 cmd。
/// </summary>
/// <remarks>
/// 只有一处与生产不同:启动方式。生产走 <c>ShellExecuteEx(runas)</c> 弹 UAC,测试里没人点「是」,
/// 所以换成普通的 <see cref="Process.Start(ProcessStartInfo)" />,宿主以普通权限运行。
/// 管道 ACL、双方认人、随机数、帧格式、shell 启动与收场走的都是同一套代码。
/// </remarks>
[TestClass]
[TestCategory("ConPty")]
[SupportedOSPlatform(nameof(OSPlatform.Windows))]
[OSCondition(OperatingSystems.Windows)]
public class ElevatedTerminalSessionTests
{
    private static string HostPath =>
        ElevatedTerminalSupport.HostPath(AppContext.BaseDirectory)
        ?? throw new AssertInconclusiveException("no elevated host is published for this architecture");

    private static readonly CollectingLogger Log = new();

    private static Process? LaunchWithoutUac(ProcessStartInfo startInfo)
    {
        startInfo.CreateNoWindow = true;
        return Process.Start(startInfo);
    }

    private static Task<ElevatedTerminalSession> StartAsync(string shellId, string? cwd, int columns = 80, int rows = 25) =>
        ElevatedTerminalSession.StartAsync(HostPath, shellId, cwd, columns, rows, Log, LaunchWithoutUac, useRunAs: false);

    [TestMethod]
    public void HostIsPublishedNextToThePlugin()
    {
        Assert.IsTrue(File.Exists(HostPath), $"插件构建应把提权宿主发布到 {HostPath}。");
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task Elevated_Cmd_RunsInRequestedDirectory_EchoesInput_AndReportsExitCode()
    {
        string cwd = Directory.CreateTempSubdirectory("vela elevated ").FullName;
        try
        {
            await using ElevatedTerminalSession session = await StartAsync("cmd", cwd);
            Assert.IsGreaterThan(0, session.ShellProcessId);

            await session.WriteAsync("echo vela-854-[%CD%]\r"u8.ToArray());
            string output = await ReadUntilAsync(session, s => s.Contains($"vela-854-[{cwd}]", StringComparison.OrdinalIgnoreCase), TimeSpan.FromSeconds(20));
            Assert.Contains($"vela-854-[{cwd}]", output, StringComparison.OrdinalIgnoreCase,
                "命令应经管道写进宿主里的 cmd 执行,且 cmd 起在请求的目录(带空格的路径经命令行原样传到宿主)。");

            await session.WriteAsync("exit 7\r"u8.ToArray());
            Assert.IsTrue(await ReadToEofAsync(session, TimeSpan.FromSeconds(20)), "cmd 退出后读端应给出 EOF。");
            Assert.AreEqual(7, session.ExitCode, "宿主应把 shell 的退出码报回来。");
        }
        finally
        {
            Directory.Delete(cwd, recursive: true);
        }
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task Elevated_Resize_ReachesThePseudoConsoleInTheHost()
    {
        await using ElevatedTerminalSession session = await StartAsync("cmd", null);

        await session.ResizeAsync(117, 33);
        await session.WriteAsync("mode con\r"u8.ToArray());

        string output = await ReadUntilAsync(session, s => s.Contains("117"), TimeSpan.FromSeconds(20));
        Assert.Contains("117", output, "Resize 帧应送到宿主,并改掉它那边伪控制台的列数。");
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task Elevated_Dispose_TerminatesTheShellTree()
    {
        ElevatedTerminalSession session = await StartAsync("cmd", null);
        using var shell = Process.GetProcessById(session.ShellProcessId);

        await session.DisposeAsync();
        await session.DisposeAsync(); // 幂等

        using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await shell.WaitForExitAsync(wait.Token);
        Assert.IsTrue(shell.HasExited, "关标签(Terminate)后宿主应经 Job 终止 shell。");
        byte[] buffer = new byte[16];
        int n = await session.ReadAsync(buffer);
        Assert.AreEqual(0, n, "释放后读端应恒为 EOF。");
    }

    [TestMethod]
    public async Task Elevated_RejectsShellsOutsideTheWhitelist()
    {
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => StartAsync("wsl", null));
    }

    [TestMethod]
    public async Task Elevated_MissingHost_FailsBeforeLaunchingAnything()
    {
        bool launched = false;
        string empty = Directory.CreateTempSubdirectory("vela-nohost-").FullName;
        try
        {
            await Assert.ThrowsExactlyAsync<FileNotFoundException>(() => ElevatedTerminalSession.StartAsync(
                Path.Combine(empty, ElevatedPtyProtocol.HostExecutableName), "cmd", null, 80, 25, Log,
                _ => { launched = true; return null; }, useRunAs: false));
            Assert.IsFalse(launched);
        }
        finally
        {
            Directory.Delete(empty);
        }
    }

    /// <summary>UAC 上点「否」:ShellExecuteEx 报 ERROR_CANCELLED,转成专门的取消异常。</summary>
    [TestMethod]
    public async Task Elevated_DeclinedUac_SurfacesAsElevationCanceled()
    {
        await Assert.ThrowsExactlyAsync<ElevationCanceledException>(() => ElevatedTerminalSession.StartAsync(
            HostPath, "cmd", null, 80, 25, Log, _ => throw new System.ComponentModel.Win32Exception(1223)));
    }

    /// <summary>
    /// 宿主只认命令行里的那个父进程:管道服务端不是它,就不发 Hello、不启动 shell,直接以 PeerRejected(4)退出。
    /// 这是「同用户下别的程序抢先建同名管道、等着宿主来连」那条路被堵住的证据。
    /// </summary>
    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task Host_RefusesAPipeServerThatIsNotItsParent()
    {
        string pipeName = "vse-test" + Guid.NewGuid().ToString("N")[..12];
        await using var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        int notUs = Environment.ProcessId + 100_003; // 声称的父进程不是本进程

        using Process host = StartHostDirectly($"--shell cmd --pipe {pipeName} --parent {notUs} --nonce abc");
        await server.WaitForConnectionAsync().WaitAsync(TimeSpan.FromSeconds(20));
        using var exit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await host.WaitForExitAsync(exit.Token);

        Assert.AreEqual(4, host.ExitCode, "服务端进程与 --parent 不符时宿主应拒绝。");
        byte[] probe = new byte[1];
        Assert.AreEqual(0, await server.ReadAsync(probe), "宿主不应发出任何字节(没有 Hello)。");
    }

    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task Host_WithBadArguments_ExitsWithoutTouchingAnything()
    {
        using Process host = StartHostDirectly("--shell wsl --pipe x --parent 1 --nonce n");
        using var exit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await host.WaitForExitAsync(exit.Token);

        Assert.AreEqual(2, host.ExitCode);
    }

    /// <summary>
    /// 插件那一层:<see cref="ElevatedTerminal.ConnectAsync" /> 经同一个宿主连上 cmd,拿到的会话就是宿主终端标签用的那条。
    /// </summary>
    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task Terminal_ConnectAsync_OpensASessionThroughTheHost()
    {
        using var context = new TestPluginContext { PluginId = "velashell.elevated-terminal" };
        var terminal = new ElevatedTerminal(context, HostPath, LaunchWithoutUac, useRunAs: false);

        await using var session = await terminal.ConnectAsync(
            new() { Host = "cmd", Port = 1 }, new("xterm-256color", 80, 25));
        await session.WriteAsync("echo vela-plugin-ok\r"u8.ToArray());
        string output = await ReadUntilAsync(session, s => s.Contains("vela-plugin-ok\r\n", StringComparison.Ordinal), TimeSpan.FromSeconds(20));
        Assert.Contains("vela-plugin-ok", output);
    }

    /// <summary>契约(<c>ProtocolFeatures.Elevated</c>):UAC 被拒抛带说明的 <see cref="PluginSdk.Protocols.ProtocolConnectionException" />。</summary>
    [TestMethod]
    public async Task Terminal_DeclinedUac_SurfacesAsProtocolConnectionException()
    {
        using var context = new TestPluginContext { PluginId = "velashell.elevated-terminal" };
        context.HostInfo.Locale = "zh-Hans";
        var terminal = new ElevatedTerminal(context, HostPath, _ => throw new System.ComponentModel.Win32Exception(1223));

        var ex = await Assert.ThrowsExactlyAsync<PluginSdk.Protocols.ProtocolConnectionException>(() => terminal.ConnectAsync(
            new() { Host = "cmd", Port = 1 }, new("xterm-256color", 80, 25)));
        Assert.Contains("UAC", ex.Message);
        Assert.IsInstanceOfType<ElevationCanceledException>(ex.InnerException);
    }

    [TestMethod]
    public async Task Terminal_UnknownShell_FailsBeforeAnyUacPrompt()
    {
        bool launched = false;
        using var context = new TestPluginContext { PluginId = "velashell.elevated-terminal" };
        var terminal = new ElevatedTerminal(context, HostPath, _ => { launched = true; return null; });

        await Assert.ThrowsExactlyAsync<PluginSdk.Protocols.ProtocolConnectionException>(() => terminal.ConnectAsync(
            new() { Host = "bash", Port = 1 }, new("xterm-256color", 80, 25)));
        Assert.IsFalse(launched, "不在白名单里的 shell 不该走到 UAC。");
    }

    private static Process StartHostDirectly(string arguments) =>
        Process.Start(new ProcessStartInfo(HostPath, arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        }) ?? throw new InvalidOperationException("host did not start");

    private static async Task<string> ReadUntilAsync(PluginSdk.Protocols.IProtocolTerminalSession session, Func<string, bool> satisfied, TimeSpan timeout)
    {
        var collected = new StringBuilder();
        byte[] buffer = new byte[4096];
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            Task<int> read = session.ReadAsync(buffer).AsTask();
            using var timeoutCts = new CancellationTokenSource();
            var delay = Task.Delay(timeout - sw.Elapsed, timeoutCts.Token);
            Task winner = await Task.WhenAny(read, delay);
            await timeoutCts.CancelAsync();
            if (winner != read)
            {
                break;
            }
            int n = await read;
            if (n == 0)
            {
                break;
            }
            collected.Append(Encoding.UTF8.GetString(buffer, 0, n));
            if (satisfied(collected.ToString()))
            {
                break;
            }
        }
        return collected.ToString();
    }

    private static async Task<bool> ReadToEofAsync(ElevatedTerminalSession session, TimeSpan timeout)
    {
        byte[] buffer = new byte[4096];
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            Task<int> read = session.ReadAsync(buffer).AsTask();
            using var timeoutCts = new CancellationTokenSource();
            var delay = Task.Delay(timeout - sw.Elapsed, timeoutCts.Token);
            Task winner = await Task.WhenAny(read, delay);
            await timeoutCts.CancelAsync();
            if (winner != read)
            {
                return false;
            }
            if (await read == 0)
            {
                return true;
            }
        }
        return false;
    }
}
