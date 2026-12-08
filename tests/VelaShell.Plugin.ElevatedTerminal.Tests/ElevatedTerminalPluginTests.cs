using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using VelaShell.PluginSdk.Protocols;
using VelaShell.PluginSdk.Testing;

namespace VelaShell.Plugin.ElevatedTerminal.Tests;

/// <summary>插件激活、协议描述与启动目录解析(#854)。</summary>
[TestClass]
public class ElevatedTerminalPluginTests
{
    private static TestPluginContext NewContext(string locale = "zh-Hans")
    {
        var context = new TestPluginContext { PluginId = "velashell.elevated-terminal" };
        context.HostInfo.Locale = locale;
        return context;
    }

    /// <summary>
    /// 描述符的三个能力位缺一不可:没有 <c>Elevated</c>,宿主就把管理员标签当普通标签(同步输入、插件读写全放开)。
    /// </summary>
    [TestMethod]
    [SupportedOSPlatform(nameof(OSPlatform.Windows))]
    [OSCondition(OperatingSystems.Windows)]
    public async Task Activate_OnWindows_RegistersAnElevatedTerminalProtocol()
    {
        using TestPluginContext context = NewContext();
        var plugin = new ElevatedTerminalPlugin();

        await plugin.ActivateAsync(context, CancellationToken.None);

        ProtocolDescriptor descriptor = context.RecordingProtocols.GetDescriptor("velashell.elevated-terminal")
            ?? throw new AssertFailedException("Windows 上应注册管理员终端协议(测试输出目录里有提权宿主)。");
        Assert.IsNotNull(context.RecordingProtocols.GetTerminal("velashell.elevated-terminal"), "应注册成终端协议而不是文件协议。");
        Assert.IsTrue(descriptor.Features.HasFlag(ProtocolFeatures.Elevated), "必须声明 Elevated,宿主才会隔离这种标签。");
        Assert.IsTrue(descriptor.Features.HasFlag(ProtocolFeatures.NoEndpoint));
        Assert.IsTrue(descriptor.Features.HasFlag(ProtocolFeatures.NoCredentials), "凭据由 UAC 自己问,不经过 VelaShell。");
        Assert.AreEqual("管理员终端", descriptor.DisplayName);
        Assert.AreEqual(ProtocolSettingKind.Choice, descriptor.HostKind);
        Assert.IsFalse(descriptor.HostAllowsCustomValue, "宿主只认白名单,手输别的值只会在 UAC 之后才失败。");
        // cmd 在 System32 里,任何一台 Windows 都有。
        Assert.IsTrue(descriptor.HostChoices.Any(c => c.Value == "cmd"));
        Assert.IsTrue(descriptor.HostChoices.All(c => ElevatedTerminalSupport.ElevatableShellIds.Contains(c.Value)));

        await plugin.DeactivateAsync(CancellationToken.None);
        Assert.IsEmpty(context.RecordingProtocols.Registered, "停用应撤下注册。");
    }

    [TestMethod]
    [SupportedOSPlatform(nameof(OSPlatform.Windows))]
    [OSCondition(OperatingSystems.Windows)]
    public async Task LocaleChange_ReregistersWithTheNewLanguage()
    {
        using TestPluginContext context = NewContext("zh-Hans");
        var plugin = new ElevatedTerminalPlugin();
        await plugin.ActivateAsync(context, CancellationToken.None);

        context.HostInfo.Locale = "en";
        context.HostEvents.RaiseLocaleChanged("en");

        Assert.AreEqual("Administrator terminal", context.RecordingProtocols.GetDescriptor("velashell.elevated-terminal")?.DisplayName);
        Assert.HasCount(1, context.RecordingProtocols.Registered, "先注册后释放:换语言不该留下两条,也不该一条都不剩。");
        await plugin.DeactivateAsync(CancellationToken.None);
    }

    /// <summary>Linux / macOS 上没有 UAC 与 PowerShell / CMD:激活成功,但什么都不注册(连接配置页里不出现这个页签)。</summary>
    [TestMethod]
    [OSCondition(ConditionMode.Exclude, OperatingSystems.Windows)]
    public async Task Activate_OffWindows_RegistersNothing()
    {
        using TestPluginContext context = NewContext();
        var plugin = new ElevatedTerminalPlugin();

        await plugin.ActivateAsync(context, CancellationToken.None);

        Assert.IsEmpty(context.RecordingProtocols.Registered);
        Assert.AreEqual(ElevatedTerminalAvailability.NotWindows, ElevatedTerminalSupport.GetAvailability());
        await plugin.DeactivateAsync(CancellationToken.None);
    }

    [TestMethod]
    [SupportedOSPlatform(nameof(OSPlatform.Windows))]
    [OSCondition(OperatingSystems.Windows)]
    public void HostPath_PicksTheFolderOfTheMachineArchitecture()
    {
        string? path = ElevatedTerminalSupport.HostPath(@"C:\plugins\velashell-elevated-terminal");
        string expected = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "arm64" : "x64";
        Assert.AreEqual(Path.Combine(@"C:\plugins\velashell-elevated-terminal", "host", expected, "VelaShell.ElevatedTerminal.Host.exe"), path);
    }

    [TestMethod]
    public void WorkingDirectory_ExpandsHomeAndEnvironment_AndDropsWhatDoesNotExist()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string temp = Directory.CreateTempSubdirectory("vela-cwd-").FullName;
        try
        {
            Assert.IsNull(ElevatedTerminalSupport.ResolveWorkingDirectory(null));
            Assert.IsNull(ElevatedTerminalSupport.ResolveWorkingDirectory("   "));
            Assert.AreEqual(Path.TrimEndingDirectorySeparator(home), ElevatedTerminalSupport.ResolveWorkingDirectory("~"));
            Assert.AreEqual(Path.TrimEndingDirectorySeparator(Path.GetFullPath(temp)), ElevatedTerminalSupport.ResolveWorkingDirectory(temp + Path.DirectorySeparatorChar));
            Assert.IsNull(ElevatedTerminalSupport.ResolveWorkingDirectory(Path.Combine(temp, "missing")), "不存在的目录交给宿主落回主目录。");
            Assert.IsNull(ElevatedTerminalSupport.ResolveWorkingDirectory("relative/dir"), "相对路径不知道相对谁,不要。");

            Environment.SetEnvironmentVariable("VELA_CWD_TEST", temp);
            string withVariable = OperatingSystem.IsWindows() ? "%VELA_CWD_TEST%" : temp;
            Assert.AreEqual(Path.TrimEndingDirectorySeparator(Path.GetFullPath(temp)), ElevatedTerminalSupport.ResolveWorkingDirectory(withVariable));
        }
        finally
        {
            Environment.SetEnvironmentVariable("VELA_CWD_TEST", null);
            Directory.Delete(temp);
        }
    }
}
