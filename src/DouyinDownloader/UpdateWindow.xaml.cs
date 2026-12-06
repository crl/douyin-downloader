using System.Windows;
using System.Windows.Controls;
using DouyinDownloader.Services;

namespace DouyinDownloader;

public partial class UpdateWindow : Window
{
    private readonly UpdateInfo _info;
    private readonly UpdateService _service;
    private CancellationTokenSource? _applyCts;
    private bool _applying;

    public UpdateWindow(UpdateInfo info, UpdateService service)
    {
        InitializeComponent();
        _info = info;
        _service = service;
        VersionText.Text = $"当前版本 v{info.CurrentLabel}，最新版本 v{info.LatestLabel}";
        NotesText.Text = string.IsNullOrWhiteSpace(info.Notes) ? "暂无更新说明。" : info.Notes;
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        if (_applying)
        {
            return;
        }

        DialogResult = false;
    }

    private async void OnConfirm(object sender, RoutedEventArgs e)
    {
        if (_applying)
        {
            return;
        }

        _applying = true;
        ConfirmButton.IsEnabled = false;
        CancelButton.IsEnabled = false;
        DownloadProgress.Visibility = Visibility.Visible;
        DownloadProgress.IsIndeterminate = true;
        StatusText.Visibility = Visibility.Visible;
        StatusText.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        StatusText.Text = "正在下载更新…";

        _applyCts = new CancellationTokenSource();
        var progress = new Progress<UpdateProgress>(OnProgress);
        try
        {
            await _service.ApplyAsync(_info, progress, _applyCts.Token).ConfigureAwait(true);
            Application.Current.Shutdown();
        }
        catch (OperationCanceledException)
        {
            ShowFailure("已取消更新。");
        }
        catch (Exception ex)
        {
            ShowFailure(ex.Message);
        }
    }

    private void OnProgress(UpdateProgress progress)
    {
        StatusText.Text = progress.Message;
        if (progress.Percent is { } percent)
        {
            DownloadProgress.IsIndeterminate = false;
            DownloadProgress.Value = percent;
        }
        else
        {
            DownloadProgress.IsIndeterminate = true;
        }
    }

    private void ShowFailure(string message)
    {
        _applying = false;
        ConfirmButton.IsEnabled = true;
        CancelButton.IsEnabled = true;
        DownloadProgress.IsIndeterminate = false;
        DownloadProgress.Value = 0;
        StatusText.Visibility = Visibility.Visible;
        StatusText.SetResourceReference(TextBlock.ForegroundProperty, "ErrorBrush");
        StatusText.Text = message;
    }
}
