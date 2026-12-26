# Quiddre Video

说明、下载、更新记录都以仓库根目录的 [README.md](../README.md) 为准，本文件只留工程内的编译入口与主要文件，避免两份文档各说各话、版本号对不上。

## 编译

```bash
cd QuiddreVideo
dotnet build                    # 桌面版（WPF，Windows）
dotnet publish -c Release -r win-x64 --self-contained true -o publish        # 完整版
dotnet publish -c Release -r win-x64 --self-contained false -o publish-lite  # 轻量版
```

32 位构建在 `QX86\`，同一份源码，`dotnet build QX86\QuiddreVideo.csproj`。

`QuiddreCore\` 是与界面无关的核心，Linux 包只带它；ffmpeg 在 `tools\`（32 位那份在 `tools\x86\`）。

## 主要文件

- `ApiServer.cs` — HTTP 服务与全部 `/api/*` 路由
- `EditorApi.cs` — 编辑命令实现、状态快照
- `GraphBuilder.cs` — 滤镜图（叠放、特效、混合模式）
- `SeqRenderer.cs` — 复合片段（嵌套时间线）的打包、渲染、拆包
- `PreviewCache.cs` — 6 秒分段预览缓存
- `MainWindow.xaml.cs` / `TimelineView.cs` — 桌面界面与时间线
- `pages\` — 网页版界面
