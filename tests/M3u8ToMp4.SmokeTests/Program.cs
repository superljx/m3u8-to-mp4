using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using M3u8ToMp4.Core;

if (args is [var toolPath, "--convert", var inputPath, var outputPath])
{
    try
    {
        await new Mp4Converter(toolPath).ConvertAsync(inputPath, outputPath);
        Console.WriteLine($"Exported: {Path.GetFullPath(outputPath)}");
        return 0;
    }
    catch (ConversionException error)
    {
        Console.Error.WriteLine(error.Message);
        Console.Error.WriteLine(error.Diagnostic);
        return 1;
    }
}

if (args.Length is < 2 or > 3)
{
    Console.Error.WriteLine("Usage: SmokeTests <ffmpeg-bin-dir> <sample/index.m3u8> [sample-output.mp4]");
    Console.Error.WriteLine("       SmokeTests <ffmpeg-bin-dir> --convert <input.m3u8> <output.mp4>");
    return 2;
}

var toolDirectory = Path.GetFullPath(args[0]);
var source = Path.GetFullPath(args[1]);
var converter = new Mp4Converter(toolDirectory);
var scratch = Directory.CreateTempSubdirectory("m3u8-smoke-");
var unicodeFolder = Directory.CreateDirectory(Path.Combine(scratch.FullName, "中文 目录"));
try
{
    var sampleOutput = args.Length == 3 ? Path.GetFullPath(args[2]) : Path.Combine(scratch.FullName, "sample.mp4");
    Directory.CreateDirectory(Path.GetDirectoryName(sampleOutput)!);
    var updates = new List<ConversionProgress>();
    await converter.ConvertAsync(source, sampleOutput, new CallbackProgress(updates.Add));
    var duration = await VerifyMp4Async(sampleOutput);
    Assert(duration is > 4 and < 6, "Unexpected duration for the supplied fixture.");
    Assert(updates.Any(p => p.Stage == ConversionStage.Converting && p.Percent > 0), "No progress from FFmpeg.");
    Console.WriteLine($"PASS supplied sample: H.264/AAC, {duration:0.000}s, {new FileInfo(sampleOutput).Length} bytes");

    var sampleText = await File.ReadAllTextAsync(source);
    var originalSegment = File.ReadLines(source).First(line => line.EndsWith(".ts", StringComparison.OrdinalIgnoreCase));
    var segmentFile = Path.Combine(Path.GetDirectoryName(source)!, originalSegment);
    File.Copy(segmentFile, Path.Combine(unicodeFolder.FullName, "分片 01.ts"));
    var unicodeList = Path.Combine(scratch.FullName, "点播 样片.m3u8");
    await File.WriteAllTextAsync(unicodeList, sampleText.Replace(originalSegment, "中文 目录/分片 01.ts"));
    var unicodeOutput = Path.Combine(scratch.FullName, "输出 文件.mp4");
    await converter.ConvertAsync(unicodeList, unicodeOutput);
    Assert(Math.Abs(await VerifyMp4Async(unicodeOutput) - duration) < 0.05, "Unicode path output differs in duration.");
    Console.WriteLine("PASS Unicode and spaces in playlist, fragment and output paths");

    const string streamTag = "#EXT-X-STREAM-INF:BANDWIDTH=500000,RESOLUTION=1920x1080\n";
    var master = Path.Combine(scratch.FullName, "master.m3u8");
    var masterOutput = Path.Combine(scratch.FullName, "master.mp4");
    var child = Path.Combine(unicodeFolder.FullName, "子列表.m3u8");
    await File.WriteAllTextAsync(child, sampleText.Replace(originalSegment, "分片 01.ts"));
    await WriteMasterAsync("中文 目录/子列表.m3u8\n");
    await converter.ConvertAsync(master, masterOutput);
    Assert(Math.Abs(await VerifyMp4Async(masterOutput) - duration) < 0.05, "Master playlist exported the wrong media.");
    Console.WriteLine("PASS single local variant resolves fragments relative to its child playlist");

    var invalidOutput = Path.Combine(scratch.FullName, "invalid.mp4");
    await WriteMasterAsync("https://example.invalid/media.m3u8\n");
    await ExpectErrorAsync(master, invalidOutput, "子播放列表必须是");
    await WriteMasterAsync("不存在.m3u8\n");
    await ExpectErrorAsync(master, invalidOutput, "缺少子播放列表：不存在.m3u8");
    await WriteMasterAsync("master.m3u8\n");
    await ExpectErrorAsync(master, invalidOutput, "只支持一层主播放列表");
    await WriteMasterAsync($"中文 目录/子列表.m3u8\n{streamTag}另一画质.m3u8\n");
    await ExpectErrorAsync(master, invalidOutput, "包含多个画质");
    Assert(!File.Exists(invalidOutput), "A rejected master playlist created an output file.");
    Console.WriteLine("PASS remote, missing, nested and multiple variants are rejected");

    var multiList = Path.Combine(scratch.FullName, "multi.m3u8");
    var multiOutput = Path.Combine(scratch.FullName, "multi.mp4");
    using (var mux = StartTool("ffmpeg.exe",
        ["-v", "error", "-nostdin", "-stream_loop", "1", "-i", segmentFile, "-map", "0:v:0", "-an",
         "-c", "copy", "-hls_time", "3", "-hls_playlist_type", "vod", "-hls_segment_filename",
         Path.Combine(scratch.FullName, "multi-%02d.ts"), multiList]))
    {
        var muxOutput = await mux.StandardOutput.ReadToEndAsync();
        await mux.WaitForExitAsync();
        Assert(mux.ExitCode == 0, $"Could not produce multi-fragment fixture: {muxOutput}");
    }
    Assert(File.ReadLines(multiList).Count(line => line.StartsWith("#EXTINF:")) >= 2,
        "Expected a playlist with several fragments.");
    await converter.ConvertAsync(multiList, multiOutput);
    var multiDuration = await VerifyMp4Async(multiOutput, hasAudio: false);
    Assert(Math.Abs(multiDuration - 2 * duration) < 0.2, "Multi-fragment export is incomplete.");
    Console.WriteLine("PASS several TS fragments are joined without requiring an audio track");

    await ExpectRejectedAsync("missing", "index/missing.ts", "缺少分片：index/missing.ts");
    Assert(!File.Exists(invalidOutput), "Missing segment created an output file.");
    Console.WriteLine("PASS missing fragment names the file and creates no output");

    await ExpectRejectedAsync("remote", "https://example.invalid/seg.ts", "本地相对路径");
    await ExpectRejectedAsync("traversal", "../outside.ts", "本地相对路径");
    Console.WriteLine("PASS remote and parent directory fragments are rejected");

    var before = await File.ReadAllBytesAsync(unicodeOutput);
    await ExpectErrorAsync(unicodeList, unicodeOutput, "目标文件已存在");
    var after = await File.ReadAllBytesAsync(unicodeOutput);
    Assert(before.SequenceEqual(after), "Existing output was changed.");
    Console.WriteLine("PASS existing output is preserved");

    using var cancellation = new CancellationTokenSource();
    var canceledOutput = Path.Combine(scratch.FullName, "canceled.mp4");
    var sawTemporaryOutput = false;
    try
    {
        await converter.ConvertAsync(unicodeList, canceledOutput, new CallbackProgress(update =>
        {
            if (update.Percent is not > 0) return;
            sawTemporaryOutput |= Directory.EnumerateFiles(scratch.FullName, "*.partial.mp4").Any();
            cancellation.Cancel();
        }), cancellation.Token);
        throw new InvalidOperationException("Conversion did not cancel.");
    }
    catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
    Assert(sawTemporaryOutput, "Cancellation did not exercise temporary-file cleanup.");
    Assert(!File.Exists(canceledOutput) && !Directory.EnumerateFiles(scratch.FullName, "*.partial.mp4").Any(),
        "Cancellation left output or temporary files.");
    Console.WriteLine("PASS cancellation after FFmpeg wrote data cleans up temporary output");
    return 0;

    Task WriteMasterAsync(string entries) => File.WriteAllTextAsync(master, "#EXTM3U\n" + streamTag + entries);

    async Task ExpectRejectedAsync(string name, string segment, string message)
    {
        var playlist = Path.Combine(scratch.FullName, $"{name}.m3u8");
        await File.WriteAllTextAsync(playlist, sampleText.Replace(originalSegment, segment));
        await ExpectErrorAsync(playlist, invalidOutput, message);
    }
}
catch (ConversionException error)
{
    Console.Error.WriteLine(error.Message);
    Console.Error.WriteLine(error.Diagnostic);
    return 1;
}
finally
{
    foreach (var file in unicodeFolder.EnumerateFiles()) file.Delete();
    unicodeFolder.Delete();
    foreach (var file in scratch.EnumerateFiles()) file.Delete();
    scratch.Delete();
}

