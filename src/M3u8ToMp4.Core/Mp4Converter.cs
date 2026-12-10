using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace M3u8ToMp4.Core;

public enum ConversionStage { Checking, Converting, Finalizing }

public sealed record ConversionProgress(ConversionStage Stage, double? Percent = null);

public sealed class Mp4Converter
{
    private readonly string _ffmpeg;
    private readonly string _ffprobe;

    public Mp4Converter(string toolDirectory)
    {
        _ffmpeg = Path.GetFullPath(Path.Combine(toolDirectory, "ffmpeg.exe"));
        _ffprobe = Path.GetFullPath(Path.Combine(toolDirectory, "ffprobe.exe"));
    }

    public async Task ConvertAsync(string input, string output,
        IProgress<ConversionProgress>? progress = null, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        progress?.Report(new(ConversionStage.Checking));
        var playlist = await LocalPlaylist.ReadAsync(input, token).ConfigureAwait(false);
        var outputPath = LocalPath.Resolve(output, ".mp4");
        var outputDirectory = Path.GetDirectoryName(outputPath)!;
        try { LocalPath.CheckNoReparsePoints(outputDirectory); }
        catch (IOException error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new ConversionException("输出目录不存在。");
        }
        if (!Directory.Exists(outputDirectory))
            throw new ConversionException("输出目录不存在。");
        if (Path.Exists(outputPath))
            throw new ConversionException("目标文件已存在，请选择其他文件名。");
        if (!File.Exists(_ffmpeg) || !File.Exists(_ffprobe))
            throw new ConversionException("缺少 FFmpeg 组件。请在开发目录运行 scripts/Get-FFmpeg.ps1，或重新解压完整应用包。");

        var audio = await ProbeAsync(playlist.Path, token).ConfigureAwait(false);
        var tempPath = Path.Combine(outputDirectory, $".m3u8-{Guid.NewGuid():N}.partial.mp4");
        try
        {
            progress?.Report(new(ConversionStage.Converting, 0));
            string[] arguments =
            [
                "-hide_banner", "-loglevel", "error", "-nostdin", "-nostats", "-n", "-xerror",
                "-abort_on", "empty_output+empty_output_stream", "-stats_period", "0.25",
                "-progress", "pipe:1", "-protocol_whitelist", "file", "-f", "hls", "-i", playlist.Path,
                "-map", "0:v:0", .. (audio ? new[] { "-map", "0:a:0" } : []),
                "-c", "copy", tempPath
            ];
            var highestPercent = 0d;
            var result = await RunToolAsync(_ffmpeg, arguments, line =>
            {
                if (line.StartsWith("out_time_us=", StringComparison.Ordinal) &&
                    long.TryParse(line.AsSpan("out_time_us=".Length), NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out var microseconds))
                {
                    var percent = Math.Clamp(microseconds / 10_000d / playlist.DurationSeconds, 0d, 99d);
                    if (percent <= highestPercent) return;
                    highestPercent = percent;
                    progress?.Report(new(ConversionStage.Converting, percent));
                }
            }, token).ConfigureAwait(false);

            if (result.ExitCode != 0 || !File.Exists(tempPath) || new FileInfo(tempPath).Length == 0)
                throw new ConversionException("转换失败，无法生成有效的 MP4。", result.Errors);

            progress?.Report(new(ConversionStage.Finalizing, 99));
            token.ThrowIfCancellationRequested();
            try
            {
                File.Move(tempPath, outputPath, overwrite: false);
            }
            catch (IOException) when (Path.Exists(outputPath))
            {
                throw new ConversionException("目标文件已存在，请选择其他文件名。");
            }
        }
        finally
        {
            File.Delete(tempPath);
        }
    }

    private async Task<bool> ProbeAsync(string playlistPath, CancellationToken token)
    {
        var json = new StringBuilder();
        var result = await RunToolAsync(_ffprobe,
            ["-v", "error", "-protocol_whitelist", "file", "-f", "hls", "-show_entries",
                "stream=codec_type,codec_name", "-of", "json", "-i", playlistPath],
            line => json.AppendLine(line), token).ConfigureAwait(false);

        if (result.ExitCode != 0)
            throw new ConversionException("读取音视频信息失败，请检查 TS 分片是否可以正常播放。", result.Errors);

        using var document = JsonDocument.Parse(json.ToString());
        var streams = document.RootElement.GetProperty("streams").EnumerateArray().ToArray();
        var video = FirstCodec(streams, "video");
        var audio = FirstCodec(streams, "audio");
        if (video != "h264" || (audio is not null && audio != "aac"))
            throw new ConversionException(
                $"此版本只支持 H.264 视频及 AAC 音频（也可无声）。检测到：视频 {video ?? "无"}，音频 {audio ?? "无"}。");

        return audio is not null;
    }

    private static string? FirstCodec(JsonElement[] streams, string type)
    {
        foreach (var stream in streams)
            if (stream.TryGetProperty("codec_type", out var streamType) && streamType.GetString() == type)
                return stream.TryGetProperty("codec_name", out var codec) ? codec.GetString() ?? "未知" : "未知";
        return null;
    }

    private static async Task<(int ExitCode, string Errors)> RunToolAsync(
        string executable, IEnumerable<string> arguments, Action<string> stdout, CancellationToken token)
    {
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);

        token.ThrowIfCancellationRequested();
        using var process = Process.Start(start)!;
        using var killOnCancellation = token.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) when (process.HasExited) { }
        });

        var errors = new StringBuilder();
        var readErrors = ReadLinesAsync(process.StandardError, line =>
        {
            errors.AppendLine(line);
            if (errors.Length > 6000) errors.Remove(0, errors.Length - 6000);
        });
        await Task.WhenAll(process.WaitForExitAsync(), ReadLinesAsync(process.StandardOutput, stdout), readErrors)
            .ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return (process.ExitCode, errors.ToString().Trim());
    }

    private static async Task ReadLinesAsync(StreamReader reader, Action<string> handle)
    {
        while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
            handle(line);
    }
}
