using System.ComponentModel;

namespace M3u8ToMp4.Core;

public sealed record BatchItem(string Source, string Input, string Output, string? Issue = null);
public enum BatchState { Pending, Running, Completed, Failed, Canceled, Skipped }
public sealed record BatchUpdate(int Index, BatchState State, ConversionProgress? Progress = null, string? Error = null);

public static class ConversionBatch
{
    public static List<BatchItem> Plan(IEnumerable<string> sources, string? outputDirectory = null)
    {
        var items = new List<BatchItem>();
        var inputs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var outputs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var source in sources.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source));
                LocalPath.CheckLocalDrive(path);
                LocalPath.CheckNoReparsePoints(path);
                var folder = Directory.Exists(path);
                var input = folder ? FindPlaylist(path) : LocalPath.Resolve(path, ".m3u8");
                if (!inputs.Add(input)) continue;

                var directory = Path.GetDirectoryName(path) ?? path;
                var name = Path.GetFileName(path);
                if (!folder || name.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase))
                    name = Path.GetFileNameWithoutExtension(name);
                if (string.IsNullOrWhiteSpace(name)) name = "video";

                outputDirectory ??= directory;
                var stem = Path.Combine(outputDirectory, name);
                var output = stem + ".mp4";
                for (var suffix = 2; Path.Exists(output) || !outputs.Add(output); suffix++)
                    output = $"{stem} ({suffix}).mp4";
                items.Add(new(path, input, output));
            }
            catch (Exception error) when (error is ConversionException or IOException or UnauthorizedAccessException
                                          or ArgumentException or NotSupportedException)
            {
                items.Add(new(source, "", "", error.Message));
            }
        }
        return items;
    }

    private static string FindPlaylist(string folder)
    {
        var index = Path.Combine(folder, "index.m3u8");
        if (File.Exists(index)) return index;
        var files = Directory.EnumerateFiles(folder, "*.m3u8", SearchOption.TopDirectoryOnly)
            .Where(file => Path.GetExtension(file).Equals(".m3u8", StringComparison.OrdinalIgnoreCase))
            .Take(2).ToArray();
        return files.Length switch
        {
            1 => files[0],
            0 => throw new ConversionException("文件夹内没有找到 .m3u8 文件。"),
            _ => throw new ConversionException("有多个列表且没有 index.m3u8，请用「添加文件」选择。")
        };
    }

    public static async Task<BatchUpdate[]> RunAsync(Mp4Converter converter, IReadOnlyList<BatchItem> items,
        IProgress<BatchUpdate> progress, CancellationToken token)
    {
        var results = new BatchUpdate[items.Count];
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (item.Issue != null)
                results[i] = new(i, BatchState.Skipped, Error: item.Issue);
            else if (token.IsCancellationRequested)
                results[i] = new(i, BatchState.Canceled);
            else
            {
                try
                {
                    await converter.ConvertAsync(item.Input, item.Output, new ItemProgress(i, progress), token)
                        .ConfigureAwait(false);
                    results[i] = new(i, BatchState.Completed);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    results[i] = new(i, BatchState.Canceled);
                }
                catch (Exception error) when (error is ConversionException or IOException or UnauthorizedAccessException
                    or Win32Exception or InvalidOperationException or System.Text.Json.JsonException or ArgumentException
                    or KeyNotFoundException or TimeoutException or NotSupportedException)
                {
                    var details = error is ConversionException { Diagnostic: { Length: > 0 } diagnostic }
                        ? $"{error.Message}\n{diagnostic}" : error.Message;
                    results[i] = new(i, BatchState.Failed, Error: details);
                }
            }
            progress.Report(results[i]);
        }
        return results;
    }

    private sealed class ItemProgress(int index, IProgress<BatchUpdate> progress) : IProgress<ConversionProgress>
    {
        public void Report(ConversionProgress value) => progress.Report(new(index, BatchState.Running, value));
    }
}
