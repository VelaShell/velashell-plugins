# VelaShell 管理员终端插件

以管理员身份打开本地 PowerShell 7 / Windows PowerShell / CMD(仅 Windows,#854)。
以 SDK 的**终端协议能力**(`IProtocolTerminal`)接入宿主,并声明 `ProtocolFeatures.Elevated`:
用它建的会话打开的是普通终端标签,VT 引擎、回滚、搜索、会话日志都是宿主的既有实现;
宿主看到 `Elevated` 这一位,把标签当成管理员标签对待(见下文「隔离」)。

| | |
| --- | --- |
| id | `velashell.elevated-terminal` |
| 装载模式 | 进程内(协议能力的硬性要求) |
| 激活时机 | `onStartup`;只在 Windows、策略没禁用、插件目录里有本机架构的提权宿主时注册协议 |
| 依赖 | 无(命名管道 + SDK);提权宿主只用 BCL |
| 标签页图标 | lucide `shield`(`ProtocolDescriptor.Icon`,描边、视框 24) |
| 最低 SDK | 2.2.3(引入 `ProtocolFeatures.Elevated` 的那一版,`plugin.json` 的 `minSdkVersion`) |

## 为什么是插件

这项功能原来内置在 VelaShell 宿主里(`src/VelaShell.ElevatedPty`)。打包进 MSIX 时,包清单必须声明受限能力
`allowElevation` 才能经 runas 拉起包里的提权宿主,而微软的能力声明文档写明:提交商店的应用声明这一项,
多数情况下不会被批准 —— 商店认证就卡在这里。于是商店版先去掉了它(宿主仓库 `plan.md` §405),
功能本身搬成插件,不进商店包;便携版、exe 安装版与商店版装的是同一份。

**分发:只在 GitHub Release 上,不进插件市场。** 包里带着提权宿主 `host/<架构>/VelaShell.ElevatedTerminal.Host.exe`,
而插件市场的静态检测对包内 `.exe` 一律拒收(`CONTENT_BLOCKED_TYPE`,可信发布也照样过这道检测)。所以发布流水线
不把它推进商店(`release.yml` 的 `MARKET_EXCLUDED_PLUGINS`),用户从
[Releases](https://github.com/VelaShell/velashell-plugins/releases) 下载已签名的
`velashell.elevated-terminal-<版本>.vpx`,在插件管理器里手工安装,用 `SHA256SUMS.txt` 核对。

**还没验证的一点**:商店版的 VelaShell 不声明 `allowElevation`,它的进程(插件在其中运行)能不能用 runas
拉起**包外**的这个 exe。要在开了开发者模式的机器上把商店包以松散布局注册、装上本插件实测。
不行的话插件在商店版上照样注册协议,但连接会失败,失败原因画在标签里。

## 用法

1. 新建连接,协议选「管理员终端」。
2. Shell 下拉只列装在只有管理员写得了的位置里的那几个(`System32`、`Program Files`、商店版 PowerShell 受保护的
   `WindowsApps` 包目录);装在用户目录的 Scoop 版 pwsh 不列 —— 那个文件普通权限的程序就能换掉,
   点一次 UAC 等于替它提了权。
3. 启动目录可空(用户主目录),可填绝对路径、`~`、`~/子目录` 或 `%USERPROFILE%\Desktop` 这类环境变量。
4. 打开这条连接时弹 UAC,发起方写的是「VelaShell Elevated Terminal Host」。点「否」标签里画失败覆盖层,按 Enter 再弹一次。

## 进程模型

```
VelaShell.exe(普通权限)                      VelaShell.ElevatedTerminal.Host.exe(管理员)
 └─ 本插件(进程内) ── 命名管道(帧协议) ──▶   伪控制台 ─▶ pwsh / powershell / cmd
        │                                         ▲
        └── ShellExecuteEx(runas) ── UAC ─────────┘
```

Windows 上提权只有 `ShellExecuteEx(runas)` 一条路,它不收 `STARTUPINFOEX`,伪控制台与句柄都传不过去。
所以伪控制台与 shell 都建在已经提权的那个进程里,插件只搬字节。一个标签一个宿主、一次 UAC,没有常驻的提权进程;
关标签发 `Terminate`,VelaShell 退出或崩溃时宿主读到断管自己收场,两条都经 Job Object 带走整棵进程树。

### 提权宿主随插件分发

插件是 RID 无关的类库,宿主却得能自己跑起来。插件构建时把 `src/VelaShell.ElevatedTerminal.Host`
按 `win-x64` / `win-arm64` 各发布一份**单文件、自包含、裁剪、压缩**的 exe,放进输出目录的 `host/<架构>/`
(约 12 MB / 13 MB),`PackVpx` 与 `GetVelaPluginPayload` 按 `$(TargetDir)**\*` 一并收进包。
CI 与 Release 都有一步核对两个架构的宿主都在包里。

- **为什么自包含**:VelaShell 本身自包含发布,用户机器上通常没有 .NET 运行时;UAC 拉起的进程拿到的是新建的环境,
  也没法用 `DOTNET_ROOT` 借宿主目录里那一份。
- **为什么不是 NativeAOT**:AOT 要 MSVC 工具链(arm64 还要交叉工具),贡献者机器上不一定有。AOT 能把每份压到几 MB,
  以后 CI 稳定有工具链时可以换。
- Debug 构建只发本机架构;非 Windows 上不发布(宿主是 Windows 程序)。

## 两边怎么认人

- **管道由插件建、宿主来连**:完整性级别「不许往上写」—— 普通权限的进程打不开管理员进程建的对象,反过来可以。
  ACL:当前用户全权;`BUILTIN\Administrators` 读写(标准用户输入另一个管理员的凭据提权时,宿主以那个管理员身份运行);
  拒绝网络登录。只此一个实例,且必须是第一个实例(`FirstPipeInstance`)。
- **插件**:`GetNamedPipeClientProcessId` 必须等于自己 runas 拉起的那个 PID;Hello 里的随机数用 `FixedTimeEquals` 比对。
- **宿主**:`GetNamedPipeServerProcessId` 必须等于命令行里的 `--parent`。
  宿主内置版另外要求父进程映像与宿主同目录;插件版做不到(宿主在插件目录,VelaShell 在安装目录),也不需要:
  抢注管道名的一方过不了 `FirstPipeInstance`,冒充父进程又得先让用户点一次 UAC。
- **shell 只认白名单与可信路径**:`--shell` 只能是 `pwsh` / `powershell` / `cmd`,不接受任意命令行;
  可执行文件不看 PATH、`ComSpec`(`HKCU\Environment` 普通权限就能改)。
- **握手之后才起 shell**:Accept 之前什么都不执行,核验失败直接以退出码 4 退出,一个字节也不发。

## 隔离(宿主按 `ProtocolFeatures.Elevated` 做)

- 不进同步输入频道:否则在任何一个普通标签里敲的字都会被转发进管理员 shell。
- 其它插件与 AI 助手经 `ITerminalApi` 读不到、也写不进;命令块右键菜单不列插件动作。
- 布局还原、打开布局模板时不自动连接:标签停在「需要授权」,按 Enter 或点「重新连接」才弹 UAC。
- 标签头显示盾牌。

老宿主不认识这一位,不会做这些隔离,所以 `plugin.json` 的 `minSdkVersion` 必须是引入它的那一版。

## 剩下的风险

与 Windows `sudo` 的 inline 模式同级:同一用户下能注入 VelaShell 进程(或替换插件目录里的文件)的恶意程序,
可以借这个管理员 shell 执行命令。插件目录在用户目录下,普通权限可写 —— 但能写那里的程序,本来也能弹它自己的 UAC。
企业可以用策略整体禁用:`HKLM\SOFTWARE\Policies\VelaShell`(或 `HKCU\…`)下 DWORD `DisableElevatedLocalShell=1`,
与宿主内置版同一个键,已经下发过的机器换成插件后照样生效。

## 文件

| 文件 | 职责 |
| --- | --- |
| `ElevatedTerminalPlugin.cs` | 入口:按可用性注册协议、换语言重注册 |
| `ElevatedTerminal.cs` | `IProtocolTerminal`:校验 shell 与宿主,调起会话,把 UAC 被拒翻成 `ProtocolConnectionException` |
| `ElevatedTerminalSession.cs` | `IProtocolTerminalSession`:建管道、runas、握手、帧收发、收场 |
| `ElevatedTerminalSupport.cs` | 可用性、策略、宿主路径、启动目录展开 |
| `Loc.cs` | 中英文案 |
| `../../src/VelaShell.ElevatedTerminal.Host/` | 提权宿主;`Shared/` 下的帧协议、参数、对端认人、可信 shell 路径经 `Compile Include` 链接进本插件 |
