using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace VelaShell.ElevatedTerminal;

/// <summary>
/// 命名管道两端互相认人:取对端进程 Id(#854)。
/// </summary>
/// <remarks>
/// 编进插件与提权宿主两个程序集,只许用 BCL。
/// 管道名与随机数只保证「唯一」,不保证「是谁」—— 同一用户下的任何进程都能抢先连上同名管道、
/// 或者抢先建一个同名管道等宿主来连。所以两端都要按内核给的对端进程 Id 再认一遍:
/// 插件认「连上来的就是我刚用 UAC 拉起的那个宿主」,宿主认「管道那头就是拉起我的那个进程」
/// (命令行里的 <c>--parent</c>,也就是用户在 UAC 上同意的那一次)。
/// </remarks>
[SupportedOSPlatform(nameof(OSPlatform.Windows))]
internal static partial class PipePeer
{
    /// <summary>管道服务端:连上来的客户端进程 Id;取不到时为 null。</summary>
    public static int? GetClientProcessId(PipeStream pipe)
    {
        ArgumentNullException.ThrowIfNull(pipe);
        return GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint pid) ? (int)pid : null;
    }

    /// <summary>管道客户端:管道服务端进程 Id;取不到时为 null。</summary>
    public static int? GetServerProcessId(PipeStream pipe)
    {
        ArgumentNullException.ThrowIfNull(pipe);
        return GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint pid) ? (int)pid : null;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNamedPipeClientProcessId(SafeHandle pipe, out uint clientProcessId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNamedPipeServerProcessId(SafeHandle pipe, out uint serverProcessId);
}
