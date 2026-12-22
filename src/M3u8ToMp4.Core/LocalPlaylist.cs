using System.Globalization;
using System.Text.RegularExpressions;

namespace M3u8ToMp4.Core;

internal sealed record LocalPlaylist(MediaPlaylist Video, MediaPlaylist? Audio = null)
{
    private sealed record Variant(string Reference, long Pixels, long Bandwidth, string? AudioGroup);
    private sealed record AudioTrack(string Group, string? Reference, bool Default);
    private static readonly Regex Attribute = new(
        """\G\s*([A-Z0-9-]+)\s*=\s*(?:"([^"]*)"|([^,"]+))\s*(?:,|$)""",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    public static async Task<LocalPlaylist> ReadAsync(string input, CancellationToken token)
    {
        var path = LocalPath.Resolve(input, ".m3u8");
        if (Directory.Exists(path))
            path = Path.Combine(path, "index.m3u8");
        LocalPath.CheckFile(path, "找不到所选的 M3U8 文件。");
        var lines = await ReadLinesAsync(path, token);
        if (!lines.Any(line => Tag(line) == "#EXT-X-STREAM-INF"))
            return new(MediaPlaylist.Parse(path, lines, token));

        var variants = new List<Variant>();
        var tracks = new List<AudioTrack>();
        Dictionary<string, string>? pending = null;
        foreach (var line in lines)
        {
            token.ThrowIfCancellationRequested();
            if (line[0] != '#')
            {
                if (pending is null) throw new ConversionException("主播放列表中有未声明的子列表。");
                var resolution = pending.GetValueOrDefault("RESOLUTION")?.Split('x', 'X');
                long pixels = resolution is [var width, var height] ? (long)Number(width) * Number(height) : 0;
                variants.Add(new(line, pixels, Number(pending.GetValueOrDefault("BANDWIDTH")),
                    pending.GetValueOrDefault("AUDIO")));
                pending = null;
                continue;
            }
            switch (Tag(line))
            {
                case "#EXT-X-STREAM-INF":
                    if (pending is not null) throw new ConversionException("主播放列表缺少子列表路径。");
                    pending = Attributes(line);
                    break;
                case "#EXT-X-MEDIA":
                    var values = Attributes(line);
                    if (values.GetValueOrDefault("TYPE") == "AUDIO" && values.TryGetValue("GROUP-ID", out var group))
                        tracks.Add(new(group, values.GetValueOrDefault("URI"), values.GetValueOrDefault("DEFAULT") == "YES"));
                    break;
                case "#EXT-X-KEY" or "#EXT-X-SESSION-KEY":
                    throw new ConversionException("此版本不支持加密播放列表。");
                case "#EXTINF" or "#EXT-X-ENDLIST" or "#EXT-X-MAP" or "#EXT-X-BYTERANGE":
                    throw new ConversionException("主播放列表不能同时包含媒体分片记录。");
            }
        }
        if (pending is not null || variants.Count == 0) throw new ConversionException("主播放列表缺少子列表路径。");

        var directory = Path.GetDirectoryName(path)!;
        ConversionException? firstError = null;
        foreach (var variant in variants.OrderByDescending(v => v.Pixels).ThenByDescending(v => v.Bandwidth))
        {
            try
            {
                var video = await ReadChildAsync(variant.Reference);
                var track = tracks.Where(t => t.Group == variant.AudioGroup).OrderByDescending(t => t.Default).FirstOrDefault();
                if (variant.AudioGroup != null && track == null)
                    throw new ConversionException($"主播放列表找不到音轨组 {variant.AudioGroup}。");
                var audio = track?.Reference is { } reference ? await ReadChildAsync(reference) : null;
                return new(video, audio);
            }
            catch (ConversionException error) { firstError ??= error; }
        }
        throw firstError!;

        async Task<MediaPlaylist> ReadChildAsync(string reference)
        {
            var child = LocalPath.ResolveReference(directory, reference, "子播放列表", ".m3u8", ".m3u");
            LocalPath.CheckFile(child, $"缺少子播放列表：{Path.GetRelativePath(directory, child)}");
            return MediaPlaylist.Parse(child, await ReadLinesAsync(child, token), token);
        }
    }

    private static int Number(string? value) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : 0;

    private static async Task<string[]> ReadLinesAsync(string path, CancellationToken token)
    {
        var lines = (await File.ReadAllLinesAsync(path, token)).Select(s => s.Trim()).Where(s => s.Length > 0).ToArray();
        if (lines.Length == 0 || lines[0] != "#EXTM3U")
            throw new ConversionException("文件不是有效的 M3U8 播放列表，首行应为 #EXTM3U。");
        return lines;
    }

    internal static string Tag(string line) => line.Split(':', 2)[0];

    internal static Dictionary<string, string> Attributes(string line)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var offset = line.IndexOf(':') + 1;
        while (offset > 0 && offset < line.Length)
        {
            var match = Attribute.Match(line, offset);
            if (!match.Success || !values.TryAdd(match.Groups[1].Value,
                    match.Groups[2].Success ? match.Groups[2].Value : match.Groups[3].Value.Trim()))
                throw new ConversionException($"{Tag(line)} 的属性格式不正确。");
            offset += match.Length;
        }
        if (values.Count == 0) throw new ConversionException($"{Tag(line)} 缺少属性。");
        return values;
    }
}
