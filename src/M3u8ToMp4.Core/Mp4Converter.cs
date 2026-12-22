using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace M3u8ToMp4.Core;

public enum ConversionStage { Checking, Converting, Verifying, Finalizing }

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

        var tempPath = Path.Combine(outputDirectory, $".m3u8-{Guid.NewGuid():N}.partial.mp4");
        var videoList = tempPath + ".m3u8";
        var audioList = tempPath + ".audio.m3u8";
        try
        {
            await File.WriteAllTextAsync(videoList, playlist.Video.Manifest, token);
            var separateAudio = playlist.Audio != null;
            var hasAudio = await ProbeAsync(videoList, true, !separateAudio, token);
            if (playlist.Audio is { } audio)
            {
                await File.WriteAllTextAsync(audioList, audio.Manifest, token);
                await ProbeAsync(audioList, false, true, token);
            }
            progress?.Report(new(ConversionStage.Converting, 0));
            string[] arguments =
            [
                "-hide_banner", "-loglevel", "level+warning", "-nostdin", "-nostats", "-n",
                "-abort_on", "empty_output+empty_output_stream", "-stats_period", "0.25",
                "-progress", "pipe:1", .. Input(videoList),
                .. (separateAudio ? Input(audioList) : []),
                "-map", "0:v:0", .. (separateAudio || hasAudio ? new[] { "-map", separateAudio ? "1:a:0" : "0:a:0" } : []),
                "-c", "copy", tempPath
            ];
            var highestPercent = 0d;
            var result = await RunToolAsync(_ffmpeg, arguments, line =>
            {
                if (line.StartsWith("out_time_us=", StringComparison.Ordinal) &&
                    long.TryParse(line.AsSpan("out_time_us=".Length), NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out var microseconds))
                {
                    var percent = Math.Clamp(microseconds / 10_000d / playlist.Video.DurationSeconds, 0d, 99d);
                    if (percent <= highestPercent) return;
                    highestPercent = percent;
                    progress?.Report(new(ConversionStage.Converting, percent));
                }
            }, token).ConfigureAwait(false);

            if (result.ExitCode != 0 || result.HasErrors || !File.Exists(tempPath) || new FileInfo(tempPath).Length == 0)
                throw new ConversionException("转换失败，无法生成有效的 MP4。", result.Errors);

            await VerifyOutputAsync(tempPath, playlist, separateAudio || hasAudio, token);
            // Some recorders reset transport counters between TS files. Verify the actual
            // decoded output if FFmpeg warned during remuxing, before committing the file.
            if (result.Errors.Length > 0)
            {
                progress?.Report(new(ConversionStage.Verifying, 99));
                var check = await RunToolAsync(_ffmpeg,
                    ["-nostdin", "-v", "error", "-xerror", "-protocol_whitelist", "file", "-i", tempPath,
                     "-map", "0:v:0", "-map", "0:a:0?", "-f", "null", "-"], _ => { }, token);
                if (check.ExitCode != 0 || check.Errors.Length != 0)
                    throw new ConversionException("分片拼接后音视频解码失败，请检查源文件。", check.Errors);
            }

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
            File.Delete(videoList);
            if (playlist.Audio != null) File.Delete(audioList);
        }
    }

    private static string[] Input(string playlistPath) =>
        ["-protocol_whitelist", "file", "-f", "hls", "-allowed_extensions", MediaPlaylist.AllowedExtensions, "-i", playlistPath];

    private async Task VerifyOutputAsync(string path, LocalPlaylist playlist, bool audio, CancellationToken token)
    {
        var json = new StringBuilder();
        var result = await RunToolAsync(_ffprobe,
            ["-v", "error", "-protocol_whitelist", "file", "-show_entries", "stream=codec_type,duration",
                "-of", "json", "-i", path], line => json.AppendLine(line), token);
        if (result.ExitCode != 0)
            throw new ConversionException("无法校验输出的 MP4。", result.Errors);
        using var doc = JsonDocument.Parse(json.ToString());
        var streams = doc.RootElement.GetProperty("streams").EnumerateArray().ToArray();
        CheckDuration("video", playlist.Video.DurationSeconds);
        if (audio) CheckDuration("audio", (playlist.Audio ?? playlist.Video).DurationSeconds);

        void CheckDuration(string type, double expected)
        {
            var stream = streams.FirstOrDefault(s => s.GetProperty("codec_type").GetString() == type);
            if (stream.ValueKind != JsonValueKind.Object || !stream.TryGetProperty("duration", out var value) ||
                !double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) ||
                !double.IsFinite(seconds) || seconds <= 0 || seconds < expected - Math.Max(1, expected * 0.005))
                throw new ConversionException($"输出的{(type == "video" ? "视频" : "音频")}时长不足，请检查分片是否完整。");
        }
    }

    private async Task<bool> ProbeAsync(string playlistPath, bool requireVideo, bool checkAudio, CancellationToken token)
    {
        var json = new StringBuilder();
        var result = await RunToolAsync(_ffprobe,
            ["-v", "error", "-show_entries", "stream=codec_type,codec_name", "-of", "json", .. Input(playlistPath)],
            line => json.AppendLine(line), token).ConfigureAwait(false);

        if (result.ExitCode != 0)
            throw new ConversionException("读取音视频信息失败，请检查分片和初始化文件。", result.Errors);

        using var document = JsonDocument.Parse(json.ToString());
        var streams = document.RootElement.GetProperty("streams").EnumerateArray().ToArray();
        var video = FirstCodec(streams, "video");
        var audio = FirstCodec(streams, "audio");
        if (!requireVideo && audio == null)
            throw new ConversionException("所选独立音轨中没有可用的音频。");
        if ((requireVideo && video != "h264") || (checkAudio && audio is not null && audio != "aac"))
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

    private static async Task<(int ExitCode, string Errors, bool HasErrors)> RunToolAsync(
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
        var hasErrors = false;
        var readErrors = ReadLinesAsync(process.StandardError, line =>
        {
            hasErrors |= line.Contains("[error]") || line.Contains("[fatal]") || line.Contains("[panic]");
            errors.AppendLine(line);
            if (errors.Length > 6000) errors.Remove(0, errors.Length - 6000);
        });
        await Task.WhenAll(process.WaitForExitAsync(), ReadLinesAsync(process.StandardOutput, stdout), readErrors)
            .ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return (process.ExitCode, errors.ToString().Trim(), hasErrors);
    }

    private static async Task ReadLinesAsync(StreamReader reader, Action<string> handle)
    {
        while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
            handle(line);
    }
}
