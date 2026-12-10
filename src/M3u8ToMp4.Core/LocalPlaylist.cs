using System.Globalization;

namespace M3u8ToMp4.Core;

internal sealed record LocalPlaylist(string Path, double DurationSeconds)
{
    private static readonly HashSet<string> MediaTags =
    [
        "#EXT-X-TARGETDURATION", "#EXT-X-MEDIA-SEQUENCE", "#EXT-X-PLAYLIST-TYPE",
        "#EXT-X-PROGRAM-DATE-TIME"
    ];

    public static async Task<LocalPlaylist> ReadAsync(string input, CancellationToken token)
    {
        var path = LocalPath.Resolve(input, ".m3u8");
        LocalPath.CheckFile(path, "找不到所选的 M3U8 文件。");
        return await ReadPlaylistAsync(path, allowMaster: true, token).ConfigureAwait(false);
    }

    private static async Task<LocalPlaylist> ReadPlaylistAsync(string path, bool allowMaster, CancellationToken token)
    {
        var directory = System.IO.Path.GetDirectoryName(path)!;
        var checkedDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { directory };

        using var reader = File.OpenText(path);
        if (await reader.ReadLineAsync(token).ConfigureAwait(false) != "#EXTM3U")
            throw new ConversionException("文件不是有效的 M3U8 播放列表：首行应为 #EXTM3U。");

        var totalSeconds = 0d;
        double? nextDuration = null;
        var ended = false;
        var sawMediaTag = false;
        var expectsVariant = false;
        string? variantPath = null;
        while (await reader.ReadLineAsync(token).ConfigureAwait(false) is { } raw)
        {
            token.ThrowIfCancellationRequested();
            var line = raw.Trim();
            if (line.Length == 0) continue;

            if (line[0] != '#')
            {
                if (expectsVariant)
                {
                    variantPath = ResolveLocalReference(directory, line, ".m3u8", "子播放列表");
                    expectsVariant = false;
                    continue;
                }
                if (ended || nextDuration is null)
                    throw new ConversionException("播放列表格式不正确：分片应紧跟 EXTINF，且位于 ENDLIST 之前。");

                ValidateSegment(directory, line, checkedDirectories);
                totalSeconds += nextDuration.Value;
                nextDuration = null;
                continue;
            }

            var colon = line.IndexOf(':');
            var tag = colon < 0 ? line : line[..colon];
            if (expectsVariant && tag.StartsWith("#EXT", StringComparison.Ordinal))
                throw new ConversionException("主播放列表缺少对应的子播放列表路径。");
            if (tag is "#EXT-X-VERSION" or "#EXT-X-INDEPENDENT-SEGMENTS")
                continue;

            if (tag == "#EXT-X-STREAM-INF")
            {
                if (!allowMaster)
                    throw new ConversionException("此版本只支持一层主播放列表，请选择实际引用 TS 分片的媒体播放列表。");
                if (sawMediaTag)
                    throw new ConversionException("播放列表格式不正确：主播放列表不能同时包含分片记录。");
                if (variantPath is not null)
                    throw new ConversionException("主播放列表包含多个画质，请直接选择想转换的子播放列表。");
                if (colon < 0 || colon == line.Length - 1)
                    throw new ConversionException("主播放列表中的 EXT-X-STREAM-INF 格式不正确。");
                expectsVariant = true;
                continue;
            }

            if (tag == "#EXTINF" || tag is "#EXT-X-KEY" or "#EXT-X-ENDLIST" || MediaTags.Contains(tag))
            {
                if (variantPath is not null)
                    throw new ConversionException("播放列表格式不正确：主播放列表不能同时包含分片记录。");
                sawMediaTag = true;
            }

            if (tag == "#EXTINF")
            {
                var comma = line.IndexOf(',', colon + 1);
                if (ended || nextDuration is not null || colon < 0 || comma < 0 ||
                    !double.TryParse(line.AsSpan(colon + 1, comma - colon - 1), NumberStyles.Number,
                        CultureInfo.InvariantCulture, out var seconds) ||
                    !double.IsFinite(seconds) || seconds <= 0)
                    throw new ConversionException("播放列表中有无效的分片时长。");
                nextDuration = seconds;
            }
            else if (line == "#EXT-X-ENDLIST")
            {
                ended = true;
            }
            else if (tag == "#EXT-X-KEY" && colon >= 0 && line[(colon + 1)..] == "METHOD=NONE")
            {
                continue;
            }
            else if (tag.StartsWith("#EXT-X-", StringComparison.Ordinal) && !MediaTags.Contains(tag))
            {
                var reason = tag switch
                {
                    "#EXT-X-KEY" or "#EXT-X-SESSION-KEY" => "此版本不支持加密播放列表。",
                    "#EXT-X-MEDIA" => "此版本不支持通过主播放列表合并独立音轨、字幕或其他媒体轨道。",
                    "#EXT-X-I-FRAME-STREAM-INF" => "此版本不支持仅含关键帧的播放列表。",
                    _ => $"此版本不支持播放列表特性：{tag}。"
                };
                throw new ConversionException(reason);
            }
        }

        if (expectsVariant)
            throw new ConversionException("主播放列表缺少对应的子播放列表路径。");
        if (variantPath is not null)
        {
            LocalPath.CheckFile(variantPath, $"缺少子播放列表：{System.IO.Path.GetRelativePath(directory, variantPath)}",
                checkedDirectories);
            return await ReadPlaylistAsync(variantPath, allowMaster: false, token).ConfigureAwait(false);
        }

        if (!ended)
            throw new ConversionException("播放列表没有 ENDLIST 标记。请选择已经结束的点播列表。");
        if (nextDuration is not null || totalSeconds <= 0 || !double.IsFinite(totalSeconds))
            throw new ConversionException("播放列表没有完整的分片记录。");

        return new LocalPlaylist(path, totalSeconds);
    }

