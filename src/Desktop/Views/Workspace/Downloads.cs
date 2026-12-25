using System.IO;
using System.Text;
using System.Windows;

namespace Hub;

public partial class WorkspacePage
{
    private string? control;
    private WorkspaceRequest? retryRequest;
    private string successMessage = "";
    private bool paused, cancelling;
    internal event Action<Transfer>? JobUpdated;

    private WorkspaceRequest BeginJob(WorkspaceRequest request, string success)
    {
        cancelling = paused = false;
        var network = SaveSettings() with { Task = Guid.NewGuid().ToString("N") };
        retryRequest = request;
        successMessage = success;
        control = Path.Combine(request.Parent, "ComfyUI-HubData", ".task-" + network.Task);
        paused = cancelling = false;
        Stage.Text = runningTask?.Title ?? "准备安装";
        JobDetails.Text = "正在检查已安装的版本和本地缓存…";
        Job.Visibility = Pause.Visibility = Cancel.Visibility = JobProgress.Visibility = Visibility.Visible;
        Dismiss.Visibility = Retry.Visibility = ToWork.Visibility = Visibility.Collapsed;
        Pause.Content = "暂停";
        Pause.IsEnabled = Cancel.IsEnabled = false;
        JobProgress.IsIndeterminate = true;
        Progress.Visibility = Visibility.Collapsed;
        Message("");
        return request with { Network = network };
    }

    private void ShowProgress(Transfer t)
    {
        if (cancelling || paused || control == null) return;
        JobUpdated?.Invoke(t);
        bool downloading = t.Stage is "连接中" or "下载中" or "重试" or "复用缓存" or "校验通过" or "来源不可用" or "镜像低速，切换官方";
        Pause.IsEnabled = downloading;
        Cancel.IsEnabled = true;
        Stage.Text = t.Stage + (t.Source.Length > 0 ? $"   ·   {t.Source}" : "") +
            (t.Item.Length > 0 ? $"   /   {t.Item}" : "");
        JobProgress.IsIndeterminate = !downloading || t.Total == 0;
        JobProgress.Value = t.Total == 0 ? 0 : 100d * t.Done / t.Total;
        var details = new List<string>();
        if (t.Total > 0) details.Add($"已校验 {t.Done} / {t.Total} 个包");
        if (t.Received > 0) details.Add($"已接收 {Package.FormatSize(t.Received)}");
        if (downloading && t.Speed > 0) details.Add($"{Package.FormatSize(t.Speed)}/s");
        if (t.Size > 0) details.Add($"当前文件 {100d * t.Offset / t.Size:F1}%");
        if (!downloading) details.Add("正在处理本地文件，请稍候");
        JobDetails.Text = string.Join("   ·   ", details);
    }

    private void EndJob(bool complete)
    {
        if (control == null) return;
        try { if (File.Exists(control)) File.Delete(control); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        control = null;
        Stage.Text = complete ? "任务完成" : cancelling ? "已取消" : "任务未完成";
        JobDetails.Text = complete ? successMessage :
            $"重试将使用当前网络设置，复用已下载的文件。   ·   {retryRequest?.Name ?? Item?.Name}";
        Pause.Visibility = Cancel.Visibility = JobProgress.Visibility = Visibility.Collapsed;
        Retry.Visibility = complete ? Visibility.Collapsed : Visibility.Visible;
        ToWork.Visibility = complete ? Visibility.Visible : Visibility.Collapsed;
        Dismiss.Visibility = Visibility.Visible;
        if (complete) retryRequest = null;
    }

    internal static void PublishCommand(string path, string state)
    {
        // No reader can see a partially written command. Repeated cancel is idempotent.
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".new";
        using (var file = File.Open(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            file.Write(Encoding.ASCII.GetBytes(state));
        try { File.Move(temp, path, true); }
        finally { File.Delete(temp); }
    }

    private bool Signal(string state)
    {
        if (control == null) return false;
        try
        {
            PublishCommand(control, state);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Message("暂时无法更改任务状态，请重试。" + ex.Message, true);
            return false;
        }
    }

    private void PauseJob(object sender, RoutedEventArgs e)
    {
        if (!Signal(paused ? "resume" : "pause")) return;
        paused = !paused;
        Pause.Content = paused ? "继续" : "暂停";
        Stage.Text = paused ? "下载暂停 · 当前数据块完成后生效" : "正在继续下载…";
        if (paused) JobDetails.Text = "已下载的文件会保留，继续时自动校验。";
    }

    private void CancelJob(object sender, RoutedEventArgs e)
    {
        if (!Signal("cancel")) return;
        cancelling = true;
        Stage.Text = "正在取消 · 等待当前步骤结束";
        Pause.IsEnabled = Cancel.IsEnabled = false;
    }

    private async void RetryJob(object sender, RoutedEventArgs e)
    {
        if (!Running && queue?.Entries.FirstOrDefault(x => x.Id == failedJob) is { } failed)
            await Drain(failed, false, successMessage);
    }

    private void DismissJob(object sender, RoutedEventArgs e)
    {
        Job.Visibility = Visibility.Collapsed;
        retryRequest = null;
    }
}
