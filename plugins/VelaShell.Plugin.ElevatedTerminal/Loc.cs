namespace VelaShell.Plugin.ElevatedTerminal;

/// <summary>
/// 插件自带的文案表(同 Telnet / 串口插件:宿主不替一个自己不认识的协议背词典)。
/// 只带英文与简体中文两套,其余语言回落英文。
/// </summary>
/// <param name="locale">宿主当前语言(如 <c>zh-Hans</c>、<c>en</c>)。</param>
internal sealed class Loc(string locale)
{
    private readonly bool _chinese = locale.StartsWith("zh", StringComparison.OrdinalIgnoreCase);

    /// <summary>取一条文案;未收录的键原样返回(方便一眼看出漏了哪条)。</summary>
    /// <param name="key">文案键。</param>
    /// <returns>文案。</returns>
    public string this[string key] =>
        (_chinese ? Chinese : English).TryGetValue(key, out string? value) ? value : key;

    /// <summary>取一条带占位符的文案。</summary>
    /// <param name="key">文案键。</param>
    /// <param name="args">占位符实参。</param>
    /// <returns>文案。</returns>
    public string Format(string key, params object?[] args) =>
        string.Format(System.Globalization.CultureInfo.CurrentCulture, this[key], args);

    private static readonly Dictionary<string, string> English = new(StringComparer.Ordinal)
    {
        ["Elevated_DisplayName"] = "Administrator terminal",
        ["Elevated_Shell"] = "Shell",
        ["Elevated_ShellPlaceholder"] = "Choose a shell",
        ["Elevated_Shell_pwsh"] = "PowerShell 7",
        ["Elevated_Shell_powershell"] = "Windows PowerShell",
        ["Elevated_Shell_cmd"] = "Command Prompt",
        ["Elevated_WorkingDirectory"] = "Startup directory",
        ["Elevated_WorkingDirectoryHint"] = "Leave empty to start in your home folder. Absolute paths, ~ and environment variables such as %USERPROFILE%\\Desktop work; a folder that does not exist falls back to the home folder.",
        ["Elevated_UacDeclined"] = "Administrator approval was declined in the UAC prompt. Press Enter or click Reconnect to ask again.",
        ["Elevated_ShellNotTrusted"] = "{0} is not installed in a location only administrators can write to (System32, Program Files, or the protected WindowsApps folder of the Store PowerShell), so it cannot run as administrator.",
        ["Elevated_UnknownShell"] = "Unknown shell \"{0}\". Edit this connection and pick PowerShell 7, Windows PowerShell or Command Prompt.",
        ["Elevated_HostMissing"] = "The elevated terminal host ({0}) is missing from the plugin folder. Reinstall the Administrator Terminal plugin.",
        ["Elevated_StartFailed"] = "Could not start the administrator terminal: {0}",
    };

    private static readonly Dictionary<string, string> Chinese = new(StringComparer.Ordinal)
    {
        ["Elevated_DisplayName"] = "管理员终端",
        ["Elevated_Shell"] = "Shell",
        ["Elevated_ShellPlaceholder"] = "选择一个 shell",
        ["Elevated_Shell_pwsh"] = "PowerShell 7",
        ["Elevated_Shell_powershell"] = "Windows PowerShell",
        ["Elevated_Shell_cmd"] = "命令提示符",
        ["Elevated_WorkingDirectory"] = "启动目录",
        ["Elevated_WorkingDirectoryHint"] = "留空从用户主目录启动。可填绝对路径、~ 或 %USERPROFILE%\\Desktop 这类环境变量;目录不存在时回退主目录。",
        ["Elevated_UacDeclined"] = "UAC 上拒绝了管理员授权。按 Enter 或点「重新连接」再弹一次。",
        ["Elevated_ShellNotTrusted"] = "{0} 没有装在只有管理员写得了的位置(System32、Program Files,或商店版 PowerShell 受保护的 WindowsApps 包目录),不能以管理员身份运行。",
        ["Elevated_UnknownShell"] = "不认识的 shell「{0}」。编辑这条连接,改选 PowerShell 7、Windows PowerShell 或命令提示符。",
        ["Elevated_HostMissing"] = "插件目录里缺少提权宿主({0})。请重新安装管理员终端插件。",
        ["Elevated_StartFailed"] = "管理员终端没能启动:{0}",
    };
}
