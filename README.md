<div align="center">

# Rpdf

**零第三方依赖 · 哑光肤感 Windows PDF 阅读、Word 化修改、Excel 转换与自适应打印工具**

[![License: MIT](https://img.shields.io/badge/License-MIT-3D4A52.svg)](LICENSE)
[![Platform](https://img.shields.io/badge/Platform-Windows%2010%20%2F%2011%20(x64)-B5674A.svg)](#快速下载与安装)
[![Runtime](https://img.shields.io/badge/.NET-9.0%20WPF-6E6A63.svg)](#从源码构建)
[![Dependencies](https://img.shields.io/badge/Third--Party%20Libs-0%20(100%25%20自研)-3B5E4C.svg)](#全自研架构设计)
[![Website](https://img.shields.io/badge/官网-epage.cc-2B2A28.svg)](https://epage.cc)

[立即下载安装版 (GitHub)](https://github.com/Im-Midi/Rpdf/releases/latest) · [官网高速直链下载 (国内推荐)](https://epage.cc/downloads/RpdfSetup.exe) · [作者主页](https://epage.cc)

</div>

---

## ✨ 为什么做 Rpdf？

市面上的 PDF 工具要么体积庞大、广告弹窗不断，要么核心能力层层套壳开源组件。**Rpdf** 坚持从底层字节流到上层交互界面 **100% 独立自研、零 `<PackageReference>` 外部依赖**，打包后的单文件安装程序仅约 **625 KB**，并采用温润低眩光的 **哑光肤感（Matte Soft-Touch）** 设计语言，让日常阅读、修改、表格提取与打印都轻快顺手。

---

## 🎯 核心功能

- **📖 舒适哑光阅读体验**
  - 原生 Windows 11 圆角无边框界面，内置 **「凝脂暖雾（浅色哑光）」** 与 **「玄石哑黑（深色哑光）」** 双主题。
  - 通过纯 ABI COM 桥接调用系统原生 `Windows.Data.Pdf`，流畅渲染矢量字体与复杂版面，全程内存流加载、绝不锁死磁盘文件。
  - 支持可折叠缩略图栏、单页快捷删除与撤销恢复、顺时针 90° 旋转、适应宽 / 适应整页 / `Ctrl+滚轮` 缩放、文件拖拽打开。
- **✏️ 内置 Word 化修改闭环**
  - 一键切换 **「阅读视图 ↔ Word 修改」**：内置排版引擎将 PDF 重构为流式可编辑视图，直接修改正文、标题、字体字号、加粗/斜体/下划线、文字配色、段落对齐、插删表格行列与本地图片。
  - 点击 **「保存」**（`Ctrl+S`）直接由自研 TrueType 中文字体子集直写引擎重新生成 PDF 覆写当前文件，并同步刷新阅读预览。
- **📊 转 Word (`.docx`) & 转 Excel (`.xlsx`)**
  - **转 Word**：纯标准库直写符合 OpenXML 规范的 `.docx`（保留标题层级、段落聚合、表格边框底色与内嵌图片）。
  - **转 Excel**：结合矢量网格线检测与空白列对齐双算法识别表格并按独立工作表导出，支持智能数值识别、自适应中文列宽与全文汇总表。
- **🗑️ 双重安全删除**
  - **删除指定页面**：无损保留其余页面字体、矢量图形与图片，重建干净 PDF 结构，支持单步撤销与保存落盘。
  - **删除 PDF 文件**：安全移入 Windows 系统回收站，不留残留进程占用。
- **🖨️ 精巧自适应打印设置**
  - 独立哑光打印预览窗口，一键切换 **`A4` / `A3` / `A5` / `B5` / `B4` / `Letter` / `Legal` / `16开`** 通用纸张尺寸，页面自动等比缩放居中适配并实时预览纸张比例。
  - 一键切换 **竖版 / 横版**、**单面 / 双面（长边 / 短边翻页）**、页码范围、奇偶页筛选与打印份数。
- **🔄 默认打开方式 & 在线迭代升级**
  - 安装程序支持设为 Windows 默认 `.pdf` 阅读与右键打印工具，支持 `/silent` 静默部署与 `/uninstall` 干净卸载。
  - 内置 **「ⓘ 关于」** 面板与 GitHub 直连自动升级引擎：检测到仓库新版安装包后自动下载校验并无缝热升级；若遇国内网络无法连接 GitHub，将明确弹窗提示更新网址不可打开。

---

## ⚙️ 全自研架构设计（零第三方依赖）

```mermaid
flowchart LR
    A["PDF 原始字节流"] --> B["PdfDocumentParser<br/>(XRef表 / XRef流 / ObjStm)"]
    A --> C["WinRtPdfRenderer<br/>(纯 COM ABI 渲染预览)"]
    B --> D["PdfStreamCodec & PdfFontDecoder<br/>(Flate/Predictor/LZW/ToUnicode CMap)"]
    D --> E["PdfContentExtractor & PdfLayoutAnalyzer<br/>(CTM 矩阵 / 双模表格重构 / 段落合并)"]
    E --> F1["Word 修改视图 / DocxEngine (.docx)"]
    E --> F2["XlsxEngine (.xlsx 多工作表)"]
    F1 --> G["TrueTypeSubsetter & PdfWriter<br/>(系统字库稀疏子集 -> PDF 1.7)"]
    B --> H["PdfPageMutator<br/>(AST 可达重映射无损删页/旋转)"]
    C --> I["PrintLayoutEngine<br/>(A4/A3 横竖双面自适应打印)"]
```

### 核心模块清单 (`src/Rpdf.Core`)

| 模块 | 自研技术实现 |
| --- | --- |
| `PdfLexer` / `PdfDocumentParser` | 手写字节级词法与递归语法分析器，完整支持传统 `xref` 表、PDF 1.5+ `XRef` 压缩流、`ObjStm` 对象流及线性扫描兜底 |
| `PdfStreamCodec` | 纯标准库实现 `FlateDecode`（ZLib/Deflate 双兼容）、PNG Predictor (10–15)、TIFF Predictor (2)、`ASCIIHex`、`ASCII85`、`LZW`、`RunLength` |
| `PdfFontDecoder` / `PdfContentExtractor` | 完整解析 `ToUnicode` CMap、`WinAnsi`/`MacRoman`/`Differences`、Type0 CID 宽度、图形状态堆栈与表单/图像 XObject |
| `PdfLayoutAnalyzer` | 视觉行聚类、网格线检测 + 空白列对齐双模表格识别、自然段落折行聚合与居中/右对齐识别 |
| `PdfPageMutator` | 基于对象引用可达图重映射的无损删页、旋转与干净 PDF 1.7 容器写入 |
| `TrueTypeSubsetter` / `PdfWriter` | 解析系统 TrueType (`Deng.ttf`/`Dengb.ttf`/`simhei.ttf`) 表结构生成零重映射稀疏字形子集，输出内嵌中文 `Type0 + Identity-H` PDF 1.7 |
| `DocxEngine` / `XlsxEngine` | 纯 `ZipArchive` + `XmlWriter` 双向 `.docx` 读写与标准化 `.xlsx` 生成 |
| `WinRtPdfRenderer` | 基于函数指针表的纯 COM ABI 调用 `Windows.Data.Pdf`，无需任何外部 WinRT 投影包 |
| `PrintLayoutEngine` | 通用纸张库、毫米/DIP 精确几何映射、无边距/留边/原大缩放与页码奇偶解析 |
| `GitHubSelfUpdater` | 直连 GitHub Releases 版本比对、安装包流式下载、`MZ` 可执行签名校验与网络不可达诊断 |

---

## 📥 快速下载与安装

- **普通用户（推荐）**：
  - GitHub 官方发布页：[下载最新版本 RpdfSetup.exe](https://github.com/Im-Midi/Rpdf/releases/latest)
  - 官网国内直链：[下载 RpdfSetup.exe](https://epage.cc/downloads/RpdfSetup.exe)
- **安装向导特性**：自动释放程序至 `%LocalAppData%\Programs\Rpdf`，创建桌面与开始菜单快捷方式，写入完整 `.pdf` 关联、右键打印及控制面板卸载项，默认勾选并引导设为系统默认 PDF 阅读器。

---

## ⌨️ 快捷键与命令行参数

### 常用快捷键

| 快捷键 | 功能 |
| --- | --- |
| `Ctrl + O` | 打开本地 PDF 文件 |
| `Ctrl + S` | 保存修改（删页/旋转或 Word 编辑回写）到当前 PDF |
| `Ctrl + Shift + S` | 另存为 `.pdf` / `.docx` / `.xlsx` |
| `Ctrl + P` | 打开自适应打印设置与预览窗口 |
| `Ctrl + 滚轮` | 自由缩放页面比例 |
| `PageUp` / `PageDown` | 上一页 / 下一页 |

### 命令行调用

```powershell
# 直接打开指定 PDF
Rpdf.exe "C:\文档\示例.pdf"

# 弹出打印设置窗口并打印
Rpdf.exe /p "C:\文档\示例.pdf"

# 静默打印到指定打印机
Rpdf.exe /pt "C:\文档\示例.pdf" "Microsoft Print to PDF"

# 安装程序静默安装 / 卸载
RpdfSetup.exe /silent
RpdfSetup.exe /uninstall
```

---

## 🛠️ 从源码构建

### 环境要求
- Windows 10 / 11 (x64)
- [.NET 9.0 SDK](https://dotnet.microsoft.com/)（含 Windows Desktop Runtime）

### 一键测试、编译与打包

```powershell
git clone https://github.com/Im-Midi/Rpdf.git
cd Rpdf
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

脚本执行后将自动完成：
1. 运行 `tests/Rpdf.Tests` 全套 **9 项核心自动化端到端测试**，并生成多尺寸图标与 3 页中文演示文件 `samples/Rpdf功能演示文档.pdf`；
2. 发布单文件便携版主程序 `dist/Portable/Rpdf.exe`；
3. 将主程序内嵌打包生成单文件安装程序 `dist/RpdfSetup.exe`。

---

## 👤 关于作者

- **作者微信号**：`e_page`
- **个人官网**：[https://epage.cc](https://epage.cc)
- **开源协议**：[MIT License](LICENSE)
