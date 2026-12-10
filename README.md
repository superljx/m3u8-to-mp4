# M3U8 转 MP4

Windows 11 x64 桌面工具。导入本地 `.m3u8` 和它引用的 TS 分片，直接封装为 MP4，保留视频和音频编码。

支持单画质、未加密、已结束的点播媒体列表，也可直接打开仅引用一个本地媒体列表的主播放列表。播放列表与分片之间使用相对路径，引用的文件须位于当前列表目录或它的子目录内。视频须为 H.264，音频须为 AAC 或无音轨。包含多个画质时，请直接选择对应的子列表。远程分片、网络共享、直播、独立音轨合并和自动重编码暂不支持。

## 开发和运行

需要 .NET 10 SDK。首次准备 FFmpeg 时需要联网，运行应用及转换不需要联网。下载脚本使用固定的 Windows x64 LGPL 构建并校验 SHA-256。

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/Get-FFmpeg.ps1
dotnet run --project src/M3u8ToMp4.App
```

选择或拖入 `sample/index.m3u8`，选择输出文件后点击「开始转换」。如果转换失败，可展开「查看详细错误」。取消不会保留未完成的 MP4，目标文件如果已存在则需要换一个名字。

开发时也可将 `M3U8_FFMPEG_DIR` 环境变量设为现有 `ffmpeg.exe` 与 `ffprobe.exe` 所在的目录。

## 验证和发布

```powershell
dotnet build -c Release
dotnet run -c Release --project tests/M3u8ToMp4.SmokeTests -- tools/ffmpeg/win-x64 sample/index.m3u8
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/Publish-Portable.ps1
```

单文件产物为 `artifacts/M3U8-to-MP4.exe`。双击即可运行，Windows x64 用户不需要单独安装 .NET 或 FFmpeg。首次启动会把需要的文件解包到用户缓存，转换过程不需要联网。

还可以发布便于查看和更换依赖的 ZIP 文件：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/Publish.ps1
```

发布目录 `artifacts/M3U8-to-MP4-win-x64` 包含自包含可执行文件和 FFmpeg 组件。解压 ZIP 后运行 `M3u8ToMp4.App.exe`，并保留其同目录文件。FFmpeg 的许可证及构建来源记录在 `ffmpeg` 子目录；公开再分发前应根据具体构建核对许可证和对应源码的提供方式。

界面在 `src/M3u8ToMp4.App`，播放列表校验、进度解析和转换流程在 `src/M3u8ToMp4.Core`。
