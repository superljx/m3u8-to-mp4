using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using M3u8ToMp4.Core;
using Microsoft.Win32;

namespace M3u8ToMp4.App;

public partial class MainWindow : Window
{
    private readonly Mp4Converter _converter = new(
        Environment.GetEnvironmentVariable("M3U8_FFMPEG_DIR") ?? Path.Combine(AppContext.BaseDirectory, "ffmpeg"));
    private CancellationTokenSource? _activeJob;
    private bool _closeWhenDone;
    private string? _completedDirectory;

    public MainWindow() => InitializeComponent();

    private void ChooseInputClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "M3U8 播放列表 (*.m3u8)|*.m3u8", CheckFileExists = true };
        if (dialog.ShowDialog(this) == true) SetInput(dialog.FileName);
    }

    private void PlaylistDragOver(object sender, DragEventArgs e)
    {
        e.Effects = _activeJob is null && GetDroppedPlaylist(e.Data) is not null
            ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void PlaylistDrop(object sender, DragEventArgs e)
    {
        if (_activeJob is null && GetDroppedPlaylist(e.Data) is { } path) SetInput(path);
        e.Handled = true;
    }

    private static string? GetDroppedPlaylist(IDataObject data)
    {
        if (data.GetData(DataFormats.FileDrop) is not string[] { Length: 1 } files) return null;
        var path = files[0];
        if (Directory.Exists(path)) path = Path.Combine(path, "index.m3u8");
        return Path.GetExtension(path).Equals(".m3u8", StringComparison.OrdinalIgnoreCase) ? path : null;
    }

    private void SetInput(string file)
    {
        InputPath.Text = file;
        var output = Path.ChangeExtension(file, ".mp4");
        var stem = Path.Combine(Path.GetDirectoryName(file)!, Path.GetFileNameWithoutExtension(file));
        for (var index = 2; Path.Exists(output); index++)
            output = $"{stem} ({index}).mp4";
        OutputPath.Text = output;
        ResetResult("已选择播放列表，可以开始转换。");
        UpdateButtons();
    }

    private void ChooseOutputClick(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            FileName = Path.GetFileName(OutputPath.Text),
            InitialDirectory = Path.GetDirectoryName(OutputPath.Text),
            Filter = "MP4 视频 (*.mp4)|*.mp4",
            DefaultExt = ".mp4",
            AddExtension = true,
            CheckPathExists = true,
            OverwritePrompt = false
        };
        if (dialog.ShowDialog(this) == true)
        {
            OutputPath.Text = dialog.FileName;
            ResetResult("已设置输出文件，可以开始转换。");
            UpdateButtons();
        }
    }

    private async void StartClick(object sender, RoutedEventArgs e)
    {
        if (_activeJob is not null || string.IsNullOrWhiteSpace(InputPath.Text) ||
            string.IsNullOrWhiteSpace(OutputPath.Text)) return;

        var input = InputPath.Text;
        var output = OutputPath.Text;
        using var job = new CancellationTokenSource();
        _activeJob = job;
        ResetResult("正在检查播放列表和分片…");
        JobProgress.IsIndeterminate = true;
        UpdateButtons();
        var progress = new Progress<ConversionProgress>(update =>
        {
            if (!ReferenceEquals(_activeJob, job) || job.IsCancellationRequested) return;
            JobProgress.IsIndeterminate = update.Percent is null;
            if (update.Percent is { } percent) JobProgress.Value = percent;
            StatusText.Text = update.Stage switch
            {
                ConversionStage.Checking => "正在检查播放列表、分片和音视频格式…",
                ConversionStage.Verifying => "正在校验合并后的音视频，请稍候…",
                ConversionStage.Finalizing => "正在保存 MP4…",
                _ => $"正在转换… {update.Percent.GetValueOrDefault():0}%"
            };
        });

        try
        {
            await Task.Run(() => _converter.ConvertAsync(input, output, progress, job.Token));
            JobProgress.Value = 100;
            _completedDirectory = Path.GetDirectoryName(output);
            StatusText.Text = $"已完成：{Path.GetFileName(output)}";
        }
        catch (OperationCanceledException) when (job.IsCancellationRequested)
        {
            JobProgress.Value = 0;
            StatusText.Text = "已取消，未保存输出文件。";
        }
        catch (ConversionException error)
        {
            ShowError(error.Message, error.Diagnostic);
        }
        catch (Exception error)
        {
            ShowError("无法完成转换，请检查文件访问权限、磁盘空间和 FFmpeg 组件。", error.Message);
        }
        finally
        {
            _activeJob = null;
            JobProgress.IsIndeterminate = false;
            UpdateButtons();
            if (_closeWhenDone) Close();
        }
    }

    private void CancelClick(object sender, RoutedEventArgs e) => CancelJob();

    private void CancelJob()
    {
        if (_activeJob is null || _activeJob.IsCancellationRequested) return;
        StatusText.Text = "正在取消…";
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
        if (_completedDirectory is null) return;
        try { Process.Start(new ProcessStartInfo(_completedDirectory) { UseShellExecute = true }); }
        catch (Win32Exception) { StatusText.Text = $"无法打开输出目录：{_completedDirectory}"; }
    }

    private void ResetResult(string status)
    {
        _completedDirectory = null;
        JobProgress.Value = 0;
        DetailsText.Clear();
        DetailsPanel.IsExpanded = false;
        DetailsPanel.Visibility = Visibility.Collapsed;
        StatusText.Text = status;
    }

    private void ShowError(string message, string? detail)
    {
        JobProgress.Value = 0;
        StatusText.Text = message;
        if (string.IsNullOrWhiteSpace(detail)) return;
        DetailsText.Text = detail;
        DetailsPanel.Visibility = Visibility.Visible;
    }

    private void UpdateButtons()
    {
        var idle = _activeJob is null;
        ChooseInput.IsEnabled = idle;
        ChooseOutput.IsEnabled = idle && InputPath.Text.Length > 0;
        StartButton.IsEnabled = idle && OutputPath.Text.Length > 0;
        CancelButton.IsEnabled = !idle;
        OpenOutput.IsEnabled = idle && _completedDirectory is not null;
    }
}
