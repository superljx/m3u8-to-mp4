# M3U8 转 MP4

Windows x64 桌面工具。拖入本地 `.m3u8` 文件或包含 `index.m3u8` 的文件夹，选择输出位置即可合并为 MP4。直接封装 H.264 视频和 AAC 音频，也支持无声视频。

## 0.2.0 播放列表兼容性

- 支持本地 TS 和 fMP4，包括单独的初始化片段、`EXT-X-MAP`、显式及连续字节范围 `EXT-X-BYTERANGE`、`EXT-X-DISCONTINUITY` 和序号标签。
- 主播放列表按分辨率和码率从高到低检查，选择首个路径有效、文件齐全的本地媒体列表。支持用 `EXT-X-MEDIA` 关联一条独立 AAC 音轨，优先使用默认音轨。想指定画质时可直接选择含音视频的子列表。字幕和备用音轨不会写入 MP4。
- 缓存、日期、广告提示、起播位置和未知元数据不会影响整片导出。程序仅向 FFmpeg 传入经过检查的本地文件引用和必要的播放标签。出现封装警告时会额外解码校验，进度可能短暂停在 99%。
- 文件引用使用当前列表目录或子目录内的相对路径，可带 `./`、百分号编码和查询参数。只处理有 `ENDLIST` 的完整列表，暂不支持网络地址、加密、嵌套主列表、直播、缺失分片或只有部分片段的列表。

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
