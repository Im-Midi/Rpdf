# Rpdf — 纯自研哑光肤感 PDF 阅读、Word 修改与转换工具

> [!IMPORTANT]
> **知识产权与专利申报特别提示**：本项目全部核心引擎均采用零第三方、零开源库的纯自研实现。如果您计划就本项目中的 PDF 解析重构、TrueType 稀疏子集或版面还原方法申报国家发明专利，请**务必在专利局受理日之前将 GitHub 仓库设为 Private（私有）**，待取得专利申请号后再行公开仓库！

---

## 核心特性

- **100% 零第三方/开源依赖**：全部工程均无 `<PackageReference>`，仅基于 `.NET 9` 官方标准库与 Windows 原生系统 API 从零手写打造。
- **现代化简约哑光肤感界面**：提供浅色「凝脂暖雾」与深色「玄石哑黑」双哑光主题，搭配「原白宣纸 / 暖杏羊皮 / 青茗护眼」三种护眼纸色及 Windows 11 原生圆角无边框设计。
- **高清 PDF 阅读体验**：
  - 通过纯 ABI WinRT COM 桥接调用系统原生 `Windows.Data.Pdf`，流畅渲染矢量排版与复杂字体。
  - 支持缩略图导航、单页快捷删除与撤销恢复、页面顺时针旋转、适应宽/适应页/`Ctrl+滚轮` 缩放、拖拽打开文档。
- **内置 Word 化修改闭环**：
  - 一键切换「阅读视图 / Word 修改」，在软件内部将 PDF 重构为流式可编辑视图（支持修改字体、字号、加粗/斜体/下划线、文字配色、对齐、插删表格行列、插入本地图片）。
  - 点击「保存」直接利用自研 TrueType 子集中文字体生成器重排写回 PDF，并同步刷新阅读视图；也可通过「另存为」直接保存为 `.pdf`、`.docx` 或 `.xlsx`。
- **转 Word (`.docx`) & 转 Excel (`.xlsx`)**：
  - **转 Word**：生成符合 OpenXML 规范的标准 `.docx`（保留标题层级、段落聚合、表格边框底色与内嵌图片）。
  - **转 Excel**：结合网格线检测与空白列对齐双模识别 PDF 表格并按工作表导出，支持智能数字识别、自适应中文列宽及全文汇总表。
- **安全删除与精巧自适应打印**：
  - 删除功能同时支持「删除 PDF 指定页面后保存」与「将当前 PDF 文件安全移入 Windows 回收站」（全程内存加载，零文件占用锁定）。
  - 提供哑光肤感「打印设置与实时纸张自适应预览」窗口：一键切换 `A4` / `A3` / `A5` / `B5` / `B4` / `Letter` / `Legal` / `16开` 等纸张（页面等比自动缩放适配并居中），一键切换 **竖版 / 横版**、**单面 / 双面（长边 / 短边）**、页码范围与奇偶页筛选，同时支持命令行 `/p`、`/pt` 直接打印。
- **精巧「关于」与 GitHub 直连在线自动升级**：
  - 主界面右上角提供 **「ⓘ 关于」** 入口，展示版本号、作者微信号 `e_page`（一键复制）与官方网站 `epage.cc`（点击直接浏览器跳转）。
  - 软件启动及手动点击检查更新时直连 GitHub 仓库（`https://github.com/Im-Midi/Rpdf`）Releases：检测到新版 `RpdfSetup.exe` 后自动下载校验并静默热升级重启；若因大陆网络环境等无法打开更新网址，将明确弹窗告知用户。
- **Windows 默认 PDF 安装程序 (`RpdfSetup.exe`)**：
  - 支持图形向导安装、`/silent` 静默安装与 `/uninstall` 完整卸载。
  - 注册完整的 `Rpdf.Document` ProgId、`OpenWithProgids`、`RegisteredApplications`、打开与打印右键菜单及企业级 `DefaultAppAssociations.xml`，遵循 Windows 10/11 系统安全规范引导设为默认 PDF 打开方式。

---

## 纯自研引擎架构 (`src/Rpdf.Core`)

