using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using WindowsCalendar.Updater;

namespace WindowsCalendar.Desktop;

internal partial class SettingsWindow
{
    private CancellationTokenSource? download;
    internal Func<Func<bool>, bool>? InstallRequested;
    private bool dismissed;

    private async void InstallClicked(object sender, RoutedEventArgs args)
    {
        if (download != null) { download.Cancel(); return; }
        if (demo || updates.Available is not { } release || InstallRequested == null || !Update.IsEnabled ||
            MessageBox.Show(this, $"安装 WindowsCalendar {release.Tag}？\n\n请先保存编辑。验证通过后 WindowsCalendar 将自动重启，期间助手连接短暂不可用。可以保持 Codex 打开。",
                "软件更新", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        download = cancel;
        DownloadProgress.Visibility = Visibility.Visible;
        DownloadProgress.Value = 0;
        Update.IsEnabled = false;
        InstallUpdate.Content = "取消下载";
        UpdateStatus.Text = "正在核对发行标签和清单签名…";
        var progress = new Progress<double>(value =>
        {
            if (download != cancel) return;
            DownloadProgress.Value = value;
            UpdateStatus.Text = value < 100 ? $"正在下载 {release.Tag}　{value:0}%" : "正在校验安装包和程序文件…";
        });
        DirectoryInfo? work = null;
        try
        {
            var parent = new DirectoryInfo(AppContext.BaseDirectory).Parent ?? throw new IOException();
            work = parent.CreateSubdirectory(".wc-update-" + Guid.NewGuid().ToString("N"));
            using var client = new ReleaseDownload();
            var slot = await Task.Run(() => client.PrepareAsync(work, release.Tag, release.Bytes, release.Digest,
                Version.Parse(version), progress, cancel.Token));
            cancel.Token.ThrowIfCancellationRequested();
            if (dismissed) return;
            InstallUpdate.IsEnabled = false;
            if (InstallRequested(() => UpdateHelper.Start(slot.Program(work)))) work = null;
            else UpdateStatus.Text = "安装已推迟，原程序仍在运行。请先完成编辑、审批或保存再重试。";
        }
        catch (OperationCanceledException)
        { UpdateStatus.Text = cancel.IsCancellationRequested ? "下载已取消。" : "下载超时，请稍后重试。"; }
        catch (InvalidDataException)
        { UpdateStatus.Text = "发行版本、签名或文件校验未通过，已停止安装。"; }
        catch (System.Net.Http.HttpRequestException)
        { UpdateStatus.Text = "无法下载更新，请检查 GitHub 连接后重试。"; }
        catch (Exception)
        { UpdateStatus.Text = "无法准备更新。请检查安装目录权限、可用空间和文件占用。"; }
        finally
        {
            if (work != null)
            {
                try { if (work.Exists && !work.Attributes.HasFlag(FileAttributes.ReparsePoint)) work.Delete(true); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
            download = null;
            Update.IsEnabled = InstallUpdate.IsEnabled = true;
            InstallUpdate.Content = "下载并安装…";
            DownloadProgress.Visibility = Visibility.Collapsed;
        }
    }
}

internal static class UpdateHelper
{
    private const string Executable = "WindowsCalendar.exe";
    private static string Ready(string nonce) => @"Local\WindowsCalendar.Install." + nonce;

    internal static bool Start(string stage)
    {
        using var parent = Process.GetCurrentProcess();
        var nonce = Guid.NewGuid().ToString("N");
        using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, Ready(nonce));
        var info = new ProcessStartInfo(Path.Combine(stage, Executable))
            { UseShellExecute = false, WorkingDirectory = stage };
        foreach (var a in new[] { "--apply-update", parent.Id.ToString(), parent.StartTime.ToFileTimeUtc().ToString(), nonce })
            info.ArgumentList.Add(a);
        using var child = Process.Start(info);
        return child != null && ready.WaitOne(TimeSpan.FromSeconds(30)) && !child.HasExited;
    }

    // Run in the already verified stage. Derive the destination from the original
    // process, never from a URL, a manifest field or a command-line path.
    internal static int Run(string[] args)
    {
        try
        {
            if (args is not ["--apply-update", var id, var ticks, var nonce] || !Guid.TryParseExact(nonce, "N", out _))
                return 1;
            using var ready = EventWaitHandle.OpenExisting(Ready(nonce));
            using var parent = Process.GetProcessById(int.Parse(id));
            if (parent.StartTime.ToFileTimeUtc() != long.Parse(ticks) || parent.MainModule?.FileName is not { } path ||
                !Path.GetFileName(path).Equals(Executable, StringComparison.OrdinalIgnoreCase)) return 1;
            var stage = new DirectoryInfo(AppContext.BaseDirectory);
            var work = stage.Parent!;
            var installed = new DirectoryInfo(Path.GetDirectoryName(path)!);
            if (!work.Name.StartsWith(".wc-update-", StringComparison.Ordinal) ||
                !Guid.TryParseExact(work.Name[11..], "N", out _) || !stage.Name.StartsWith("stage-", StringComparison.Ordinal) ||
                !string.Equals(work.Parent?.FullName, installed.Parent?.FullName, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(Path.GetFullPath(path), Path.Combine(installed.FullName, Executable), StringComparison.OrdinalIgnoreCase))
                return 1;
            var previous = FileVersionInfo.GetVersionInfo(path).ProductVersion!;
            var full = FileVersionInfo.GetVersionInfo(Environment.ProcessPath!).ProductVersion!.Split('+');
            var signed = ReleaseDownload.VerifyStage(work, stage.FullName, Version.Parse(previous.Split('+')[0]),
                Version.Parse(full[0]), full[1]);
            ready.Set();
            if (!parent.WaitForExit(45000)) return 1;
            using var gate = new Mutex(false, DesktopPipe.Name(false),
                new NamedWaitHandleOptions { CurrentSessionOnly = true, CurrentUserOnly = true });
            try { if (!gate.WaitOne(5000)) return 1; }
            catch (AbandonedMutexException) { }
            void Relaunch()
            {
                using var launched = Process.Start(new ProcessStartInfo(path, "--restart --settings")
                    { WorkingDirectory = installed.FullName, UseShellExecute = false });
                if (launched == null) throw new IOException();
            }
            bool rolledBack = false;
            try
            {
                if (FileVersionInfo.GetVersionInfo(path).ProductVersion != previous) return 1;
                ProgramInstall.Apply(installed.FullName, stage.FullName, Path.Combine(work.FullName, "previous"),
                    signed.Files, () =>
                    {
                        using var probe = Process.Start(new ProcessStartInfo(path, "--check-installation")
                            { WorkingDirectory = installed.FullName, UseShellExecute = false });
                        if (probe == null || !probe.WaitForExit(30000) || probe.ExitCode != 0) throw new IOException();
                        Relaunch();
                    });
                return 0;
            }
            catch (AggregateException)
            {
                MessageBox.Show("文件被占用，无法完整回退。请保留安装目录旁的更新备份并检查程序文件。", "WindowsCalendar");
                return 1;
            }
            catch
            {
                Relaunch();
                rolledBack = true;
                return 1;
            }
            finally
            {
                gate.ReleaseMutex();
                if (rolledBack) MessageBox.Show("更新未完成，已保留旧版。请检查安装目录的权限、可用空间和文件占用后重试。", "WindowsCalendar");
            }
        }
        catch { return 1; }
    }
}
