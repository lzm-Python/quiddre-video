# Quiddre Video

一个参考剪映专业版架构思路做的视频剪辑软件，C# + FFmpeg，开源、非商用。

## 下载

最新版 **2.1.0**，见 [Releases](https://github.com/lzm-Python/quiddre-video/releases/latest)。每个平台两种装法：绿色版解压即用，安装版带开始菜单与卸载。

| 包 | 说明 | 体积 |
| --- | --- | --- |
| `QuiddreVideo-2.1.0-win-x64-green.zip` | Windows 64 位绿色版，解压双击 `QuiddreVideo.exe` | 19.2 MB |
| `QuiddreVideo-2.1.0-win-x64-setup.exe` | Windows 64 位安装版 | 19.3 MB |
| `QuiddreVideo-2.1.0-win-x86-green.zip` | Windows 32 位绿色版，纯 32 位系统可用 | 34.8 MB |
| `QuiddreVideo-2.1.0-win-x86-setup.exe` | Windows 32 位安装版 | 34.9 MB |
| `QuiddreVideo-2.1.0-linux-x64.deb` | Linux 完整版，自带 ffmpeg | 23.6 MB |
| `QuiddreVideo-2.1.0-linux-x64.tar.gz` | Linux 完整版，解压运行 | 30.8 MB |
| `QuiddreVideo-2.1.0-linux-x64-lite.deb` | Linux 轻量版，用系统 ffmpeg 与 .NET 8 | 0.16 MB |
| `QuiddreVideo-2.1.0-linux-x64-lite.tar.gz` | Linux 轻量版，解压运行 | 0.18 MB |

Windows 版需要 [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/zh-cn/download/dotnet/8.0)。32 位包体积大是因为里面塞的是真正的 32 位 ffmpeg，纯 32 位系统只能用这个。

两种形态，同一套工程格式：

| | Windows 桌面版 | Linux 版 / 网页版 |
| --- | --- | --- |
| 界面 | C# WPF 原生窗口 | 浏览器里的编辑器（`pages/studio.*`） |
| 内核 | 同一个 `ApiServer` / `GraphBuilder` / `Ffmpeg` | `quiddre-core`（跨平台，剥掉界面） |
| 打开方式 | `QuiddreVideo.exe` | `./quiddre-video`（本地服务 + 浏览器应用窗口） |

> 内核与界面是分开的：时间线、渲染图、工程存盘全在 `quiddre-core` 里，
> 网页界面只是通过 `http://127.0.0.1:18923/api/*` 操作它。
> 所以 Windows 版也能用同一个网页界面，两边打开同一个工程目录即可互换。

## 它和剪映的关系

剪映专业版的运行逻辑大致分五层：启动器 + 差量热更新、Qt6/QML + CEF 壳、自研 VE 渲染引擎 + FFmpeg 媒体层、本地 AI 模型库、以及"一个草稿一个文件夹"的数据层。
Quiddre Video 复刻的是**工程结构与交互逻辑**，渲染不是自研 GPU 引擎，而是把整条时间线翻译成一条 FFmpeg filter graph，预览和导出共用同一套图。

| 剪映 | Quiddre Video |
| --- | --- |
| 程序目录与用户数据分离 | 程序、配置（`%APPDATA%\Quiddre Video`）、项目三处分离 |
| 一个草稿一个文件夹 | 一个项目一个 `.qvid` 文件夹 |
| 草稿内 timeline JSON | `timelines/timeline-01.json` 明文可读 |
| 分层时间线：主轨/叠加/音频/文字 | 四条默认轨道，逻辑一致 |
| 实时 GPU 合成 | FFmpeg filter graph，整条代理渲染后用 MediaPlayer 播放 |
| 云端 AI（抠像/字幕/配音） | 本地 AI：Whisper 语音转字幕、SAPI 离线配音、静音检测、镜头切分 |

## 功能

**剪辑**
- 多轨时间线：拖动移动、拖边缘裁剪、吸附（0.1s / 片段边缘 / 播放头）、滚轮平移、Ctrl+滚轮缩放
- 素材拖放或双击上轨，自动避让重叠
- 分割（`Ctrl+S`）、删除（`Delete`）、撤销（`Ctrl+Z`）
- 方向键 ±1 秒定位，`Shift` 精细 ±0.1 秒，空格播放/暂停

**画面**
- 位置 X/Y、缩放、旋转、不透明度
- 调色 8 项：亮度 / 对比度 / 饱和度 / 色温 / 高光 / 阴影 / 锐化 / 暗角
- 9 种滤镜预设：原片 / 清晰 / 暖阳 / 冷调 / 电影 / 黑白 / 复古 / 鲜亮 / 褪色
- 12 种转场：叠化 / 左滑 / 右滑 / 上滑 / 下滑 / 放大 / 缩小 / 白闪 / 黑场 / 甩入 / 弹入 / 斜切
- 混合模式 6 种：正常 / 滤色 / 正片叠底 / 叠加 / 柔光 / 差值
- 效果栈：一个片段可叠 8 种效果（模糊、发光、锐化、噪点、老电影、暗角、梦幻、暖调），可调强度、可排序、可开关
- 倒放、水平/上下翻转、0.1×～8× 任意倍速
- 固定区域去水印（`delogo`，按 0–1 相对画面比例框选）
- 淡入淡出

**预览（1.9.0 重做）**
- 预览缓存：整条时间线一次预渲成低清文件，播放全程不换源、不卡、不跳秒
- 改完时间线自动重建缓存（可在设置里关掉），只留最近 3 份
- 代理媒体：给单个素材生成 480p 代理，4K 素材也能在时间线上拖着走
- 片段连接：字幕、贴纸挂在主片段下面，主片段一挪它跟着挪，删主片段连子片段一起删

**文字**
- 内容、字号、颜色、纵向位置、加粗、描边（宽度+颜色）、底色块（内边距），中文用系统黑体渲染

**音频**
- 音量、变速（自动 atempo 串联，支持 0.25x–4x）、淡入淡出、静音
- 降噪（`afftdn`）、变声（`asetrate` + `atempo` 回正时长）、多轨混音自动做音量补偿

**导出**
- 跟随项目 / 1080p / 720p / 4K，24/30/60fps，CRF 16/20/26，四档编码速度
- 一次出多画幅：9:16 / 16:9 / 1:1 / 4:5
- 批量出片：工程当模板，表格逐行替换文字出多条
- 视频 H.264，音频 AAC，`+faststart`

**界面（1.9.0）**
- 四页面分工：剪辑 / 调色 / 特效 / 交付，每页只留该看的控件
- 命令面板：`Ctrl+K` 或 `Ctrl+P` 搜关键词直接执行
- 深色 / 浅色一键切换，工作区状态（停在哪页、缩放、自动缓存开关）自动记住
- 设置即文本：设置就是 `%APPDATA%\Quiddre Video\settings.json`，可以直接改

**AI（本地，不联网）**
- 语音转字幕：Whisper.net + ggml 模型，识别结果直接铺到文字轨
- 离线配音：Windows SAPI 中文音色（Huihui / Kangkang / Yaoyao），生成 WAV 进音频轨
- 删除静音停顿：`silencedetect` 找空白段，ripple 重排（限原速片段）
- 按镜头切分：`select=gt(scene,...)` 找切点，自动分段

## 目录结构

```
QuiddreVideo/
├─ App.xaml / App.xaml.cs        全局样式、崩溃日志、自检入口
├─ MainWindow.xaml(.cs)          三栏界面 + 全部交互
├─ Models.cs                     数据模型（项目/时间线/轨道/片段/属性）
├─ ProjectStore.cs               .qvid 项目读写、素材导入、设置
├─ Ffmpeg.cs                     ffmpeg 调用、探测（解析 -i 文本）、静音/镜头检测
├─ GraphBuilder.cs               时间线 → FFmpeg filter graph（预览与导出共用）
├─ PreviewController.cs          整条代理渲染 + MediaPlayer 播放 + 缓存
├─ TimelineView.cs               自绘多轨时间线
├─ AiTools.cs                    Whisper 转写、SAPI 配音、模型下载
├─ Dialogs.cs                    导出/设置/配音/进度窗
├─ ApiServer.cs                  本地 HTTP 接口（给其它程序调用）
├─ SelfTest.cs                   无界面全链路自检
├─ pages/agnes.html              接口自带的操作页
├─ docs/agnes-api.md             对接文档：工程格式与接口说明
├─ assets/                       图标、演示素材
└─ tools/                        ffmpeg.exe
```

## 项目文件格式

### 文件夹工程（`.qvid` 目录，随时可打开、可手改）

```
我的项目.qvid/
├─ project.json                  名称、分辨率、帧率
├─ timelines/timeline-01.json    轨道与片段（明文，可手改）
├─ materials/materials.json      素材索引
└─ cache/
   ├─ preview/                   代理预览块
   ├─ thumb/                     缩略图
   └─ tmp/txt/                   字幕 textfile（供 drawtext 读取）
```

### 单文件工程（`.qvd`，2.0.0 起）

一个 `.qvd` 就是"工程 + 素材"打包成一个文件，拷给别人不会丢素材。

- **双击直接打开**：安装版装完即自动注册 `.qvd` 关联；绿色版第一次运行后自己注册（写 `HKCU\Software\Classes`，不需要管理员权限）。
- **没有私有的二进制格式**：`.qvd` 就是一个标准 ZIP，任何解压工具都能打开。里面是 `manifest.json`（标识与元信息）、`project.json`、`timelines/*.json`、`materials/materials.json`，以及可选的 `media/*`（内嵌的原片或代理）。
- 身份识别靠 `manifest.json` 里的 `"format": "QVD1"`、扩展名和图标，不靠自定义文件头。这样文件损坏时还能抢救出 JSON。
- 编辑期间只重写三份 JSON（`ZipArchive` 的 Update 模式，毫秒级）；增删素材才整包重打。写入先写 `.tmp` 再替换，避免断电写坏原件。
- 打开 `.qvd` 会解包到 `%LOCALAPPDATA%\Quiddre Video\workspace\<包名>_<路径哈希>`，同一个包每次落回同一处，预览缓存可复用。
- 接口：`POST /api/pack`（`{path, embed}`）、`GET /api/qvd/info?path=`。桌面版顶栏与网页版顶栏都有「存成单文件」按钮。

## 构建

需要 .NET 8 SDK。

```powershell
dotnet build
dotnet run
```

## 发布两种形态

**完整版（自包含，约 187MB / 解压后）**：目标机什么都不用装，双击即用。

```powershell
dotnet publish -c Release -r win-x64 --self-contained true -o publish
# 发完删掉这些用不到的目录，省约 23MB：
#   System.Windows.Forms*.dll、runtimes/win-arm64、runtimes/win-x86、*.pdb
```

**精简版（依赖运行时，约 67MB）**：体积只有完整版的三分之一，但目标机要先装 [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0)。

```powershell
dotnet publish -c Release -r win-x64 --self-contained false -o publish-lite
# 同样删掉 runtimes 里的 arm64 / x86
```

两者功能完全一致，差别只是运行时由谁提供。压缩成 zip 后分别是 ~100MB 和 ~26MB。

**轻量版（1.2.0 起，约 21MB）**：在精简版基础上再瘦一遍，磁盘占用降到原来的三成。

```powershell
# 1. 先按上面的精简版发布
# 2. 用 UPX 压 ffmpeg —— 61.5MB 降到 18.2MB，这是唯一的大头
upx --best tools\ffmpeg.exe
# 3. 把演示素材换成小尺寸版本（3.3MB -> 0.22MB）
```

代价是 ffmpeg 每次启动多约 0.33 秒（体积换启动）。实测单次调用 326ms -> 655ms。

不要用 `--lzma`：体积只再省 3MB，启动却要慢到 1635ms，画质和体积都不划算。

已知风险：UPX 压缩过的 exe 可能被杀软误报（HackTool/UPX 一类）。真被拦了，把原版 ffmpeg 放回 `tools/` 即可，或在"设置"里指定外部 ffmpeg 路径，程序不校验文件哈希。

FFmpeg 放在 `tools/` 下即可，也可以在"设置"里指定外部路径。要求 ffmpeg 带 `libx264`、`drawtext`、`loudnorm/atempo` 等常用滤镜；本项目自带的是 4.1.0 静态版（约 61MB，是全包最大的一块）。不依赖 ffprobe：媒体探测直接解析 `ffmpeg -hide_banner -i <file>` 的文本输出。

## 对外接口

给别的程序（比如 Agnes 工作台）调用的一套本地服务，让外部程序可以"建工程 → 后台出片"，不必打开界面。

```powershell
QuiddreVideo.exe --serve              # 启动，默认 127.0.0.1:18923
QuiddreVideo.exe --serve --token abc  # 带口令，请求需带 X-Quiddre-Token
QuiddreVideo.exe --stop               # 停止
```

启动后在浏览器打开 `http://127.0.0.1:18923/` 就是一个操作页：填素材目录、勾选文件、设规格、一键建工程或导出。

| 接口 | 作用 |
| --- | --- |
| `GET /health` | 探活，返回版本与 ffmpeg 状态 |
| `POST /scan` | 列目录里的视频/图片/音频 |
| `POST /project` | 用素材清单直接生成 `.qvid` 工程，可自动首尾相接 |
| `POST /open` | 用界面打开指定工程 |
| `POST /render` | 导出成片，同步等待或异步返回 jobId |
| `GET /jobs/{id}` | 查导出进度 |
| `POST /shutdown` | 停止服务 |

端口只绑本机回环，`--serve` 重复启动会自动复用已有实例，不会起出第二个进程。完整字段说明与 `.qvid` 格式见 [docs/agnes-api.md](docs/agnes-api.md)。

## 自检

不打开界面，直接跑一遍"建项目 → 导入 → 排片 → 渲染预览 → 导出 → 抽帧 → AI"：

```powershell
QuiddreVideo.exe --selftest
```

结果写入 `%TEMP%\quiddre_selftest.log`，退出码 0 表示通过。

## 已知限制

- 预览是"渲染成低清缓存再播放"，不是实时 GPU 合成：改一下参数要等缓存重建（62 秒的工程约 6 秒）
- 不支持关键帧动画、蒙版、曲线变速、多时间线嵌套
- 素材文件被移动或删除后不会自动找回：素材库会标红"文件缺失"，导出前会提示
- 语音转字幕需要先下载 Whisper 模型（约 142MB），首次使用在 AI 工具里点下载
- 只做了中文界面、中文默认字体（黑体）
- 32 位包内置 32 位 ffmpeg，包体比 64 位大（约 34MB 对 19MB）：32 位 ffmpeg 本身就被 UPX 压不动

## 更新记录

**2.1.0**
- 加：关键帧。位置 X、位置 Y、缩放、旋转、音量五条通道都能打点，每点可选缓动曲线（线性/缓入/缓出/进出），预览与成片走同一套求值代码，看到什么就出什么
- 加：关键帧落在 ffmpeg 原生机制上，不加浮层。位置走 `overlay` 表达式、旋转走 `rotate` 表达式、音量走 `volume` 逐帧求值、缩放走 `zoompan`，只是没打点的片段完全不付这份开销
- 加：按节拍切片。自己解码 PCM 算能量包络与起音点，不依赖 ffmpeg 的滤镜；给出节拍时刻，一键把片段按切点切开，切完每段的入点自动对齐
- 加：文稿剪辑。字幕从「导出的产物」变成可编辑的时间线：列全部字幕、改字即时生效、删掉一句后面自动往前补，挂在被删字幕下的子片段一并清掉
- 加：响度对齐。导出勾上后走 `loudnorm -14 LUFS`，成品响度统一，不再出现一条片子大一条片子小
- 加：硬件编码探测。NVENC / QSV / AMF 不是看编码器列表，而是真试编两帧看退出码，能用才给选项；预览始终软编，不占显存
- 加：右侧新增「动效」「文稿」两个页签，工具页加节拍区块，导出对话框加硬件编码与响度开关
- 修：整片段回传（比如只拖了位置）不再把已有关键帧抹掉

**2.0.1**
- 加：真正的单实例。桌面版在跑的时候再双击一个 `.qvd`，不再开第二个进程去写同一个包，而是把工程交给已经开着的那个窗口，窗口自己顶到最前
- 加：网页版（`--serve`）在跑时双击 `.qvd`，工程交给它在网页里打开，本地服务不会被重复启动，浏览器自动带过去，网页 2.5 秒内自己刷新到新工程
- 加：交接用一个小文件（`%APPDATA%\Quiddre Video\inbox`）走，不抢端口、不做 RPC；取走即删，启动时清空残留，不会莫名打开一堆旧工程
- 改：桌面版与网页版交接分开排队（`gui` / `serve`），两边不会抢同一个工程
- 修：`.qvd` 交接打开失败会写 `handoff.log`，不再静默

**2.0.0**
- 加：`.qvd` 单文件工程。工程与素材打成一个文件，拷走不丢素材；就是标准 ZIP，坏了自己也能解出来
- 加：双击 `.qvd` 直接打开。安装版安装时写关联，绿色版首启自动写 `HKCU\Software\Classes`，不需要管理员；卸载会清掉关联
- 加：桌面版顶栏与网页版顶栏的「存成单文件」，命令面板也有一条
- 加：编辑期间只重写工程 JSON（`ZipArchive` Update 模式），增删素材才整包重打；打包先写 `.tmp` 再替换
- 加：接口 `POST /api/pack`、`GET /api/qvd/info`；`POST /api/open` 可直接收 `.qvd` 路径
- 改：`.qvd` 解包到 `%LOCALAPPDATA%\Quiddre Video\workspace\<包名>_<哈希>`，同包复用缓存
- 改：打开工程、关闭程序时都会把改动回写进 `.qvd`

**1.9.0**
- 加：预览缓存。把整条时间线一次预渲成 480p 缓存文件，播放只播这一个文件，从根本上解决"播一会儿就卡、然后跳好几秒"。62 秒工程 6 秒渲完，5.5MB
- 加：自动重建缓存。指纹（片段/参数/效果的 SHA1 前 16 位）变了才重建，连续两次探测稳定且空闲才动手，避免边改边渲
- 加：代理媒体。素材可生成 480p 代理，`/api/file?proxy=1` 自动换成代理播放；后台任务，防重复提交
- 加：效果栈。8 种效果可叠加、可调强度、可排序，插在调色之后统一进滤镜链
- 加：四页面分工（剪辑 / 调色 / 特效 / 交付），`?page=` 可深链，工作区状态记在本地
- 加：片段连接。字幕挂到主片段下，父片段移动子片段同幅跟随；父子成环会被拒绝并提示
- 加：命令面板。`Ctrl+K` / `Ctrl+P`，24 条命令，↑↓ 选择、回车执行、模糊匹配
- 加：设置即文本。设置文件可直接改，改完热生效
- 加：交付页。工程统计、缓存状态、出片 / 工程 / 代理三块操作集中在一页
- 改：删除片段改为级联删除子孙片段，返回删除数量
- 改：32 位包内置真正的 32 位 ffmpeg，纯 32 位系统可用（体积因此涨到约 35MB）

**1.5.1**
- 修：预览画面被挤在左边一小条、右边空一大块。承载画面的控件用错了拉伸方式，等比缩放被套了两层，第二次把画面又缩窄了一半。改成由画刷统一控制等比，画面现在居中且铺满可用高度
- 修：画布比例写死 1920×1080，竖屏素材进来只能缩成中间一条、两边全黑，而且事后没法改
- 加：顶栏「画布」按钮，可随时切换 竖屏 9:16 / 竖屏 4:5 / 方形 1:1 / 横屏 16:9 / 横屏 4:3，切换后预览与导出同步生效
- 加：空项目导入竖屏素材时自动把画布切成 1080×1920，导入方形素材切成 1080×1080

**1.5.0**
- 修：播放一会儿就卡住、然后画面突然跳到后面好几秒。原因是预览按 20 秒分段，每段结束都要重新打开一次播放器，而重开一次要等四秒以上，切得越勤卡得越多。现在整条时间线一次渲染成一个代理文件，播放全程不换源，实测 74 秒工程连播 22 秒零停顿零跳帧
- 换：预览内核从 `MediaElement` 改成 `MediaPlayer` + `VideoDrawing`。`MediaElement` 依赖控件自己的渲染表面，布局没铺开时（实测 `ActualWidth` 为 0）直接打不开文件、黑屏；改成离屏绘制后不再受布局影响
- 加：打开工程后台静默预渲染整条代理，点播放基本不用等
- 加：预览代理提升到 720 宽
- 加：`--playtest:<工程目录>` 命令行自测，自动播放并统计停顿/跳帧，结果写入 `%TEMP%\quiddre_playtest.log`

**1.4.0**
- 界面按剪映的布局重排：左上角分 媒体 / 音频 / 文字 / 特效 / 转场 / 滤镜 六个标签，点开就是可点即用的面板
- 时间线片段里平铺素材缩略图，不再只是色块
- 文字面板 5 种现成样式（标题 / 副标题 / 字幕条 / 大字强调 / 白边空心），点一下加到文字轨
- 滤镜面板 9 种，选中片段点一下就套用
- 转场面板 4 种，选中片段点一下就加在开头
- 特效面板 10 项：慢动作、快进、淡入淡出、放大缩小、旋转、静音、恢复画面
- 素材丢失后可以右键「重新定位这一个」或「按文件夹批量重新定位」，按文件名自动匹配
- 素材可以右键从项目移除（时间线有引用时会先提示）
- 项目里素材缺失时，预览区直接写明丢了多少个、怎么找回

**1.3.0**
- 修：拖属性滑块时整个属性面板被反复重建，导致界面卡死跳动
- 修：文字片段和旧工程缺字段时空引用崩溃
- 修：时间线吸附完全失效（比较逻辑写错，距离恒为 0）
- 修：拖片段左边缘只能缩短不能拉长、右边缘能拉出素材长度之外
- 修：拖动播放头每次重开 MediaElement，卡顿数秒；改参数后预览不刷新
- 修：多音轨混音被 `amix` 按路数摊薄，音量越来越小
- 修：导出改帧率后异常退出不恢复工程设置
- 修：素材文件丢失时静默跳过，导出成黑屏却不报错（现在标红 + 导出前确认）
- 修：输入框里按 Delete / 空格会误删片段、误触播放
- 加：滤镜预设 9 种、转场 4 种、调色 8 参数、文字描边与底色、音频降噪与变声
- 加：自检增加"效果矩阵"，9 预设 + 4 转场 + 全参数调色 + 降噪变声逐条渲染校验


## 1.5.1 Linux 版 / 网页版

- 加：跨平台内核 `QuiddreCore`（net8.0），复用全部纯逻辑源码，Windows / Linux 一次编译
- 加：网页版编辑器（`pages/studio.html` / `studio.css` / `studio.js`），素材库、多轨时间线、属性面板、导出、AI 工具全在里面
- 加：`/api/*` 编辑器接口（工程、素材、片段、轨道、预览、导出、抽帧、AI），桌面版与网页版共用
- 加：`/api/file` 支持 HTTP Range，浏览器里的 `<video>` 才能拖动播放
- 加：`/api/frame` 单帧抽图，改完时间线立刻能看到当前位置画面
- 修复：抽帧（局部渲染）时转场淡入被重新计时导致画面全黑；淡入淡出 st 为负值让 ffmpeg 报错
- 修复：`ffmpeg` 可执行名按平台区分，并在 PATH 里解析成绝对路径
- Linux 发行包：完整版（自带 .NET，30MB）与轻量版（依赖系统 .NET 8，0.7MB）
- Linux 里用 `espeak-ng` 代替 Windows 的 `System.Speech` 做离线配音

### Linux 用法

```bash
tar -xzf QuiddreVideo-1.9.0-linux-x64.tar.gz
cd QuiddreVideo-1.9.0-linux-x64
./install.sh          # 装进应用菜单（可选）
./quiddre-video       # 启动：拉起内核 + 打开界面
```

依赖 `ffmpeg`（`sudo apt install ffmpeg`），浏览器用系统里已有的 chromium / chrome / edge / firefox。

## 许可

MIT，见 [LICENSE](LICENSE)。仅供学习与个人使用，作者不对商用后果负责。
