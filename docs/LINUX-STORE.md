# Quiddre Video 上架 Linux 应用商店：现状与操作清单

本文件对应 2.5.3。仓库里该准备的都准备了，**真正提交要用的账号是用户自己的**，所以这里写清"已经做完什么、还差哪一步、卡在谁手上"。

## 一、已经能直接交付的形态（不需要任何商店账号）

| 形态 | 文件 | 体积 | 适用 |
| --- | --- | --- | --- |
| Debian/Ubuntu 安装包（自带 .NET 8） | `QuiddreVideo-2.5.3-linux-x64.deb` | 26.6 MB | Ubuntu / Debian / 深度 / 麒麟 / 统信 |
| 同上，tar.gz 绿色版 | `QuiddreVideo-2.5.3-linux-x64.tar.gz` | 33.0 MB | 任何发行版，解压即用 |
| 轻量 deb（用系统 dotnet-runtime-8.0） | `…-lite.deb` | 317 KB | 已装 .NET 8 的机器 |
| 轻量 tar.gz | `…-lite.tar.gz` | 348 KB | 同上 |
| AppImage（单文件，免安装） | `QuiddreVideo-2.5.3-linux-x86_64.AppImage` | 34.2 MB | 所有发行版，双击即跑 |

装好之后系统里会出现：`/usr/bin/quiddre-video`、应用菜单项、`application/x-quiddre-video` 文件类型（双击 `.qvd` 直接进编辑器）、8 档图标、AppStream 元数据。

## 二、包体与依赖口径

- 主包名 `quiddre-video`，轻量版 `quiddre-video-lite`；`quiddre-video` 带 `Provides/Conflicts/Replaces: quiddre-video-full`，老机器（装过 `-full` 的）能原地升级过来。
- 主包 `Depends: ffmpeg`：不带自己的 ffmpeg/libav*，避免 GPL 再分发争议，也压体积。
- `Recommends: fonts-noto-cjk, xdg-utils, espeak-ng`：中文界面不缺字、能开浏览器、中文配音可用；这三个缺了也能跑。
- 轻量包 `Depends: dotnet-runtime-8.0, ffmpeg, …`：体积最小，前提是系统有 .NET 8。

## 三、Flatpak / Flathub

配方：`linux/flatpak/org.quiddre.QuiddreVideo.yml`（另有启动脚本 `quiddre-video.sh`）。

已写好：runtime `org.freedesktop.Platform 23.08` + `Sdk.Extension.dotnet8`、`ffmpeg-full` 扩展、finish-args（`home`、`/media`、`/run/media` 读写）、`dotnet publish --self-contained` 到 `/app/lib/quiddre-video`、装 desktop/metainfo/mime/图标。

状态：**commit 已填成 v2.5.3 的提交号**，但本机装不上 `flatpak-builder`（apt 源不通），没法本地 `flatpak-builder --repo` 验证，需要在一台能装 flatpak 的机器上跑一次再提。

提交步骤（要用户的 GitHub 账号）：

1. fork `flathub/flathub`，从 `new-pr` 分支拉一个分支。
2. 把 `linux/flatpak/org.quiddre.QuiddreVideo.yml` 放到仓库根，改名为 `org.quiddre.QuiddreVideo.yml`（Flathub 要求仓库根一个 app 一个 manifest）。
3. 本地 `flatpak-builder --force-clean --repo=repo build org.quiddre.QuiddreVideo.yml` 过一遍，再 `flatpak build-export`。
4. 提 PR，标题 `Add org.quiddre.QuiddreVideo`；审查机器人会查：id 与 desktop 文件 `StartupWMClass` 一致、metainfo 有 release 记录、截图可访问、权限说明、`flathub.json` 是否要限架构。
5. 过审后每次发版只需要改 manifest 里的 `tag`/`commit` 提 PR。

已知要注意的点：
- Flathub 只接受**能重新构建**的源码，`commit:` 必须指向真实提交（现在就指 v2.5.3）。
- 沙箱里没有系统的 `xdg-open` 之外的浏览器，`--browser` 走 `$BROWSER`/`gio open`，Flatpak 环境里 `gio open` 会把地址交给宿主机默认浏览器，这条已经在 `Program.cs` 里做了降级链。
- 首帧截图必须能公网访问：`docs/screenshots/*.png` 走 `raw.githubusercontent.com`。

## 四、Snap Store

配方：`linux/snap/snapcraft.yaml` + `linux/snap/make-payload.sh`（先 `dotnet publish` 出目录，再 `plugin: dump` 吃 `payload/`）。

状态：`confinement: classic`（沙箱内跑 .NET + ffmpeg 子进程最省事）。本机没有 `snapcraft`，无法本地 `snapcraft pack`。

提交步骤（要用户的 Ubuntu One 账号）：

1. `snapcraft login`（Ubuntu One 账号 + 开启双因素）。
2. `snapcraft register quiddre-video`（名字一旦占住不能改；`quiddre-video` 若被占，用 `quiddre-video-lzm`）。
3. `bash linux/snap/make-payload.sh && snapcraft pack`。
4. `snapcraft upload --release=stable QuiddreVideo_2.5.3_amd64.snap`。
5. 想上 `stable` 渠道要过人工审核（classic  confinement 会被问为什么不用 strict）：回答里说明"需要调用系统 ffmpeg 与用户任意目录的视频文件"，并把 strict 版的 plugs 清单（配方注释里有）作为备选。

## 五、深度 / UOS（deepin、统信）、麒麟

这两家应用商店收的是 deb，格式与我们已产出的主包一致，但各有各的提交后台：

- 深度商店：`https://appstore.deepin.org` 开发者后台，实名 + 应用截图 + deb + 更新说明；审核会跑 `lintian` 级别的检查，我们的包已按 Debian 规范放了 desktop/metainfo/mime/postinst。
- 统信 UOS：`https://dev.uniontech.com` 开发者认证，需企业或个人实名，提交 deb + 兼容性测试报告。
- 麒麟：`https://www.kylinos.cn` 开发者入口，同样要实名与适配测试。

需要用户在后台注册并完成实名，这一步没有账号做不了；包本身可以直接传现有的 `QuiddreVideo-2.5.3-linux-x64.deb`。

## 六、AppImage 分发（最快的"上商店"替代路线）

AppImage 已构建通过并实测可跑（`APPIMAGE_EXTRACT_AND_RUN=1` 无需 FUSE 也能起）。分发渠道：

1. GitHub Release 直接挂（已做）。
2. `appimage.github.io`：提 PR 加一条应用条目（一个 YAML + 图标 + 下载地址），合并后进 AppImageHub 目录，很多发行版用户就从这里找软件。
3. 自建下载页（`quiddre-site`）挂 AppImage，配 `chmod +x` 说明。

已知限制：AppImage 需要 FUSE2，新发行版（Ubuntu 24.04+）默认不带，所以下载页上要写一句 `--appimage-extract-and-run` 的绕法。

## 七、上架前还差的事

1. 在一台能装 `flatpak-builder` / `snapcraft` 的机器上各跑一次构建（本机 apt 源 503，装不上）。
2. `desktop-file-validate` 与 `appstreamcli validate --pedantic` 各过一遍（同样受 apt 源影响，可用 `appstreamcli` 的静态版或在那台机器上跑）。
3. 商店要用的宣传图：512×512 图标已有（`linux/icons/quiddre-video-512.png`），横幅（1024×500）还没有。
4. 隐私说明：本软件不联网、不上传任何数据（除用户主动使用的 AI 接口），上架表单里按此填写。
