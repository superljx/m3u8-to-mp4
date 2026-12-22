using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using M3u8ToMp4.Core;
using Microsoft.Win32;

namespace M3u8ToMp4.App;

public partial class MainWindow : Window
{
    private readonly Mp4Converter _converter = new(
        Environment.GetEnvironmentVariable("M3U8_FFMPEG_DIR") ?? Path.Combine(AppContext.BaseDirectory, "ffmpeg"));
    private List<QueueRow> _rows = [];
    private string? _directory;
    private CancellationTokenSource? _activeJob;
    private bool _closeWhenDone;
    private bool _planning;

    public MainWindow()
    {
        InitializeComponent();
        SetRows([]);
    }

    private void ChooseInputClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Filter = "M3U8 播放列表 (*.m3u8)|*.m3u8", CheckFileExists = true, Multiselect = true
        };
        if (dialog.ShowDialog(this) == true) AddSources(dialog.FileNames);
    }

    private void ChooseFoldersClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "选择一个或多个播放列表文件夹", Multiselect = true };
        if (dialog.ShowDialog(this) == true) AddSources(dialog.FolderNames);
    }

    private void PlaylistDragOver(object sender, DragEventArgs e)
    {
        e.Effects = _activeJob is null && !_planning && e.Data.GetDataPresent(DataFormats.FileDrop)
            ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void PlaylistDrop(object sender, DragEventArgs e)
    {
        if (_activeJob is null && !_planning && e.Data.GetData(DataFormats.FileDrop) is string[] paths)
            AddSources(paths);
        e.Handled = true;
    }

    private void AddSources(string[] paths)
    {
        // Editing a finished batch keeps unfinished inputs, never queues successful exports again.
        var remaining = _rows.Where(row => row.State != BatchState.Completed).Select(row => row.Item.Source).ToArray();
        if (remaining.Length == 0) _directory = null;
        Plan(remaining.Concat(paths).ToArray());
    }

    private async void Plan(string[] sources)
    {
        _planning = true;
        UpdateButtons();
        StatusText.Text = "正在查找播放列表…";
        try
        {
            var directory = _directory;
            var items = await Task.Run(() => ConversionBatch.Plan(sources, directory));
            SetRows(items);
        }
        catch (Exception error)
        {
            StatusText.Text = $"读取列表失败，{error.Message}";
        }
        finally
        {
            _planning = false;
            UpdateButtons();
        }
    }

    private void SetRows(List<BatchItem> items)
    {
        _rows = items.Select(item => new QueueRow(item)).ToList();
        QueueGrid.ItemsSource = _rows;
        var ready = items.Count(item => item.Issue == null);
        var first = items.FirstOrDefault(item => item.Issue == null);
        _directory = first == null ? null : Path.GetDirectoryName(first.Output);
        OutputPath.Text = items.Count == 1 ? first?.Output ?? "" : _directory ?? "";
        OutputPath.ToolTip = OutputPath.Text;
        EmptyHint.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        QueueCount.Text = $"转换队列  ·  {items.Count} 项";
        JobProgress.Value = 0;
        StatusText.Text = items.Count == 0 ? "请添加本地播放列表或文件夹。"
            : ready == items.Count ? $"已准备好 {ready} 项。同名文件会自动编号。"
            : $"{ready} 项可转换，{items.Count - ready} 项将跳过。选中对应行查看原因。";
        QueueGrid.SelectedItem = _rows.FirstOrDefault(row => row.Error != null);
        UpdateDetails();
        UpdateButtons();
    }

    private void RemoveClick(object sender, RoutedEventArgs e)
    {
        var selected = QueueGrid.SelectedItems.Cast<QueueRow>().ToHashSet();
        var kept = _rows.Where(row => !selected.Contains(row)).ToList();
        if (kept.Count == 0) SetRows([]);
        else
        {
            _rows = kept;
            QueueGrid.ItemsSource = kept;
            QueueCount.Text = $"转换队列  ·  {kept.Count} 项";
            OutputPath.Text = kept.Count == 1 ? kept[0].Item.Output : _directory ?? "";
            OutputPath.ToolTip = OutputPath.Text;
            StatusText.Text = $"已移除 {selected.Count} 项。";
            JobProgress.Value = 0;
            UpdateDetails();
            UpdateButtons();
        }
    }

    private void ClearClick(object sender, RoutedEventArgs e) => SetRows([]);

    private void ChooseOutputClick(object sender, RoutedEventArgs e)
    {
        if (_rows.Count == 1)
        {
            var dialog = new SaveFileDialog
            {
                FileName = Path.GetFileName(_rows[0].Item.Output), InitialDirectory = _directory,
                Filter = "MP4 视频 (*.mp4)|*.mp4", DefaultExt = ".mp4",
                AddExtension = true, CheckPathExists = true, OverwritePrompt = false
            };
            if (dialog.ShowDialog(this) == true)
                SetRows([_rows[0].Item with { Output = dialog.FileName }]);
        }
        else
        {
            var dialog = new OpenFolderDialog { Title = "选择批量输出目录", InitialDirectory = _directory };
            if (dialog.ShowDialog(this) != true) return;
            _directory = dialog.FolderName;
            Plan(_rows.Where(row => row.State != BatchState.Completed).Select(row => row.Item.Source).ToArray());
        }
    }

    private async void StartClick(object sender, RoutedEventArgs e)
    {
        if (_activeJob != null || _planning) return;
        var jobs = _rows.Where(row => row.CanRun).ToArray();
        if (jobs.Length == 0) return;
        using var job = new CancellationTokenSource();
        _activeJob = job;
        foreach (var row in jobs) row.Reset();
        QueueGrid.SelectedItem = null;
        UpdateDetails();
        UpdateButtons();
        JobProgress.Value = 0;
        var current = -1;
        var progress = new Progress<BatchUpdate>(update =>
        {
            if (!ReferenceEquals(_activeJob, job) || job.IsCancellationRequested) return;
            var row = jobs[update.Index];
            row.Apply(update);
            if (current != update.Index)
            {
                current = update.Index;
                QueueGrid.ScrollIntoView(row);
            }
            var fraction = update.State == BatchState.Running ? update.Progress?.Percent ?? 0 : 100;
            JobProgress.Value = (update.Index * 100d + fraction) / jobs.Length;
            StatusText.Text = $"{update.Index + 1} / {jobs.Length}    {row.Status}    {row.OutputName}";
        });
        try
        {
            var inputs = jobs.Select(row => row.Item).ToArray();
            var results = await Task.Run(() => ConversionBatch.RunAsync(_converter, inputs, progress, job.Token));
            foreach (var result in results) jobs[result.Index].Apply(result);
            var completed = _rows.Count(row => row.State == BatchState.Completed);
            var failed = _rows.Count(row => row.State == BatchState.Failed);
            var skipped = _rows.Count(row => row.State == BatchState.Skipped);
            var canceled = _rows.Count(row => row.State == BatchState.Canceled);
            JobProgress.Value = canceled == 0 ? 100 : (jobs.Length - canceled) * 100d / jobs.Length;
            StatusText.Text = $"成功 {completed} 项    失败 {failed} 项    跳过 {skipped} 项"
                + (canceled > 0 ? $"    已取消 {canceled} 项" : "");
            QueueGrid.SelectedItem = _rows.FirstOrDefault(row => row.State == BatchState.Failed)
                                     ?? _rows.FirstOrDefault(row => row.Error != null);
            if (QueueGrid.SelectedItem != null) QueueGrid.ScrollIntoView(QueueGrid.SelectedItem);
            UpdateDetails();
        }
        catch (Exception error)
        {
            StatusText.Text = $"批量转换中断，{error.Message}";
        }
        finally
        {
            _activeJob = null;
            UpdateButtons();
            if (_closeWhenDone) Close();
        }
    }

    private void CancelClick(object sender, RoutedEventArgs e) => CancelJob();

    private void CancelJob()
    {
        if (_activeJob is null || _activeJob.IsCancellationRequested) return;
        StatusText.Text = "正在取消，已完成的 MP4 会保留。";
        CancelButton.IsEnabled = false;
        _activeJob.Cancel();
    }

    private void WindowClosing(object? sender, CancelEventArgs e)
    {
        if (_activeJob is null) return;
        e.Cancel = true;
        _closeWhenDone = true;
        CancelJob();
    }

    private void OpenOutputClick(object sender, RoutedEventArgs e)
    {
        if (_directory == null) return;
        try { Process.Start(new ProcessStartInfo(_directory) { UseShellExecute = true }); }
        catch (Win32Exception) { StatusText.Text = $"无法打开输出目录：{_directory}"; }
    }

    private void QueueSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateDetails();
        UpdateButtons();
    }

    private void UpdateDetails()
    {
        Details.Text = (QueueGrid.SelectedItem as QueueRow)?.Error ?? "";
        Details.Visibility = Details.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void UpdateButtons()
    {
        var idle = _activeJob is null && !_planning;
        var ready = _rows.Count(row => row.CanRun);
        ChooseInput.IsEnabled = ChooseFolders.IsEnabled = idle;
        ChooseOutput.IsEnabled = idle && ready > 0;
        ChooseOutput.Content = _rows.Count == 1 ? "另存为…" : "更改目录";
        RemoveButton.IsEnabled = idle && QueueGrid.SelectedItems.Count > 0;
        ClearButton.IsEnabled = idle && _rows.Count > 0;
        StartButton.IsEnabled = idle && ready > 0;
        StartButton.Content = _rows.Any(row => row.State is BatchState.Canceled or BatchState.Failed)
            ? $"重试未完成 ({ready})" : _rows.Count > 1 ? $"批量转换 ({ready})" : "开始转换";
        CancelButton.IsEnabled = _activeJob is { IsCancellationRequested: false };
        CancelButton.Content = _rows.Count > 1 ? "取消批次" : "取消";
        OpenOutput.IsEnabled = idle && _directory != null;
    }
}
