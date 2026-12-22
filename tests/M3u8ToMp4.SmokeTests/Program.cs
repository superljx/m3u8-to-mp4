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
    var fallbackOutput = Path.Combine(scratch.FullName, "fallback.mp4");
    await converter.ConvertAsync(master, fallbackOutput);
    Assert(Math.Abs(await VerifyMp4Async(fallbackOutput) - duration) < 0.05, "Missing alternate affected export.");
    Assert(!File.Exists(invalidOutput), "A rejected master playlist created an output file.");
    Console.WriteLine("PASS remote, missing and nested lists rejected, multiple variants accepted");

    var metadata = Path.Combine(scratch.FullName, "metadata.m3u8");
    var metadataOutput = Path.Combine(scratch.FullName, "metadata.mp4");
    var metadataTags = """
        #EXT-X-ALLOW-CACHE:YES
        #EXT-X-START:TIME-OFFSET=1.0
        #EXT-X-DATERANGE:ID="test",START-DATE="2020-01-01T00:00:00Z"
        #EXT-X-DISCONTINUITY-SEQUENCE:1
        #EXT-X-DISCONTINUITY
        #EXT-X-CUE-OUT:15
        #EXT-X-CUSTOM-DATA:URI="https://example.invalid/metadata"
        #EXT-X-KEY:METHOD=NONE
        """;
    var listText = sampleText.Replace(originalSegment, "./中文%20目录/分片%2001.ts?download=1");
    await File.WriteAllTextAsync(metadata, listText.Replace("#EXTINF:", metadataTags + "\n#EXTINF:"));
    await converter.ConvertAsync(metadata, metadataOutput);
    Assert(Math.Abs(await VerifyMp4Async(metadataOutput) - duration) < 0.05, "Metadata changed the output.");
    Console.WriteLine("PASS legacy, vendor, date and discontinuity tags, escaped paths and local query strings");
    foreach (var (tag, reason) in new[]
    {
        ("#EXT-X-MAP:URI=\"https://example.invalid/init.mp4\"", "本地相对路径"),
        ("#EXT-X-MAP:URI=\"%2e%2e/init.mp4\"", "本地相对路径"),
        ("#EXT-X-KEY:METHOD=AES-128,URI=\"key.bin\"", "不支持加密"),
        ("#EXT-X-GAP", "缺失内容"),
        ("#EXT-X-BYTERANGE:999999999@0", "BYTERANGE")
    })
    {
        await File.WriteAllTextAsync(metadata, listText.Replace("#EXTINF:", tag + "\n#EXTINF:"));
        await ExpectErrorAsync(metadata, invalidOutput, reason);
    }
    Console.WriteLine("PASS remote and escaping maps, encrypted, gapped and out-of-bounds inputs rejected");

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

    var audioList = Path.Combine(scratch.FullName, "audio.m3u8");
    await GenerateAsync(["-stream_loop", "1", "-i", segmentFile, "-vn", "-c:a", "copy",
        "-hls_time", "3", "-hls_playlist_type", "vod", audioList]);
    var separateOutput = Path.Combine(scratch.FullName, "separate.mp4");
    await File.WriteAllTextAsync(master, """
        #EXTM3U
        #EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="a",NAME="Original, default",DEFAULT=YES,URI="audio.m3u8"
        #EXT-X-MEDIA:TYPE=SUBTITLES,GROUP-ID="s",NAME="text",URI="missing.m3u8"
        #EXT-X-I-FRAME-STREAM-INF:BANDWIDTH=1,URI="unused.m3u8"
        #EXT-X-STREAM-INF:BANDWIDTH=1200000,RESOLUTION=320x180
        中文 目录/子列表.m3u8
        #EXT-X-STREAM-INF:BANDWIDTH=3000000,RESOLUTION=1920x1080
        missing.m3u8
        #EXT-X-STREAM-INF:BANDWIDTH=2000000,CODECS="avc1.640028,mp4a.40.2",RESOLUTION=1280x720,AUDIO="a"
        multi.m3u8
        """);
    await converter.ConvertAsync(master, separateOutput);
    Assert(Math.Abs(await VerifyMp4Async(separateOutput) - multiDuration) < 0.2, "Wrong local quality or missing AAC.");
    Console.WriteLine("PASS highest complete variant with separate audio and extra renditions");

    var fragmentedList = Path.Combine(scratch.FullName, "fragmented.m3u8");
    var fragmentedOutput = Path.Combine(scratch.FullName, "fragmented.mp4");
    await GenerateAsync(["-i", sampleOutput, "-c", "copy", "-hls_time", "1", "-hls_playlist_type", "vod",
        "-hls_segment_type", "fmp4", "-hls_fmp4_init_filename", "init.mp4", fragmentedList]);
    await converter.ConvertAsync(fragmentedList, fragmentedOutput);
    Assert(Math.Abs(await VerifyMp4Async(fragmentedOutput) - duration) < 0.2, "Fragmented MP4 duration mismatch.");
    File.Delete(Path.Combine(scratch.FullName, "init.mp4"));
    await ExpectErrorAsync(fragmentedList, invalidOutput, "缺少初始化片段");
    Console.WriteLine("PASS separate EXT-X-MAP initialization file and .m4s fragments");

    foreach (var mode in new[] { "fmp4", "mpegts" })
    {
        var rangeList = Path.Combine(scratch.FullName, mode + ".m3u8");
        var rangeOutput = Path.Combine(scratch.FullName, mode + "-output.mp4");
        await GenerateAsync(["-i", sampleOutput, "-c", "copy", "-hls_time", "1", "-hls_playlist_type", "vod",
            "-hls_segment_type", mode, "-hls_flags", "single_file", rangeList]);
        var rangeLines = await File.ReadAllLinesAsync(rangeList);
        var rangeCount = 0;
        for (int i = 0; i < rangeLines.Length; i++)
            if (rangeLines[i].StartsWith("#EXT-X-BYTERANGE:") && ++rangeCount > 1)
                rangeLines[i] = rangeLines[i].Split('@')[0];
        Assert(rangeCount >= 1, "Missing byte range in fixture");
        await File.WriteAllLinesAsync(rangeList, rangeLines);
        await converter.ConvertAsync(rangeList, rangeOutput);
        Assert(Math.Abs(await VerifyMp4Async(rangeOutput) - duration) < 0.2, "Single-file export duration mismatch.");
        Console.WriteLine($"PASS {mode} byte ranges ({rangeCount} segments)");
    }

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
    Assert(!Directory.EnumerateFiles(scratch.FullName, ".m3u8-*").Any(), "Temporary manifests were not cleaned up.");
    Console.WriteLine("PASS cancellation after FFmpeg wrote data cleans up temporary output");
    await VerifyBatchAsync();
    return 0;

    async Task VerifyBatchAsync()
    {
        var folders = new[] { "视频.m3u8", "缺片", "视频", "空目录", "多个列表" }
            .Select(name => Path.Combine(scratch.FullName, name)).ToArray();
        try
        {
            foreach (var folder in folders) Directory.CreateDirectory(folder);
            var entry = Path.Combine(folders[0], "index.m3u8");
            var localText = sampleText.Replace(originalSegment, "segment.ts");
            File.Copy(segmentFile, Path.Combine(folders[0], "segment.ts"));
            File.Copy(segmentFile, Path.Combine(folders[2], "segment.ts"));
            await File.WriteAllTextAsync(entry, localText);
            await File.WriteAllTextAsync(Path.Combine(folders[0], "extra.m3u8"), "not a playlist");
            await File.WriteAllTextAsync(Path.Combine(folders[1], "index.m3u8"), localText);
            await File.WriteAllTextAsync(Path.Combine(folders[2], "other.m3u8"), localText);
            await File.WriteAllTextAsync(Path.Combine(folders[4], "a.m3u8"), localText);
            await File.WriteAllTextAsync(Path.Combine(folders[4], "b.m3u8"), localText);
            var existing = Path.Combine(scratch.FullName, "视频.mp4");
            await File.WriteAllTextAsync(existing, "keep");
            var items = ConversionBatch.Plan([.. folders, folders[0], entry]);
            Assert(items.Count == 5 && items[0].Input == entry, "Duplicate inputs or incorrect playlist entry.");
            Assert(Path.GetFileName(items[0].Output) == "视频 (2).mp4" && Path.GetFileName(items[2].Output) == "视频 (3).mp4",
                "Batch naming collided with an existing or planned output.");
            var events = new List<BatchUpdate>();
            var results = await ConversionBatch.RunAsync(converter, items, new BatchProgress(events.Add), default);
            Assert(results.Select(r => r.State).SequenceEqual([BatchState.Completed, BatchState.Failed,
                BatchState.Completed, BatchState.Skipped, BatchState.Skipped]), "Unexpected batch results.");
            Assert(events.Any(e => e.Index == 2 && e.Progress?.Percent > 0), "No progress for later item.");
            Assert(results[1].Error?.Contains("segment.ts") == true && !File.Exists(items[1].Output), "Missing segment not reported.");
            Assert(await File.ReadAllTextAsync(existing) == "keep", "Batch overwrote an existing file.");
            foreach (var i in new[] { 0, 2 })
                Assert(Math.Abs(await VerifyMp4Async(items[i].Output) - duration) < 0.05, "Incomplete batch MP4.");
            Console.WriteLine("PASS folder entry selection, deduplication, numbering, skips and failure isolation");

            var retry = ConversionBatch.Plan([folders[0], folders[2], unicodeList], folders[3]);
            using var stop = new CancellationTokenSource();
            var canceled = await ConversionBatch.RunAsync(converter, retry, new BatchProgress(update =>
            {
                if (update.Index == 1 && update.Progress?.Percent > 0) stop.Cancel();
            }), stop.Token);
            Assert(canceled.Select(r => r.State).SequenceEqual([BatchState.Completed, BatchState.Canceled, BatchState.Canceled]),
                "Cancellation did not stop the remaining batch.");
            Assert(Directory.EnumerateFiles(folders[3]).Single() == retry[0].Output, "Cancellation left unexpected files.");
            Console.WriteLine("PASS batch cancellation preserves finished MP4 and stops pending tasks");
        }
        finally
        {
            foreach (var folder in folders.Where(Directory.Exists))
            {
                foreach (var file in Directory.EnumerateFiles(folder)) File.Delete(file);
                Directory.Delete(folder);
            }
        }
    }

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

async Task GenerateAsync(string[] arguments)
{
    using var mux = StartTool("ffmpeg.exe", ["-v", "error", "-nostdin", .. arguments]);
    await mux.WaitForExitAsync();
    Assert(mux.ExitCode == 0, "Could not generate fixture.");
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
        WorkingDirectory = scratch.FullName,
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

file sealed class BatchProgress(Action<BatchUpdate> report) : IProgress<BatchUpdate>
{
    public void Report(BatchUpdate value) => report(value);
}