async Task ExpectErrorAsync(string input, string output, string expected)
{
    try { await converter.ConvertAsync(input, output); }
    catch (ConversionException error) when (error.Message.Contains(expected, StringComparison.Ordinal)) { return; }
    throw new InvalidOperationException($"Expected rejection: {expected}");
}

async Task<double> VerifyMp4Async(string file, bool hasAudio = true)
{
    using var probe = StartTool("ffprobe.exe",
        ["-v", "error", "-show_entries", "format=duration,format_name:stream=codec_name", "-of", "json", file]);
    var json = await probe.StandardOutput.ReadToEndAsync();
    await probe.WaitForExitAsync();
    Assert(probe.ExitCode == 0, "ffprobe could not read the exported MP4.");
    using var document = JsonDocument.Parse(json);
    var format = document.RootElement.GetProperty("format");
    Assert(format.GetProperty("format_name").GetString()!.Split(',').Contains("mp4"), "Invalid output container.");
    var codecs = document.RootElement.GetProperty("streams").EnumerateArray()
        .Select(s => s.GetProperty("codec_name").GetString()).ToArray();
    Assert(codecs.SequenceEqual(hasAudio ? new[] { "h264", "aac" } : ["h264"]), "Unexpected stream codecs.");
    return double.Parse(format.GetProperty("duration").GetString()!, CultureInfo.InvariantCulture);
}

Process StartTool(string name, string[] arguments)
{
    var start = new ProcessStartInfo(Path.Combine(toolDirectory, name))
    {
        UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true
    };
    foreach (var argument in arguments) start.ArgumentList.Add(argument);
    return Process.Start(start)!;
}

static void Assert(bool condition, string failure)
{
    if (!condition) throw new InvalidOperationException(failure);
}

file sealed class CallbackProgress(Action<ConversionProgress> report) : IProgress<ConversionProgress>
{
    public void Report(ConversionProgress value) => report(value);
}
