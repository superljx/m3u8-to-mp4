using System.ComponentModel;
using System.IO;
using M3u8ToMp4.Core;

namespace M3u8ToMp4.App;

internal sealed class QueueRow(BatchItem item) : INotifyPropertyChanged
{
    public BatchItem Item { get; } = item;
    public string Name => Path.GetFileName(Item.Source);
    public string SourcePath => Item.Input.Length == 0 ? Item.Source : Item.Input;
    public string OutputName => Item.Output.Length == 0 ? "—" : Path.GetFileName(Item.Output);
    public BatchState State { get; private set; } = item.Issue == null ? BatchState.Pending : BatchState.Skipped;
    public bool CanRun => State is not (BatchState.Completed or BatchState.Skipped);
    public string? Error { get; private set; } = item.Issue;
    private ConversionProgress? _progress;
    public string Status => State switch
    {
        BatchState.Completed => "已完成",
        BatchState.Canceled => "已取消",
        BatchState.Failed => $"失败 · {Error?.Split('\n')[0]}",
        BatchState.Skipped => $"跳过 · {Error}",
        BatchState.Running => _progress?.Stage switch
        {
            ConversionStage.Checking => "检查分片…",
            ConversionStage.Finalizing => "保存中…",
            ConversionStage.Verifying => "校验音视频…",
            _ => $"转换中  {_progress?.Percent:0}%"
        },
        _ => "等待转换"
    };

    public void Reset() => Apply(new BatchUpdate(0, BatchState.Pending));

    public void Apply(BatchUpdate update)
    {
        State = update.State;
        Error = update.Error;
        _progress = update.Progress;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Status)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Error)));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}
