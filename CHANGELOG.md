# 更新记录

## 0.3.0 - 2026-12-16

- 新增任务首页与 Ctrl Alt Space 快速任务，可在独立临时目录启动 Agent，按需关联项目。
- 增加文件、编辑器位置、Windows UI Automation 与显式 CDP 网页对象引用；本地 Source Map 仅传递精确位置，不包含 sourcesContent。
- 提供按引用授权的只读 MCP 查询与显式局部截图选项，不自动改写 CLI 配置。
- 支持会话接力、成果文件预览、Git 对比、CSV 摘要和已有 JUnit/TRX 汇总。
- 保留 Tauri、NativeAOT Broker、ConPTY、原生 CLI、后台运行及会话恢复；统一归档会话与引用生命周期。

验证：前端构建与 9 项测试、服务层 111 项、NativeAOT Broker 38 项、ConPTY 13 项检查通过。安装包未签名；未以本次版本重新执行真实付费 Agent 的端到端任务。

## 0.2.1 - 2026-11-02

- 将桌面宿主迁移到 Tauri 2 与系统 WebView2，ConPTY 后台编译为独立 NativeAOT EXE。
- 使用 Weirdo 名称与正式 Logo，提供深浅主题和集成窗口控制。
- 改进工作区选择，支持固定、最近项目、搜索与粘贴路径，后台加载 Git 和环境信息。
- 文件树保留展开、选择和滚动位置，增加键盘导航、路径复制和插入。
- 保留官方 CLI、多 Tab、分屏、后台任务及原生会话恢复。
- 完善旧配置迁移、加密保存和多窗口布局同步。

Windows x64 安装包约4.43 MiB，158项检查通过。安装包尚未签名。完整测量条件见 PERFORMANCE.md。
