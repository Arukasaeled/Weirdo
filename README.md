<p align="center">
  <img src="web/public/branding/weirdo-logo.png" width="112" alt="Weirdo logo">
</p>

# Weirdo

面向 Windows 的 Agent 客户端。先描述任务，再按需关联目录、文件、网页或当前控件。原生 CLI 会话在后台运行，随时可以切回工作台。

任务首页、快速任务和对象引用自 v0.3.0 起提供。

[下载 Windows 安装包](https://github.com/Arukasaeled/Weirdo/releases/latest) · [更新记录](CHANGELOG.md) · [验证记录](VALIDATION.md) · [性能测量](PERFORMANCE.md)

## 日常使用

- **项目管理**支持固定、最近打开、搜索和粘贴目录路径。目录校验完成后立即显示工作区，Git 与运行环境信息在后台加载。
- **原生终端**通过 Windows ConPTY 直接运行 Claude Code、Codex、Gemini CLI、PowerShell 和自定义命令，保留各 CLI 的原生界面、工具与权限流程。
- **并行会话**支持垂直会话列表、独立 Tab、水平和垂直分屏、拖拽、重命名及后台运行。
- **文件树**记住各项目的展开、选择和滚动位置。支持键盘导航、复制路径和向当前终端插入引用后的路径。
- **桌面能力**包括深浅主题、集成标题栏、系统托盘、原生通知、全局快捷键和独立 Agent 活动监视器。
- **环境与状态**显示实际 Git 分支、变更文件、增删行、工作目录及 Node.js/Python 信息，支持自定义 Agent 环境变量和原生 Session ID 恢复。

## 安装

从 [v0.3.0 Release](https://github.com/Arukasaeled/Weirdo/releases/tag/v0.3.0) 下载 `Weirdo-0.3.0-win-x64-setup.exe`，运行后安装到当前用户的 `%LOCALAPPDATA%\Programs\Weirdo`。

支持 Windows 10/11 x64。安装程序会检测系统 WebView2 Runtime，并在缺失时下载。运行 Weirdo 无需另外安装 .NET、Node.js 或 Rust。各 Agent 官方 CLI 需要预先安装并完成自己的登录或端点配置。

安装包约 **4.94 MiB**，尚未签名。Release 同时提供 `SHA256SUMS.txt`，可使用 PowerShell 核对下载文件。

```powershell
Get-FileHash .\Weirdo-0.3.0-win-x64-setup.exe -Algorithm SHA256
```

仓库和 Release 均为私有，下载时需要登录拥有访问权限的 GitHub 账号。

## 开始工作

1. 在首页输入任务，或按 **Ctrl + Alt + Space** 呼出快速任务。选择 Claude Code、Codex 或 Gemini CLI，按 Enter 发送，Shift + Enter 换行。需要 PowerShell 和自定义命令时，从工作台启动。
2. 默认使用独立的临时空间。文件保留在 `%LOCALAPPDATA%\WeirdoTasks\<id>`，方便之后继续使用。也可以点击“临时空间”选择已有项目。启动耗时只计算提交到本机进程创建的时间。
3. 在“最近会话”点击任务进入终端。通过会话菜单的“交给其他 Agent”复用任务描述、工作目录和可用引用，补充进度后再发出。原会话保留，终端历史不会自动转发。
4. 选择“查看成果”检查本次会话启动后修改的文件。列表可能包含其他程序的改动。按文件类型查看文本、Git HEAD 对比、简单 CSV 图表或已有的 JUnit 和 TRX 报告。检查过程不会运行项目脚本。

托盘的“关闭界面，保留终端”只退出界面。“停止全部终端并退出”会结束任务。系统重启或后台服务退出后，Shell 需要重新启动，Agent 对话可通过保存的原生 Session ID 恢复。

## 对象引用与 MCP

- 在其他应用按全局快捷键时，Weirdo 尝试通过 Windows UI Automation 获取当前焦点控件。候选对象需要预览并附加后才会随任务发送。部分按钮等控件支持局部截图预览，须另外勾选才能通过 MCP 查询。
- “引用”支持选择文件、粘贴编辑器的 `文件路径:行号:列号`，或指定本机浏览器已启用的 CDP 端口。编辑器位置仅在本地 Source Map 精确命中时映射到源码，传递位置时排除 `sourcesContent`。网页引用使用选区或焦点节点的 DOM 和可访问性属性，源码位置依赖页面提供的标记。
- 任务启动参数包含正文和引用摘要。避免在其中填写密钥。要按需查询更多属性，在“会话操作 → 查看对象引用 → MCP 接入配置”复制该引用的 stdio 配置，自行添加到所用客户端。Weirdo 不会自动改写 CLI 配置。
- 只读工具 `weirdo_context` 读取已保存的对象。文件和网页可在引用详情刷新。传入 `since` 为上一版本号时返回变化字段，落后多个版本时返回完整快照。局部截图另需 `includeImage: true`。
- Broker 为当前 Windows 用户加密保存任务和引用。最多保留按启动时间排序的 32 个已退出会话，运行中的会话不占名额。最后一个关联会话被关闭或淘汰时移除引用。也可以手动撤销共享引用，已发送给 Agent 的内容无法撤回。

## Agent 配置

在“设置 → Agent”中编辑命令、模型、环境变量与恢复参数。支持 Magpie、自定义 API Endpoint 和任意模型 ID。显式环境变量通过 Windows DPAPI 加密保存，并传给对应子进程。

Claude 的当前会话可使用原生 `/model` 切换模型。“读取网关模型”会读取已保存端点返回的模型 ID，并可同步 Weirdo 管理的 Claude 原生菜单。实际模型权限和调用结果由 CLI 与网关决定。

原生 EXE 参数直接传给 Windows。需要管道或重定向时，显式使用 PowerShell 的 `-Command` 或 cmd 的 `/c`。内置 Codex 使用 `--no-daemon`，需要支持该参数的 CLI 版本。

## 快捷键

| 快捷键 | 操作 |
| --- | --- |
| Ctrl Alt Space | 显示或隐藏快速任务，Esc 收起浮窗 |
| Ctrl Alt W | 显示或隐藏主窗口 |
| Ctrl Alt Shift W | 打开 Agent 活动监视器 |
| Ctrl P | 搜索项目、会话和 Agent |
| Ctrl Shift O | 打开项目选择器 |
| Ctrl Shift T | 新终端 |
| Ctrl Shift D / Ctrl Alt D | 向右 / 向下分屏 |
| Ctrl Shift E | 最大化当前分屏 |
| Ctrl Shift W | 关闭当前终端 |
| Ctrl Shift C / Ctrl Shift V | 复制 / 粘贴 |
| Ctrl F | 搜索终端内容 |

## 技术与构建

桌面宿主使用 **Tauri 2 / Rust + 系统 WebView2**，前端使用 TypeScript 和 xterm.js。独立的 **C# NativeAOT** 后台服务管理 ConPTY 与子进程，界面重新打开时可以连接原有终端。

构建需要 Node.js 22+、.NET SDK 10、Rust MSVC 工具链、Microsoft C++ Build Tools、Windows SDK 和 PowerShell 7。

```powershell
git clone https://github.com/Arukasaeled/Weirdo.git
cd Weirdo
pwsh -File scripts/build.ps1
```

脚本构建前端、运行检查、编译原生后台和 Tauri 宿主，并生成 NSIS EXE 安装包。产物位于 `dist/`。

| 目录 | 内容 |
| --- | --- |
| `src-tauri/` | Rust 桌面宿主、窗口、托盘与 IPC |
| `src/Weirdo.Broker/` | 独立终端服务、更新与资源采样 |
| `src/Weirdo.Core/` | ConPTY、Agent、配置、Git 与原生会话 |
| `web/` | TypeScript 与 xterm.js 界面 |
| `tests/` | ConPTY、服务与后台集成检查 |
| `scripts/` | 构建、诊断及性能测量 |

0.3.0 已完成前端 9 项、ConPTY 13 项、服务层 111 项及 NativeAOT Broker 38 项检查。测量条件和验证范围见 [VALIDATION.md](VALIDATION.md) 与 [PERFORMANCE.md](PERFORMANCE.md)。

## 数据与更新

配置保存在 `%LOCALAPPDATA%\Weirdo`。版本化 JSON 使用原子写入、备份和损坏恢复。首次迁移会复制先前版本的数据，保留原生会话的工作目录与历史。

设置中可配置可信 HTTPS 或本地 JSON 更新清单。更新会校验 SHA-256，并要求先停止终端。此版本附带的开发清单使用本地文件路径；私有 GitHub Release 通过已登录的浏览器下载。

## 许可与来源

项目使用 MIT 许可。原始版权、上游来源及第三方组件说明保存在 [LICENSE](LICENSE)、[NOTICE.md](NOTICE.md) 和 [licenses/](licenses/)。Weirdo 标识使用项目提供的原始 Logo。