    private static void ValidateSegment(string directory, string relative, HashSet<string> checkedDirectories)
    {
        var path = ResolveLocalReference(directory, relative, ".ts", "分片");
        LocalPath.CheckFile(path, $"缺少分片：{relative}", checkedDirectories);
        if (new FileInfo(path).Length == 0)
            throw new ConversionException($"分片是空文件：{relative}");
    }

    private static string ResolveLocalReference(string directory, string relative, string extension, string kind)
    {
        if (System.IO.Path.IsPathRooted(relative) || relative.AsSpan().ContainsAny('%', '#', ':') ||
            relative.Split(['/', '\\']).Any(part =>
                part is "" or "." or ".." || part.TrimEnd(' ', '.') != part ||
                part.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0))
        {
            throw new ConversionException(
                $"{kind}必须是播放列表目录内的本地相对路径：{relative}");
        }

        if (!string.Equals(System.IO.Path.GetExtension(relative), extension, StringComparison.OrdinalIgnoreCase))
            throw new ConversionException($"此版本只支持本地 {extension} {kind}：{relative}");

        return System.IO.Path.GetFullPath(System.IO.Path.Combine(directory, relative));
    }
}

internal static class LocalPath
{
    public static void CheckFile(string path, string missingMessage, HashSet<string>? checkedDirectories = null)
    {
        try { CheckNoReparsePoints(path, checkedDirectories); }
        catch (IOException error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new ConversionException(missingMessage);
        }
        if (!File.Exists(path)) throw new ConversionException(missingMessage);
    }

    public static string Resolve(string value, string extension)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new ConversionException($"请选择有效的 {extension} 文件路径。");

        var path = System.IO.Path.GetFullPath(value);
        if (!string.Equals(System.IO.Path.GetExtension(path), extension, StringComparison.OrdinalIgnoreCase))
            throw new ConversionException($"文件扩展名应为 {extension}。");
        var root = System.IO.Path.GetPathRoot(path)!;
        if (OperatingSystem.IsWindows() &&
            (root.Length != 3 || root[1] != ':' || new DriveInfo(root).DriveType == DriveType.Network))
            throw new ConversionException("请选择本机磁盘上的路径。此版本不支持网络共享。");

        return path;
    }

    public static void CheckNoReparsePoints(string path, HashSet<string>? checkedDirectories = null)
    {
        if (checkedDirectories?.Contains(path) == true) return;
        var parent = System.IO.Path.GetDirectoryName(path);
        if (parent is not null)
            CheckNoReparsePoints(parent, checkedDirectories);
        var attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReparsePoint) != 0)
            throw new ConversionException($"此版本不支持符号链接、目录联接或云占位路径：{path}");
        if ((attributes & FileAttributes.Directory) != 0)
            checkedDirectories?.Add(path);
    }
}
