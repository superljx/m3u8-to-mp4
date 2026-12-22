using System.Globalization;
using System.Text;

namespace M3u8ToMp4.Core;

internal sealed record MediaPlaylist(string Manifest, double DurationSeconds)
{
    private static readonly string[] Extensions =
        [".ts", ".m2ts", ".m4s", ".mp4", ".m4a", ".m4v", ".aac", ".cmfv", ".cmfa"];
    public static readonly string AllowedExtensions = string.Join(",", Extensions.Select(ext => ext[1..]));

    // Only emit validated local file references and playback-critical HLS directives.
    // Unknown metadata (including vendor-specific URI attributes) never reaches FFmpeg.
    public static MediaPlaylist Parse(string input, string[] lines, CancellationToken token)
    {
        var directory = Path.GetDirectoryName(input)!;
        var checkedDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { directory };
        var body = new StringBuilder();
        double? duration = null;
        var total = 0d;
        var longest = 0d;
        string? range = null;
        string? previousFile = null;
        long? previousEnd = null;
        var ended = false;
        var hasPartial = false;
        var hasMap = false;

        foreach (var line in lines)
        {
            token.ThrowIfCancellationRequested();
            if (line[0] != '#')
            {
                if (ended || duration is null)
                    throw new ConversionException("每个分片都需要 EXTINF 时长并位于 ENDLIST 之前。");
                var file = ResolveFile(line, "分片");
                body.AppendLine($"#EXTINF:{duration.Value.ToString("0.#########", CultureInfo.InvariantCulture)},");
                if (range is not null)
                {
                    var bytes = ValidateRange(range, file, previousFile == file ? previousEnd : null);
                    body.AppendLine($"#EXT-X-BYTERANGE:{bytes.Length}@{bytes.Offset}");
                    previousEnd = bytes.Offset + bytes.Length;
                }
                else previousEnd = null;
                previousFile = file;
                body.AppendLine(FileUri(file));
                longest = Math.Max(longest, duration.Value);
                total += duration.Value;
                duration = null;
                range = null;
                hasPartial = false;
                continue;
            }

            var tag = LocalPlaylist.Tag(line);
            var value = line.Length > tag.Length ? line[(tag.Length + 1)..].Trim() : "";
            switch (tag)
            {
                case "#EXTINF":
                    if (ended || duration != null ||
                        !double.TryParse(value.Split(',', 2)[0], NumberStyles.AllowDecimalPoint,
                            CultureInfo.InvariantCulture, out var seconds) || seconds <= 0 || seconds > int.MaxValue)
                        throw new ConversionException("播放列表中有无效的分片时长。");
                    duration = seconds;
                    break;
                case "#EXT-X-MAP":
                    var attrs = LocalPlaylist.Attributes(line);
                    if (!attrs.TryGetValue("URI", out var uri)) throw new ConversionException("EXT-X-MAP 缺少初始化片段路径。");
                    var init = ResolveFile(uri, "初始化片段");
                    body.Append($"#EXT-X-MAP:URI=\"{FileUri(init)}\"");
                    if (attrs.TryGetValue("BYTERANGE", out var initRange))
                    {
                        var bytes = ValidateRange(initRange, init, 0);
                        body.Append($",BYTERANGE=\"{bytes.Length}@{bytes.Offset}\"");
                    }
                    body.AppendLine();
                    hasMap = true;
                    break;
                case "#EXT-X-BYTERANGE":
                    if (range != null) throw new ConversionException("分片重复指定了 BYTERANGE。");
                    range = value;
                    break;
                case "#EXT-X-DISCONTINUITY":
                case "#EXT-X-INDEPENDENT-SEGMENTS":
                    body.AppendLine(tag);
                    break;
                case "#EXT-X-MEDIA-SEQUENCE":
                case "#EXT-X-DISCONTINUITY-SEQUENCE":
                    if (!long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var sequence))
                        throw new ConversionException($"{tag} 序号不正确。");
                    body.AppendLine($"{tag}:{sequence}");
                    break;
                case "#EXT-X-ENDLIST":
                    ended = true;
                    break;
                case "#EXT-X-KEY" when value == "METHOD=NONE":
                    break;
                case "#EXT-X-KEY" or "#EXT-X-SESSION-KEY":
                    throw new ConversionException("此版本不支持加密播放列表。");
                case "#EXT-X-STREAM-INF":
                    throw new ConversionException("此版本只支持一层主播放列表，请选择实际引用分片的媒体列表。");
                case "#EXT-X-I-FRAMES-ONLY":
                    throw new ConversionException("仅有关键帧，无法导出完整视频。");
                case "#EXT-X-SKIP" or "#EXT-X-GAP":
                    throw new ConversionException($"{tag} 表示列表有缺失内容，请提供完整分片列表。");
                case "#EXT-X-PART":
                    hasPartial = true;
                    break;
            }
        }

        if (!ended) throw new ConversionException("播放列表没有 ENDLIST 标记。请选择已经结束的点播列表。");
        if (hasPartial || duration != null || range != null || total <= 0 || !double.IsFinite(total))
            throw new ConversionException("播放列表没有完整的分片记录。");
        var header = $"#EXTM3U\n#EXT-X-VERSION:{(hasMap ? 7 : 4)}\n#EXT-X-TARGETDURATION:{(int)Math.Ceiling(longest)}\n";
        return new(header + body + "#EXT-X-ENDLIST\n", total);

        string ResolveFile(string reference, string kind)
        {
            var file = LocalPath.ResolveReference(directory, reference, kind, Extensions);
            LocalPath.CheckFile(file, $"缺少{kind}：{reference}", checkedDirectories);
            if (new FileInfo(file).Length == 0) throw new ConversionException($"{kind}是空文件：{reference}");
            return file;
        }
    }

    private static string FileUri(string file) => "file:" + file.Replace('\\', '/');

    private static (long Length, long Offset) ValidateRange(string value, string file, long? implicitOffset)
    {
        var parts = value.Split('@', 2);
        var offset = implicitOffset ?? -1;
        if (!long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var length) || length <= 0 ||
            (parts.Length == 2 && !long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out offset)) ||
            offset < 0 || length > new FileInfo(file).Length - offset)
            throw new ConversionException($"BYTERANGE 无效或超出文件范围，涉及文件 {Path.GetFileName(file)}。");
        return (length, offset);
    }
}
