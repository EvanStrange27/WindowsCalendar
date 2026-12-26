using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Automation;
using System.Windows.Controls;

namespace WindowsCalendar.Desktop;

internal partial class AssistantWindow : Window
{
    internal AssistantWindow(bool demo, string directory)
    {
        InitializeComponent();
        MaxHeight = Math.Min(800, SystemParameters.WorkArea.Height - 24);
        string cli = Path.Combine(directory, "wcal.exe");
        if (!File.Exists(cli))
        {
            Note.Text = "当前程序目录缺少 wcal.exe。请完整解压程序包，再从该目录启动。";
            Fields.IsEnabled = false;
            Fields.Visibility = Visibility.Collapsed;
            Feedback.Text = "未生成连接命令。";
            return;
        }
        string suffix = demo ? " --demo" : "";
        Note.Text = demo ? "离线演示 · 只使用虚构内容，与账户授权分开。" :
            "账户模式 · 默认仅可查看连接状态。请在「自动化权限」中选择可读来源。";
        Executable.Text = cli;
        RegisteredName.Text = demo ? "windowscalendar-demo" : "windowscalendar";
        Arguments.Text = "mcp serve --stdio" + suffix;
        StatusCommand.Text = @".\wcal.exe system status" + suffix + " --json";
        string mode = demo ? "演示区" : "账户区";
        DotTask.Text = $"请在这台 Windows 电脑上调用 {RegisteredName.Text} 的 system_status，" +
            $"只报告是否连到{mode}及权限级别。若无法连接，请说明未执行。不要读取条目或修改数据。";
    }

    private void Copy(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { Tag: TextBox source } || !Fields.IsEnabled || source.Text.Length == 0) return;
        try
        {
            Clipboard.SetText(source.Text);
            Feedback.Text = $"已复制{AutomationProperties.GetName(source)}。";
        }
        catch (ExternalException)
        {
            Feedback.Text = "剪贴板暂不可用。请选中文字后按 Ctrl+C。";
        }
    }
}
