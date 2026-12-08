using System.Diagnostics;
using System.Runtime.Versioning;
using VelaShell.PluginSdk;
using VelaShell.PluginSdk.Protocols;

namespace VelaShell.Plugin.ElevatedTerminal;

/// <summary>连接表单里本插件的字段键。存进用户的连接配置,发布后不可改名。</summary>
internal static class ElevatedFields
{
    /// <summary>启动目录(可空)。</summary>
    public const string WorkingDirectory = "cwd";
}

/// <summary>
/// 管理员终端协议:一条「连接」就是一个经 UAC 提权的本地 shell。连接配置的主机栏装的是 shell 标识
/// (<c>pwsh</c> / <c>powershell</c> / <c>cmd</c>),与串口插件把主机栏换成设备名同一个做法。
/// </summary>
/// <param name="context">插件上下文(日志、界面语言)。</param>
/// <param name="hostPath">提权宿主的绝对路径。</param>
/// <param name="launcher">启动方式;null = 生产路径。测试里换成不弹 UAC 的普通启动。</param>
/// <param name="useRunAs">是否用 runas 动词弹 UAC;测试里为 false。</param>
[SupportedOSPlatform("windows")]
internal sealed class ElevatedTerminal(
    IPluginContext context,
    string hostPath,
    Func<ProcessStartInfo, Process?>? launcher = null,
    bool useRunAs = true) : IProtocolTerminal
{
    /// <inheritdoc />
    public async Task<IProtocolTerminalSession> ConnectAsync(
        ProtocolConnectRequest request,
        ProtocolTerminalOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var loc = new Loc(context.Host.Locale);
        string shellId = request.Host.Trim();
        if (!ElevatedTerminalSupport.ElevatableShellIds.Contains(shellId))
        {
            throw new ProtocolConnectionException(loc.Format("Elevated_UnknownShell", shellId));
        }
        // 先在本进程里查一遍,好在 UAC 弹出来之前就说清楚(宿主里还会再查一遍,以它为准)。
        if (ElevatedTerminalSupport.ResolveTrustedShellPath(shellId) is null)
        {
            throw new ProtocolConnectionException(loc.Format("Elevated_ShellNotTrusted", loc[$"Elevated_Shell_{shellId}"]));
        }
        if (!File.Exists(hostPath))
        {
            throw new ProtocolConnectionException(loc.Format("Elevated_HostMissing", hostPath));
        }
        if (ElevatedTerminalSupport.IsCurrentProcessElevated())
        {
            context.Log.Info($"elevated {shellId}: VelaShell already runs as administrator, UAC will not prompt");
        }

        string? workingDirectory = ElevatedTerminalSupport.ResolveWorkingDirectory(
            request.GetString(ElevatedFields.WorkingDirectory));
        try
        {
            return await ElevatedTerminalSession.StartAsync(
                hostPath, shellId, workingDirectory, options.Columns, options.Rows, context.Log,
                launcher, useRunAs, cancellationToken).ConfigureAwait(false);
        }
        catch (ElevationCanceledException ex)
        {
            // 契约:UAC 被拒抛 ProtocolConnectionException,宿主画失败覆盖层,用户按 Enter 可以再试。
            throw new ProtocolConnectionException(loc["Elevated_UacDeclined"], ex);
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            context.Log.Warn($"elevated {shellId}: start failed", ex);
            throw new ProtocolConnectionException(loc.Format("Elevated_StartFailed", ex.Message), ex);
        }
    }
}
