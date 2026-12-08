using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using Microsoft.Win32;
using VelaShell.ElevatedTerminal;

namespace VelaShell.Plugin.ElevatedTerminal;

/// <summary>管理员终端此刻能不能用、为什么不能用(#854)。</summary>
internal enum ElevatedTerminalAvailability
{
    /// <summary>可以用:注册协议。</summary>
    Available,

    /// <summary>不是 Windows:UAC、伪控制台、PowerShell / CMD 都是 Windows 独有的。</summary>
    NotWindows,

    /// <summary>组策略 / 注册表策略禁用了这项功能(企业环境)。</summary>
    DisabledByPolicy,

    /// <summary>插件目录里没有本机架构的提权宿主(残缺的安装、被安全软件删了,或者是 x86 这种没有发布的架构)。</summary>
    HostMissing,
}

/// <summary>
/// 管理员终端的可用性、企业策略开关与提权宿主的位置(#854)。
/// </summary>
/// <remarks>
/// 策略沿用 VelaShell 宿主内置版的键:<c>HKLM\SOFTWARE\Policies\VelaShell</c>(或用户级的
/// <c>HKCU\SOFTWARE\Policies\VelaShell</c>)下的 DWORD <see cref="PolicyValueName" />,非 0 即禁用。
/// <c>Policies</c> 这一支只有管理员写得了(用户级的也一样),普通用户和普通权限的程序都改不回来 ——
/// 这正是企业管理员要的。已经下发过这条策略的机器,换成插件后照样生效。
/// </remarks>
internal static class ElevatedTerminalSupport
{
    /// <summary>策略所在的注册表路径(相对 HKLM / HKCU)。</summary>
    public const string PolicyKeyPath = @"SOFTWARE\Policies\VelaShell";

    /// <summary>策略值名:DWORD,非 0 = 禁用管理员终端。</summary>
    public const string PolicyValueName = "DisableElevatedLocalShell";

    /// <summary>能以管理员身份运行的 shell 标识(与提权宿主的白名单是同一份)。</summary>
    public static IReadOnlyList<string> ElevatableShellIds => ElevatedPtyProtocol.AllowedShellIds;

    /// <summary>
    /// 本插件程序集所在的目录(插件根目录)。<see cref="AppContext.BaseDirectory" /> 是 VelaShell 的安装目录,不是这里。
    /// </summary>
    public static string PluginDirectory =>
        Path.GetDirectoryName(typeof(ElevatedTerminalSupport).Assembly.Location) ?? AppContext.BaseDirectory;

    /// <summary>
    /// 本机架构的提权宿主路径:<c>&lt;插件目录&gt;\host\&lt;x64|arm64&gt;\VelaShell.ElevatedTerminal.Host.exe</c>。
    /// 没有为本机架构发布宿主时为 null。
    /// </summary>
    /// <param name="pluginDirectory">插件根目录;null = <see cref="PluginDirectory" />。</param>
    /// <returns>宿主的绝对路径,或 null。</returns>
    public static string? HostPath(string? pluginDirectory = null)
    {
        string? arch = RuntimeInformation.OSArchitecture switch
        {
            Architecture.X64 => "x64",
            Architecture.Arm64 => "arm64",
            _ => null,
        };
        return arch is null
            ? null
            : Path.Combine(pluginDirectory ?? PluginDirectory, "host", arch, ElevatedPtyProtocol.HostExecutableName);
    }

    /// <summary>
    /// 在只有管理员写得了的位置(System32、Program Files、受保护的 WindowsApps 包目录)里找 shell 的可执行文件;找不到为 null。
    /// 与提权宿主用的是同一个函数,插件据此决定 shell 下拉里列哪几项。
    /// </summary>
    /// <param name="shellId">shell 标识。</param>
    /// <returns>可执行文件的绝对路径,或 null。</returns>
    public static string? ResolveTrustedShellPath(string shellId) =>
        OperatingSystem.IsWindows() ? ElevatedPtyProtocol.ResolveTrustedShellPath(shellId) : null;

    /// <summary>此刻的可用性。每次调用都现查(只读一个文件存在性与两处注册表,足够便宜)。</summary>
    /// <remarks>
    /// 与宿主内置版不同,VelaShell 本身已经以管理员身份运行时<b>照样可用</b>:那时 runas 不再弹 UAC,
    /// 开出来的就是管理员 shell,与用户存下的这条连接的意思一致。内置版藏起入口是因为普通本地终端已经是管理员了,
    /// 两套入口重复;插件的入口是用户自己存的连接,藏起来反而像是坏了。
    /// </remarks>
    public static ElevatedTerminalAvailability GetAvailability()
    {
        if (!OperatingSystem.IsWindows())
        {
            return ElevatedTerminalAvailability.NotWindows;
        }
        if (IsDisabledByPolicy())
        {
            return ElevatedTerminalAvailability.DisabledByPolicy;
        }
        return HostPath() is { } host && File.Exists(host)
            ? ElevatedTerminalAvailability.Available
            : ElevatedTerminalAvailability.HostMissing;
    }

    /// <summary>机器级或用户级策略是否禁用了这项功能。读不到(没有这个键)= 没禁用。</summary>
    [SupportedOSPlatform("windows")]
    public static bool IsDisabledByPolicy() =>
        ReadPolicy(Registry.LocalMachine) || ReadPolicy(Registry.CurrentUser);

    /// <summary>
    /// 本进程是否已经拿着完整的管理员令牌(只用于日志:看一眼就知道 UAC 为什么没弹)。
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static bool IsCurrentProcessElevated()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// 把用户填的启动目录展开成绝对路径:<c>~</c>、<c>~/子目录</c>、<c>%环境变量%</c>。
    /// 留空、展开后不是绝对路径或目录不存在时返回 null(提权宿主随即落到主目录)。
    /// </summary>
    /// <param name="value">用户填的值。</param>
    /// <returns>存在的绝对目录,或 null。</returns>
    public static string? ResolveWorkingDirectory(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }
        string expanded = Environment.ExpandEnvironmentVariables(value.Trim());
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (expanded == "~")
        {
            expanded = home;
        }
        else if (expanded.StartsWith("~/", StringComparison.Ordinal) || expanded.StartsWith(@"~\", StringComparison.Ordinal))
        {
            expanded = Path.Combine(home, expanded[2..]);
        }
        try
        {
            return Path.IsPathFullyQualified(expanded) && Directory.Exists(expanded)
                ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(expanded))
                : null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    [SupportedOSPlatform("windows")]
    private static bool ReadPolicy(RegistryKey hive)
    {
        try
        {
            using RegistryKey? key = hive.OpenSubKey(PolicyKeyPath);
            return key?.GetValue(PolicyValueName) is int value && value != 0;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }
}
