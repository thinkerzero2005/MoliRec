# 茉莉录屏 MoliRec

> 轻量、干净、开源的 Windows 录屏小工具：三步开始，录完即用。无广告、无水印、无账号，绿色免安装。

[![Release](https://img.shields.io/github/v/release/ThinkerZero2005/MoliRec?color=0E6B5C&label=release)](https://github.com/ThinkerZero2005/MoliRec/releases)
[![License: GPL-3.0](https://img.shields.io/badge/license-GPL--3.0-0E6B5C.svg)](LICENSE)
![Platform](https://img.shields.io/badge/platform-Windows%2010%201903%2B%20%7C%2011%20x64-4A7C6F)
![.NET](https://img.shields.io/badge/.NET-8.0-512BD4)
![Made with](https://img.shields.io/badge/C%23-WPF-239120)

<p align="center">
  <img src="docs/images/main-light.png" alt="茉莉录屏主界面（浅色）" width="680">
</p>

## 这是什么

**茉莉录屏（MoliRec）** 是一款为 Windows 打造的小巧录屏工具，目标只有一个：把“选范围 → 点录制 → 点结束”做到最顺，录完立刻拿到能直接播放、直接发微信的 MP4 文件。

它适合演示讲解、问题复现、教程录制、日常分享；启动即用、不登录账号、不联网上传（仅“检查更新”会访问 GitHub）、不加水印、不放广告。程序是单个 `MoliRec.exe`（自带 .NET 运行时），放在一个文件夹里就能运行，拷走就能用。

- 项目地址：<https://github.com/ThinkerZero2005/MoliRec>
- 下载页面：<https://github.com/ThinkerZero2005/MoliRec/releases>
- 项目主页：<https://thinkerzero2005.github.io/MoliRec/>
- 国内直连下载页（无需梯子，同站直接下载）：<https://moli-rec.app.workbuddy.host/?sharecode=3FPDB6TBT6>
- 问题反馈：<https://github.com/ThinkerZero2005/MoliRec/issues>

## 功能特性

### 录制

- **三种范围**：全屏、窗口（从列表选择正在运行的应用窗口）、区域（鼠标拖框，带遮罩，Esc 取消）。
- **原生采集**：基于 Windows.Graphics.Capture（WGC）捕获屏幕 / 窗口，不需要驱动或管理员权限。
- **兼容采集模式（实验性）**：设置 → 录制 → 采集方式可选「兼容模式（DXGI 桌面复制）」，不注入游戏、无反作弊风险，可尝试录制部分全屏独占游戏；仅支持整屏 / 区域录制，不显示鼠标指针，采集中断会自动降级回标准采集继续录。所有 D3D11 操作都在采集线程完成，避免全屏切换时驱动卡死；结束录制不会阻塞界面。
- **硬件编码优先**：检测到 NVIDIA NVENC 可用时自动用 GPU 编码（随包 FFmpeg 6.1.1），大幅降低录制时的 CPU 占用，避免游戏占满 CPU 时编码掉帧；不支持的机器自动回退 x264（2026-12-26 修复了 NVENC 探测分辨率过低导致总是回退 x264 的问题）。
- **帧率与画质**：30 / 60 fps 可选；标准 / 高清 / 极清三档画质。
- **鼠标指针**：可开关是否录入光标。
- **记住上次范围**：自动记住上次用的模式、窗口或区域位置。
- **暂停 / 继续**：热键或悬浮条一键暂停，成片无缝衔接，三条流时长严格对齐。
- **倒计时**：开始前 3 秒倒计时提示。
- **崩溃保护**：录制过程按分段落盘；即便断电或进程被杀，下次启动自动恢复为可播放的 `*_已恢复.mp4`。

### 声音

- **双音轨录制**：MP4 默认包含两条独立 AAC 音轨 —— `#1` 系统声音、`#2` 麦克风，后期可分开编辑或单独静音。
- **灵活组合**：可只录系统声音、只录麦克风，或两者同时；音量分别可调。
- **额外混合音频**：勾选“额外输出混合音频”后，录完会多生成一个 `*_mixed.m4a`（系统声 + 麦克风混合成一条）。
- **实时电平**：录制时顶部悬浮条分别显示系统声与麦克风两条实时电平。
- **试音检测**：设置页可分别检测系统声音和麦克风的实时电平，确认设备正常再录。
- **录制中静音**：悬浮条一键静音麦克风，不影响系统声音轨。
- **48kHz 立体声**，AAC 编码。
- **音画同步**：系统声/麦克风首包按统一墙钟原点对齐（裁掉 WASAPI 预缓冲或补静音），视频时间轴与音频共用同一原点；兼容模式采用零拷贝缓冲交换、补帧时取最新画面，避免声音领先画面或补帧把旧画面撑满数秒。
- **采集异常保护**：画面超过约 0.8 秒没有新帧且前台是类似独占全屏的应用时，自动暂停音画时间线（悬浮条显示提示），待画面恢复后再继续；结束录制时的清理在后台限时执行，采集组件无响应也不会卡死界面，若画面中途停写会按有效画面时长裁剪，避免声画错位；编码/磁盘偶发阻塞时用重复帧补占时间槽，保证视频流时长等于真实时间（不会越录越比声音短）；系统声 / 麦克风采集中断会自动重建流并提示；独占全屏下常规环回收不到游戏声时，会自动改用**进程级环回**（按前台游戏进程采集声音，Win10 2004+）；录制结束若系统声轨几乎为空会提醒检查。

### 操控与界面

- **极简主界面**：一个窗口完成所有选择，没有多余面板和弹窗。
- **全局热键（可自定义）**：默认 `Ctrl+Alt+R` 开始/结束、`Ctrl+Alt+P` 暂停/继续、`Ctrl+Alt+S` 停止并保存。
- **悬浮控制条**：录制时主窗口自动隐藏，屏幕顶部出现一条悬浮条（计时、双电平、麦克风静音、暂停、结束）；悬浮条本身**不会被录进画面**。
- **系统托盘**：右键菜单含开始/停止录制、暂停、全屏/区域截图、摄像头画中画开关、放大镜开关、打开保存文件夹、显示主窗口、退出；左键单击或双击回到主窗口。
- **热键冲突提示**：热键被其他软件占用时会在主界面底部提示，可在设置中修改。
- **深色 / 浅色主题**：跟随系统，或手动指定。
- **中英文界面**：设置里一键切换。
- **便携**：默认配置与程序同目录，删掉文件夹即卸载干净。

### 输出与文件

- **MP4**：H.264（High）+ AAC，`+faststart` 便于网络播放。
- **压缩码率**：把视频压小便于发送 —— 内置 720p / 1080p 预设或自定义码率与分辨率；不会把低分辨率素材放大。
- **多格式导出**：历史窗口可将录制转换为 **WebM（VP9 + Opus）**、**MKV（不重编码）**，或导出 **M4A / MP3** 音频（自动混合全部音轨）。
- **截图**：全屏截图、区域截图，保存为 PNG。
- **录完动作**：自动打开保存文件夹、复制路径按钮。
- **录制历史**：展示时间、文件名、时长、大小、类型（视频 / 音频 / 截图），支持打开、定位、删除记录与导出。
- **检查更新**：设置页一键检查 GitHub Releases（默认仓库已配置好）。

### 进阶

- **摄像头画中画**：圆形或圆角方形悬浮窗显示摄像头画面，可拖动位置；全屏 / 区域录制时会一并录进画面（窗口录制不包含独立悬浮窗）。
- **放大镜**：跟随光标的 2 倍放大悬浮窗，讲解细节时使用；同样只进入全屏 / 区域录制的画面。
- **命令行接口**：录制、截图、恢复、压缩、格式转换均可用命令行调用，方便脚本与自动化。

## 界面预览

| 浅色主界面 | 深色主界面 |
| --- | --- |
| ![浅色](docs/images/main-light.png) | ![深色](docs/images/main-dark.png) |

| 设置页 | 压缩视频 |
| --- | --- |
| ![设置](docs/images/settings-light.png) | ![压缩](docs/images/compress-dark.png) |

## 下载与安装

1. 打开 [Releases](https://github.com/ThinkerZero2005/MoliRec/releases) 页面，下载最新版本的 `MoliRec-v0.1.1-win-x64.zip`。如果访问 GitHub 不便，也可以直接打开[国内直连下载页](https://moli-rec.app.workbuddy.host/?sharecode=3FPDB6TBT6)，在站内点击“立即下载”直接拿到同一个压缩包（无需梯子）。
2. 解压到任意文件夹（例如 `D:\MoliRec`）。请**保留文件夹内的 `ffmpeg` 目录**，不要只单独拷走 `MoliRec.exe`。
3. 双击 `MoliRec.exe`。若出现“Windows 已保护你的电脑”，点“更多信息 → 仍要运行”（程序没有购买代码签名证书，属正常现象）。

压缩包内容：

```
MoliRec-v0.1.1/
├─ MoliRec.exe        # 主程序（单文件，自带 .NET 8 运行时）
├─ ffmpeg/ffmpeg.exe  # 编码与格式转换引擎
├─ README.md
├─ LICENSE            # GPL-3.0
├─ 使用说明.txt
├─ 说明页.html        # 项目介绍页（可离线打开）
└─ images/            # 说明页配图
```

系统要求：**Windows 10 1903 及以上 / Windows 11，x64**。无需安装 .NET、无需管理员权限；不需要联网。

## 三步开始

1. 在主界面选一个范围：**全屏**、**窗口**（点开始后在列表里选窗口）或 **区域**（屏幕变暗后按住鼠标拖一个框，松手开始；Esc 取消）。
2. 点 **开始录制**（或按 `Ctrl+Alt+R`）。等 3 秒倒计时结束即开始录制。
3. 点顶部悬浮条的 **结束**（或按 `Ctrl+Alt+S`）。录制完成后面板显示“已保存”，点“打开文件夹”或“复制路径”即可取用文件。

默认保存位置：`视频\茉莉录屏\`（即 `C:\Users\<用户名>\Videos\茉莉录屏`），文件名形如 `茉莉录屏_20261216_143021.mp4`。保存目录、文件名前缀都可以在设置里修改。

### 默认快捷键

| 快捷键 | 作用 |
| --- | --- |
| `Ctrl+Alt+R` | 开始 / 结束录制（切换） |
| `Ctrl+Alt+P` | 暂停 / 继续录制 |
| `Ctrl+Alt+S` | 停止并保存 |

三个热键都可以在“设置 → 快捷键”里改成任意 `修饰键+按键` 组合（如 `Ctrl+Shift+F9`）；若被其他软件占用，主界面会提示具体是哪一个。

### 输出文件与音轨

- 默认 MP4 带 **两条音轨**：`#0:1` 系统声音、`#0:2` 麦克风。VLC、PotPlayer、MPC-HC 等播放器可在“音轨”菜单里切换；剪映、Premiere 等剪辑软件会识别为两条独立音频轨。
- 勾选“额外输出混合音频”后，会额外生成 `<同名>_mixed.m4a`（两条音轨混合后的单轨音频），方便直接发送或配到其他视频里。
- 当某一侧没有声音时，对应音轨仍然存在（为静音轨），不会破坏双音轨结构。

## 进阶用法

### 压缩码率（方便网络传输）

主界面右上角 **压缩** → 选择视频 → 选择预设（均衡 720p · 2000 kbps / 1080p · 4000 kbps）或自定义码率与分辨率 → 开始压缩。输出文件名为 `<原名>_压缩.mp4`，原文件不会被改动。

- 压缩会重新编码视频（H.264），码率、分辨率越低，文件越小；源分辨率低于目标高度时不会放大。
- 实测参考：2560×1600 的 6.22 秒 962KB 静态桌面视频，压缩后为 1152×720、710KB；画面变化较多的视频压缩收益会明显更大。

### 格式转换与音频导出

主界面右上角 **历史** → 选中一条录制 → 底部按钮：

- **转 WebM**：VP9 + Opus，网页嵌入更友好（速度较慢，视频越长越久）。
- **转 MKV**：只换封装不重编码，速度很快，保留双音轨。
- **导出 M4A / 导出 MP3**：把全部音轨混合成一条音频文件（M4A 为 AAC 192kbps，MP3 为 192kbps）。

### 摄像头画中画与放大镜

- 勾选 **摄像头画中画**：右下角出现圆形悬浮窗（可拖动位置），全屏 / 区域录制时会被录进视频；取消勾选即关闭。
- 勾选 **放大镜**：出现跟随光标的 2 倍放大窗，适合讲解代码或小字时使用；取消勾选即关闭。
- 注意：窗口录制只录目标窗口本身，摄像头与放大镜不会进入窗口录制的画面。

### 录制历史

**历史** 窗口记录所有录制、截图与导出的文件：时间、文件名、时长、大小、类型。支持打开文件、打开所在文件夹、复制路径、删除记录、压缩与格式导出。历史文件保存为 `history.json`，最多保留 500 条。

### 崩溃恢复

录制过程中如果电脑死机、断电或程序被强制结束，未完成的录制会留在 `temp/` 目录。下次启动茉莉录屏时会自动恢复为 `原名_已恢复.mp4` 并在主界面提示，恢复文件位于默认保存目录。

### 命令行用法

主程序支持 `--cli` 子命令，便于脚本调用（不弹界面）：

```powershell
# 录制 10 秒全屏（默认含系统声 + 麦克风，30fps，高清）
MoliRec.exe --cli record --mode full --duration 10 --out D:\demo.mp4

# 录制 5 秒区域（x,y,w,h），并额外输出混合音频
MoliRec.exe --cli record --mode region --rect "300,200,640,400" --duration 5 --mix --out D:\region.mp4

# 录制指定窗口（按窗口标题关键词匹配）
MoliRec.exe --cli record --mode window --window "记事本" --duration 8 --out D:\win.mp4

# 截全屏 / 截区域
MoliRec.exe --cli screenshot --out D:\shot.png
MoliRec.exe --cli screenshot --rect "0,0,1280,800" --out D:\shot_region.png

# 压缩到 720p / 2000kbps
MoliRec.exe --cli compress --in D:\demo.mp4 --out D:\demo_small.mp4 --bitrate 2000 --height 720

# 转换格式：mkv / webm / m4a / mp3
MoliRec.exe --cli convert --in D:\demo.mp4 --to mkv

# 恢复上次未完成的录制；查看版本
MoliRec.exe --cli recover
MoliRec.exe --cli version
```

可用参数：`--fps 30|60`、`--quality standard|high|ultra`、`--no-system`、`--no-mic`、`--window TITLE`、`--rect x,y,w,h`、`--pause-at 秒`、`--pause-ms 毫秒`、`--log 日志文件` 等。

## 项目结构

```
.
├─ src/MoliRec/              # 主程序源码（C# / .NET 8 / WPF）
│  ├─ App.xaml(.cs)          # 启动、单实例、命令行入口
│  ├─ MainWindow.xaml(.cs)   # 主界面与录制流程
│  ├─ RecordingSession.cs    # 录制会话（视频编码、音频写入、mux、分段落盘）
│  ├─ WgcCapturer.cs         # Windows.Graphics.Capture 采集
│  ├─ AudioCapture.cs        # WASAPI 系统声回环 + 麦克风采集
│  ├─ MediaTools.cs          # FFmpeg 封装：mux / 压缩 / 转换 / 时长探测
│  ├─ CameraAndOverlays.cs   # 摄像头画中画、放大镜
│  ├─ HotkeyManager.cs       # 全局热键
│  ├─ TrayService.cs         # 系统托盘
│  ├─ Overlays.cs            # 悬浮控制条、框选遮罩
│  ├─ SettingsWindow / HistoryWindow / CompressWindow
│  ├─ Models.cs / Loc.cs / ThemeService.cs / AppPaths.cs / Cli.cs
│  └─ Assets/                # 应用图标
├─ docs/                     # 项目主页与截图（可直接作为 GitHub Pages）
├─ tools/ffmpeg/             # 本地开发用 FFmpeg（已被 .gitignore 忽略）
├─ README.md
├─ LICENSE                   # GPL-3.0
└─ .gitignore
```

## 从源码构建

需要 [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)（Windows x64）。FFmpeg 不随源码提交，请准备一个 Windows x64 的 `ffmpeg.exe`（需包含 libx264、AAC、libvpx-vp9、libopus、libmp3lame），放到 `tools/ffmpeg/ffmpeg.exe` 供开发运行使用。

```powershell
# 调试运行
dotnet run --project src/MoliRec/MoliRec.csproj

# 发布自包含单文件（release/MoliRec-v0.1.1/）
dotnet publish src/MoliRec/MoliRec.csproj -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:EnableCompressionInSingleFile=true -p:DebugType=none -p:DebugSymbols=false `
  -o release/MoliRec-v0.1.1
```

发布目录还需放入：`ffmpeg/ffmpeg.exe`、`README.md`、`LICENSE`、`使用说明.txt`、`说明页.html`（即 `docs/index.html` 的副本）。

技术栈：C# / .NET 8、WPF、[Vortice.Direct3D11 / DXGI](https://github.com/amerkoleci/Vortice.Windows)（WGC 互操作）、[NAudio](https://github.com/naudio/NAudio)（WASAPI）、FFmpeg。

## 已知限制

- **受保护内容与独占全屏游戏**：DRM 视频（部分流媒体）无法被系统捕获，会黑屏——这是 Windows 图形捕获机制的限制，本项目不做绕过。**录制游戏请把游戏显示模式改为“无边框窗口 / 窗口化全屏”**：独占全屏下 Windows 抓不到游戏画面（表现为画面停在旧桌面），系统声环回也往往拿不到游戏声音。本程序检测到全屏画面长时间无新帧时会自动暂停计时并提示，避免产生声画错位；若整段几乎没录到系统声音，结束时会弹出提醒。
- **最小化的窗口不能录制**：录制窗口前需先还原该窗口。
- **窗口录制不含悬浮窗**：摄像头画中画、放大镜只在全屏 / 区域录制中入镜。
- **WebM 转换较慢**：VP9 软件编码耗时较长，6 秒 1600p 素材约 15 秒。
- **Windows 10 提示**：Windows 10 上被捕获的窗口可能出现黄色捕获边框（Windows 11 已默认关闭）。
- **未签名**：没有购买代码签名证书，首次运行可能出现 SmartScreen“未知发布者”提示，按“更多信息 → 仍要运行”即可。
- **仅 Windows x64**：不支持 macOS / Linux / Windows ARM；不支持 32 位。
- **并发**：同一用户只允许运行一个实例；录制时不能同时开始另一段录制。

## 常见问题

**Q：录出来的视频没有声音？**
A：先看主界面是否勾选了“系统声音”和“麦克风”；系统声音需要有声音正在播放才有内容。播放器里试试切换音轨（MP4 里有 `#1 系统声音`、`#2 麦克风` 两条）；也可以在设置里点“开始检测”确认设备电平是否跳动。

**Q：为什么 MP4 有两个音轨？能合成一条吗？**
A：这是有意的设计，方便后期分别调节系统声和麦克风。录制时勾选“额外输出混合音频”，会同时生成混合好的 `*_mixed.m4a`。

**Q：压缩后画质变模糊了？**
A：压缩会重新编码，码率与分辨率越低越模糊；建议选择“均衡 720p · 2000 kbps”或更高码率，并保留原文件。

**Q：窗口列表里找不到某个窗口？**
A：最小化的窗口不会出现在列表里，请先还原窗口；部分受保护的系统界面（如锁屏、UAC 提示）无法捕获。

**Q：软件会联网吗？**
A：除在设置里主动点击“检查更新”（访问 GitHub API）外，不发起任何网络请求；录制文件只保存在本地，不上传。

**Q：支持 macOS / Linux 吗？**
A：暂不支持，目前仅面向 Windows x64。

**Q：如何反馈问题或建议？**
A：请在 [GitHub Issues](https://github.com/ThinkerZero2005/MoliRec/issues) 提交，附上系统版本、操作步骤与现象（如能提供日志或截图更好）。

## 开源许可

本项目以 **GPL-3.0** 许可证开源，详见 [LICENSE](LICENSE)。你可以自由使用、修改和分发，但分发修改版时需同样以 GPL-3.0 公开源码。

- 发布包内附带的 **FFmpeg** 为独立可执行程序，由其自身许可证（GPL）授权，来源为公开的 Windows 构建；与本项目的 GPL-3.0 许可兼容。
- 使用的开源组件：NAudio（MIT）、Vortice.Windows（MIT）、.NET 运行时（MIT）。

## 致谢

感谢以下开源项目让这个小工具成为可能：FFmpeg、NAudio、Vortice.Windows、.NET / WPF，以及所有在 Issues 里反馈问题和建议的朋友。

---

如果茉莉录屏对你有帮助，欢迎在仓库点一个 Star，或把它分享给需要的朋友。
