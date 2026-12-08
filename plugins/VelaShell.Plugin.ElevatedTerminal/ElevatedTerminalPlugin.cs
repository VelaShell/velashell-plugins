using System.Runtime.Versioning;
using VelaShell.PluginSdk;
using VelaShell.PluginSdk.Protocols;

namespace VelaShell.Plugin.ElevatedTerminal;

/// <summary>
/// 管理员终端插件的入口(#854)。
/// <para>
/// 这项功能原来内置在 VelaShell 里,搬成插件是因为 Microsoft Store 不批准包清单里的 <c>allowElevation</c>
/// 受限能力:内置的提权宿主进了商店包,商店认证就过不去。插件从插件市场安装、不进商店包,
/// 便携版、exe 安装版与商店版用的是同一份。
/// </para>
/// <para>
/// 激活只做一件事:在 Windows 上、且企业策略没禁用、插件目录里有本机架构的提权宿主时,
/// 把协议注册成<b>提权终端协议</b>(<see cref="ProtocolFeatures.Elevated" />)。
/// 此后终端桥、VT 引擎、回滚、搜索、会话日志全部由宿主原样复用;宿主看到这一位,
/// 把标签当成管理员标签对待(盾牌、不进同步输入、插件与 AI 读写不到、布局还原不自动连)。
/// </para>
/// <para>
/// 只在 Windows 上注册(AGENTS.md 红线 7 要求写明):UAC、伪控制台与 PowerShell / CMD 都是 Windows 独有的,
/// Linux / macOS 上没有对应物 —— 那边要管理员权限的命令,用户在本地终端里用 <c>sudo</c>。
/// </para>
/// </summary>
[VelaPlugin]
public sealed class ElevatedTerminalPlugin : IVelaPlugin
{
    /// <summary>
    /// 标签页图标:lucide 的 shield,描边、视框 24。与宿主内置版管理员标签的盾牌是同一个字形,
    /// 用户在敲命令之前一眼认得出这是管理员标签(宿主另外还会按 <see cref="ProtocolFeatures.Elevated" /> 画警示色盾牌)。
    /// </summary>
    internal const string ShieldPath =
        "M20 13c0 5-3.5 7.5-7.66 8.95a1 1 0 0 1-.67-.01C7.5 20.5 4 18 4 13V6a1 1 0 0 1 1-1c2 0 4.5-1.2 6.24-2.72a1.17 1.17 0 0 1 1.52 0C14.51 3.81 17 5 19 5a1 1 0 0 1 1 1z";

    private IPluginContext? _context;
    private IProtocolTerminal? _terminal;
    private IDisposable? _registration;

    /// <inheritdoc />
    public Task ActivateAsync(IPluginContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
        ElevatedTerminalAvailability availability = ElevatedTerminalSupport.GetAvailability();
        if (availability != ElevatedTerminalAvailability.Available || !OperatingSystem.IsWindows())
        {
            context.Log.Info($"administrator terminal not registered: {availability}");
            return Task.CompletedTask;
        }
        _terminal = new ElevatedTerminal(context, ElevatedTerminalSupport.HostPath()!);
        _registration = context.Protocols.Register(BuildDescriptor(context), _terminal);
        // 语言切换后重注册:表单标签是插件自己的文案,宿主不会替我们翻。
        context.Events.LocaleChanged += OnLocaleChanged;
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task DeactivateAsync(CancellationToken cancellationToken)
    {
        // 不退订的话宿主的事件表一直握着本插件实例,可收集 ALC 就卸不掉这份程序集。
        if (_context is { } context)
        {
            context.Events.LocaleChanged -= OnLocaleChanged;
        }
        _registration?.Dispose();
        _registration = null;
        _terminal = null;
        _context = null;
        return Task.CompletedTask;
    }

    /// <summary>语言切换:按新语言重注册。命名方法而不是 lambda —— 停用时要能退订。</summary>
    private void OnLocaleChanged(string locale)
    {
        if (_context is not { } context || _terminal is not { } terminal)
        {
            return;
        }
        // **先注册后释放**(同 Telnet / S3 插件):先 Dispose 会触发注销事件,把用户正开着的
        // 管理员标签一起掐掉 —— 重开要再过一次 UAC,而这里只是换了个界面语言。
        IDisposable next = context.Protocols.Register(BuildDescriptor(context), terminal);
        _registration?.Dispose();
        _registration = next;
    }

    /// <summary>
    /// 协议描述:主机栏是 shell 下拉(只列装在可信位置的那几个),外加一个启动目录。
    /// 宿主按这份声明渲染连接表单,插件没有一行界面代码。
    /// </summary>
    internal static ProtocolDescriptor BuildDescriptor(IPluginContext context)
    {
        var loc = new Loc(context.Host.Locale);
        return new()
        {
            Id = context.PluginId,
            DisplayName = loc["Elevated_DisplayName"],
            Icon = PluginIcon.Stroked(ShieldPath),
            // DefaultPort 只是为了满足宿主「端口在合法区间」那条判定(NoEndpoint 收起了端口栏,值不会被用上)。
            DefaultPort = 1,
            // NoEndpoint:没有 host:port;NoCredentials:登录凭据由 UAC 自己问,一个字节都不经过 VelaShell;
            // Elevated:宿主把这种会话当管理员标签对待(见 ProtocolFeatures.Elevated 的契约)。
            Features = ProtocolFeatures.NoEndpoint | ProtocolFeatures.NoCredentials | ProtocolFeatures.Elevated,

            // ── 主机那一栏 = shell ────────────────────────────────────────
            // 不许手输:提权宿主只认白名单里的三个标识,手输别的值只会在 UAC 之后才失败。
            HostLabel = loc["Elevated_Shell"],
            HostPlaceholder = loc["Elevated_ShellPlaceholder"],
            HostKind = ProtocolSettingKind.Choice,
            HostAllowsCustomValue = false,
            HostChoices = ShellChoices(loc),

            Fields =
            [
                new()
                {
                    Key = ElevatedFields.WorkingDirectory,
                    Label = loc["Elevated_WorkingDirectory"],
                    Placeholder = "%USERPROFILE%",
                    Hint = loc["Elevated_WorkingDirectoryHint"],
                },
            ],
        };
    }

    /// <summary>
    /// shell 下拉:只列装在只有管理员写得了的位置里的那几个(装在用户目录的 Scoop 版 pwsh 不列,
    /// 那个文件普通权限的程序就能换掉,点一次 UAC 等于替它提了权)。
    /// </summary>
    private static IReadOnlyList<ProtocolSettingChoice> ShellChoices(Loc loc) =>
    [
        .. ElevatedTerminalSupport.ElevatableShellIds
            .Where(id => ElevatedTerminalSupport.ResolveTrustedShellPath(id) is not null)
            .Select(id => new ProtocolSettingChoice(id, loc[$"Elevated_Shell_{id}"])),
    ];
}
