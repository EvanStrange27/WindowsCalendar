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
        else if (kind == SourceKind.Reminders)
        {
            Heading.Text = "连接 iCloud 提醒事项";
            Hint.Text = "导入本机登录或使用 Apple 账户";
            Badge.Background = new LinearGradientBrush(Color.FromRgb(255, 182, 63), Color.FromRgb(255, 125, 14), 90);
        }
        else
        {
            Heading.Text = "选择 Outlook 任务清单";
            Hint.Text = "从这台电脑的经典 Outlook 读取待办";
            Cloud.Visibility = Visibility.Collapsed;
            List.Visibility = Visibility.Visible;
            Badge.Background = new LinearGradientBrush(Color.FromRgb(255, 141, 100), Color.FromRgb(255, 56, 60), 90);
        }
        if (kind != SourceKind.ICloud)
        {
            Height = 57;
            Heading.FontSize = 15;
            Hint.FontSize = 12;
            Hint.Margin = new(0, 2, 0, 0);
            Hint.TextTrimming = TextTrimming.CharacterEllipsis;
            Hint.TextWrapping = TextWrapping.NoWrap;
            BadgeArea.LayoutTransform = new ScaleTransform(0.77, 0.77);
        }
        if (hint != null) Hint.Text = hint;
        AutomationProperties.SetName(ConnectButton, Heading.Text);
        AutomationProperties.SetHelpText(ConnectButton, Hint.Text);
        AutomationProperties.SetAutomationId(ConnectButton, kind switch { SourceKind.ICloud => "ConnectCalendar",
            SourceKind.Reminders => "ConnectReminders", _ => "ConnectTasks" });
        ConnectButton.Click += (_, _) => connect();
    }
}
