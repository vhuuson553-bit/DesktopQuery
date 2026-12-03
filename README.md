# DesktopQuery

一款面向 Windows 10 / 11 的轻量级桌面整理、全盘极速搜索与效率工具（WPF / .NET 10）。

## 核心功能

- **极速文件与文件夹搜索**：基于 SQLite WAL + 无内容 FTS5 索引，支持中文全拼/声母首字母搜索、AND/OR 多词匹配、桌面 / Downloads / 全盘范围自由切换。
- **Spotlight 极速搜索框（`Alt+Space`）**：随时唤起顶部快捷 Dock、文件搜索、实时数学计算、划词/快捷翻译与 `/ 截图`、`/ 录屏`、`/ 剪贴板` 等斜杠命令。
- **边缘悬浮球与快捷面板**：单击展开最近打开/收藏夹，双击唤起主窗口，拖拽到任意资源管理器窗口即可检索该目录，按住 `Ctrl` 拖动快速截图。
- **智能截图、桌面贴图与离线 OCR**：支持窗口智能识别、矩形/箭头/马赛克/文字标注、滚动长截图、多图桌面悬浮贴图（支持折叠迷你胶囊与自由缩放）、内置系统 OCR 与按需下载的本地 PP-OCRv5 高精度识别，以及原图替换翻译与分栏双语对照。
- **轻量录屏与高清 GIF 导出**：基于 Media Foundation 硬件加速录制（全屏/框选、支持系统声音+麦克风、点击波纹特效），录制结束后支持一键导出 MP4 或高清 GIF。
- **剪贴板历史浮窗（`Alt+V`）**：自动记录文本、图片与文件复制历史，支持拼音搜索、置顶、按类型筛选与回车自动粘贴。
- **运行中应用监控与热力图**：实时展示系统 CPU/内存占用、运行中及托盘应用状态，支持 7 天 / 月度 / 年度活跃热力图统计。
- **一键归类与历史还原**：支持自定义本地关键词规则或接入 OpenAI 兼容 API（如 DeepSeek）智能整理桌面文件，提供归类预览与按批次/单文件一键还原。
- **空间与内存一键优化**：内置高噪开发/系统目录过滤与 WAL 自动截断，支持在「设置 → 系统与关于」一键压缩索引并释放内存。

## 环境要求

- Windows 10 / Windows 11（x64）
- 构建源码需要 [.NET 10 SDK](https://dotnet.microsoft.com/)
- 构建安装包（可选）需要 [Inno Setup 6](https://jrsoftware.org/isinfo.php)

## 从源码构建

```powershell
# 编译 Release 版本
dotnet build DesktopSearch.csproj -c Release

# 发布 win-x64 自包含单目录产物
dotnet publish DesktopSearch.csproj -c Release -r win-x64 --self-contained true -o release/1.40.14/win-x64
```

如需打包安装程序，使用 Inno Setup 6 编译 `installer/DesktopQuery.iss`，输出位于 `dist/DesktopQuery-Setup-1.40.14.exe`。

## 数据存储说明

所有用户数据均保存在本机 `%LOCALAPPDATA%\DesktopSearch\` 目录中，覆盖更新版本时自动保留：

- `favorites.json`：收藏夹、快捷方式与个性化设置
- `desktop-names-v2.db` / `disk-names-v2.db` / `downloads-names-v2.db`：本地轻量索引库
- `ocr-models/`：按需下载的本地 OCR 模型

## License

[MIT](LICENSE)
