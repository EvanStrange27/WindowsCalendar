using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using WindowsCalendar.Desktop.Widgets;

namespace WindowsCalendar.Desktop;

internal partial class SourcePrompt : UserControl
{
    internal SourceKind Kind { get; }

    internal SourcePrompt(SourceKind kind, bool dark, Action connect, string? hint = null)
    {
        InitializeComponent();
        Kind = kind;
        FontFamily = WidgetFonts.Text;
        Resources["Highlight"] = Palette.Color(dark ? "#323236" : "#F2F2F7");
        Heading.Foreground = Palette.Color(dark ? "#F5F5F7" : "#151517");
        Hint.Foreground = Palette.Color(dark ? "#ADADB3" : "#68686D");
        Chevron.Stroke = Palette.Color(dark ? "#909096" : "#AEAEB2");
        if (kind == SourceKind.ICloud)
        {
            Heading.Text = "连接 iCloud 日历";
            Hint.Text = "选择要在桌面显示的日历，可多选";
        }
        else
        {
            Heading.Text = "选择 Outlook 任务清单";
            Hint.Text = "从这台电脑的经典 Outlook 读取待办";
            Cloud.Visibility = Visibility.Collapsed;
            List.Visibility = Visibility.Visible;
            Badge.Background = new LinearGradientBrush(Color.FromRgb(255, 141, 100), Color.FromRgb(255, 56, 60), 90);
        }
        if (hint != null) Hint.Text = hint;
        AutomationProperties.SetName(ConnectButton, Heading.Text);
        AutomationProperties.SetHelpText(ConnectButton, Hint.Text);
        AutomationProperties.SetAutomationId(ConnectButton, kind == SourceKind.ICloud ? "ConnectCalendar" : "ConnectTasks");
        ConnectButton.Click += (_, _) => connect();
    }
}
