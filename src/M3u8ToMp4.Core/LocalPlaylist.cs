using System.Globalization;

namespace M3u8ToMp4.Core;

internal sealed record LocalPlaylist(string Path, double DurationSeconds)
{
    private static readonly HashSet<string> SupportedTags =
    [
        "#EXT-X-VERSION", "#EXT-X-TARGETDURATION", "#EXT-X-MEDIA-SEQUENCE",
        "#EXT-X-PLAYLIST-TYPE", "#EXT-X-INDEPENDENT-SEGMENTS", "#EXT-X-PROGRAM-DATE-TIME"
    ];

    public static async Task<LocalPlaylist> ReadAsync(string input, CancellationToken token)
    {
        var path = LocalPath.Resolve(input, ".m3u8");
        LocalPath.CheckFile(path, "找不到所选的 M3U8 文件。");
        var directory = System.IO.Path.GetDirectoryName(path)!;
        var checkedDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { directory };

        using var reader = File.OpenText(path);
        if (await reader.ReadLineAsync(token).ConfigureAwait(false) != "#EXTM3U")
            throw new ConversionException("文件不是有效的 M3U8 播放列表：首行应为 #EXTM3U。");

        var totalSeconds = 0d;
        double? nextDuration = null;
        var ended = false;
        while (await reader.ReadLineAsync(token).ConfigureAwait(false) is { } raw)
        {
            token.ThrowIfCancellationRequested();
            var line = raw.Trim();
            if (line.Length == 0) continue;

            if (line[0] != '#')
            {
                if (ended || nextDuration is null)
                    throw new ConversionException("播放列表格式不正确：分片应紧跟 EXTINF，且位于 ENDLIST 之前。");

                ValidateSegment(directory, line, checkedDirectories);
                totalSeconds += nextDuration.Value;
                nextDuration = null;
                continue;
            }

            var colon = line.IndexOf(':');
            var tag = colon < 0 ? line : line[..colon];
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
            else if (tag.StartsWith("#EXT-X-", StringComparison.Ordinal) && !SupportedTags.Contains(tag))
            {
                var reason = tag switch
                {
                    "#EXT-X-KEY" or "#EXT-X-SESSION-KEY" => "此版本不支持加密播放列表。",
                    "#EXT-X-STREAM-INF" or "#EXT-X-I-FRAME-STREAM-INF" or "#EXT-X-MEDIA"
                        => "此版本不支持主播放列表，请选择对应画质的媒体播放列表。",
                    _ => $"此版本不支持播放列表特性：{tag}。"
                };
                throw new ConversionException(reason);
            }
        }

        if (!ended)
            throw new ConversionException("播放列表没有 ENDLIST 标记。请选择已经结束的点播列表。");
        if (nextDuration is not null || totalSeconds <= 0 || !double.IsFinite(totalSeconds))
            throw new ConversionException("播放列表没有完整的分片记录。");

        return new LocalPlaylist(path, totalSeconds);
    }

    private static void ValidateSegment(string directory, string relative, HashSet<string> checkedDirectories)
    {
        if (System.IO.Path.IsPathRooted(relative) || relative.AsSpan().ContainsAny('%', '#', ':') ||
            relative.Split(['/', '\\']).Any(part =>
                part is "" or "." or ".." || part.TrimEnd(' ', '.') != part ||
                part.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0))
        {
            throw new ConversionException(
                $"分片必须是播放列表目录内的本地相对路径：{relative}");
        }

        if (!string.Equals(System.IO.Path.GetExtension(relative), ".ts", StringComparison.OrdinalIgnoreCase))
            throw new ConversionException($"此版本只支持本地 .ts 分片：{relative}");

        var path = System.IO.Path.GetFullPath(System.IO.Path.Combine(directory, relative));
        LocalPath.CheckFile(path, $"缺少分片：{relative}", checkedDirectories);
        if (new FileInfo(path).Length == 0)
            throw new ConversionException($"分片是空文件：{relative}");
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