| 模块 | 自研实现内容 |
| --- | --- |
| `PdfLexer` / `PdfDocumentParser` | 手写字节级 PDF 词法/对象解析器，支持传统 `xref` 表、PDF 1.5+ `XRef` 压缩流、`ObjStm` 对象流及线性扫描容错 |
| `PdfStreamCodec` | 纯标准库实现 `FlateDecode`（ZLib/Deflate 双兼容）、PNG Predictor (10–15) 与 TIFF Predictor (2)、`ASCIIHexDecode`、`ASCII85Decode`、`LZWDecode`、`RunLengthDecode` |
| `PdfFontDecoder` / `PdfContentExtractor` | 解析 `ToUnicode` CMap、`WinAnsi`/`MacRoman`/`Differences`、CID 宽度、图形状态矩阵堆栈及矢量线条/矩形/内嵌图像提取 |
| `PdfLayoutAnalyzer` | 视觉行聚类、网格线 + 空白对齐双算法表格重构、自然段落合并与对齐识别 |
| `PdfPageMutator` | 基于 AST 可达对象图重映射的无损删页、旋转与干净 PDF 1.7 容器写入器 |
| `TrueTypeSubsetter` / `PdfWriter` | 解析系统 TrueType (`Deng.ttf` / `Dengb.ttf` / `simhei.ttf`) `cmap`/`hmtx`/`loca`/`glyf` 表生成零重映射稀疏字形子集，输出内嵌中文 `Type0 + Identity-H + ToUnicode` PDF 1.7 |
| `PrintLayoutEngine` | 通用纸张规格库（A4/A3/A5/B5/B4/Letter/Legal/16开）、横竖版自适应等比缩放排版与自定义页码/奇偶筛选 |
| `DocxEngine` / `XlsxEngine` | 纯 `ZipArchive` + `XmlWriter` 双向 `.docx` 读写与标准化 `.xlsx` 生成 |
| `WinRtPdfRenderer` | 纯 COM vtable 函数指针 ABI 调用 `Windows.Data.Pdf`（无外部 WinRT 投影包） |
| `GitHubSelfUpdater` | 基于标准库 `HttpClient` + `System.Text.Json` 直连 GitHub Releases 版本比对、安装包流式下载、`MZ` 签名校验与不可达诊断 |
| `WindowsShellRegistrar` / `RecycleBinHelper` | Windows `.pdf` 关联注册表写入、快捷方式生成与系统回收站封装 |

---

## 构建、测试与安装指南

### 环境要求
- Windows 10 / 11 (x64)
- [.NET 9.0 SDK](https://dotnet.microsoft.com/)（含 Windows Desktop Runtime）

### 一键测试与打包

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

脚本执行后将依次完成：
1. 运行 `tests/Rpdf.Tests`（涵盖 PDF 1.7 中文字体读写、PDF 1.5 ObjStm/XRef 压缩流解析、WinRT 渲染、删页重组、Word 闭环回写、Excel 样式与数值校验、回收站测试，并生成 `samples/Rpdf功能演示文档.pdf`）。
2. 发布便携版 `dist/Portable/Rpdf.exe`。
3. 打包生成独立安装程序 `dist/RpdfSetup.exe`。

### 命令行参数

- **主程序 (`Rpdf.exe`)**：
  - `Rpdf.exe "<文件路径.pdf>"` — 直接打开指定 PDF
  - `Rpdf.exe /p "<文件路径.pdf>"` — 弹出打印对话框并打印
  - `Rpdf.exe /pt "<文件路径.pdf>" "<打印机名称>"` — 直接发送到指定打印机
- **安装程序 (`RpdfSetup.exe`)**：
  - 双击运行 — 打开哑光安装向导（默认勾选设为系统默认 PDF 打开方式）
  - `RpdfSetup.exe /silent` — 静默安装到 `%LocalAppData%\Programs\Rpdf` 并写入完整 `.pdf` 关联
  - `RpdfSetup.exe /silent /wait-pid <PID> /relaunch` — 在线热更新等待旧进程退出后覆盖并重启
  - `RpdfSetup.exe /uninstall` — 干净卸载程序与系统关联

---

## 在线迭代发布规范（GitHub Releases）

1. 升级 `src/Rpdf.Core/Rpdf.Core.csproj`、`src/Rpdf.App/Rpdf.App.csproj`、`src/Rpdf.Setup/Rpdf.Setup.csproj` 中的 `<Version>`（例如 `1.0.1`）。
2. 运行 `.\build.ps1` 重新生成 `dist\RpdfSetup.exe`。
3. 在 GitHub 仓库（`https://github.com/Im-Midi/Rpdf/releases`）创建对应 Tag（如 `v1.0.1`）并上传 `RpdfSetup.exe`，已安装的客户端将自动检测并完成在线迭代更新。

---

## 开源许可与推送到 GitHub

本仓库当前采用 [MIT License](LICENSE) 模板并在本地完成 Git 初始化。待确认完成专利申报或可公开时，可执行以下命令推送至您的 GitHub 仓库：

```bash
git remote add origin https://github.com/Im-Midi/Rpdf.git
git branch -M main
git push -u origin main
```
