using System.Diagnostics;
using System.IO;
using System.Windows.Controls;
using WindowsCalendar.Desktop.Widgets;

namespace WindowsCalendar.Desktop;

internal partial class SettingsWindow
{
    private Action? syncFontChoices;
    internal void SyncFontChoices() => syncFontChoices?.Invoke();

    internal void BindFonts(FontCatalog catalog, Action refresh)
    {
        const string hint = "选择后立即生效。将有权使用的 TTF 或 OTF 放入本地字体文件夹，重启应用后即可选择。";
        var names = catalog.Choices.ToList();
        var saved = state.Fonts ?? new FontPreferences();
        bool loading = true;
        bool missing = false;
        void Bind(ComboBox box, string first, string? key)
        {
            box.ItemsSource = names.Select(f => f.Label).Prepend(first).ToArray();
            box.SelectedIndex = catalog.Find(key) is { } match ? names.IndexOf(match) + 1 : 0;
            missing |= key != null && box.SelectedIndex == 0;
            box.SelectionChanged += (_, _) => { if (!loading) Apply(); };
        }
        string? Key(ComboBox box) => box.SelectedIndex > 0 ? names[box.SelectedIndex - 1].Key : null;
        void Apply()
        {
            var selected = new FontPreferences(Key(ChineseFont), Key(LatinFont), Key(DisplayFont), Key(DateFont));
            state.Fonts = selected == new FontPreferences() ? null : selected;
            WidgetFonts.Apply(state.Fonts, catalog);
            FontHint.Text = selected.Numerals != null && WidgetFonts.Numerals == null
                ? "所选字体缺少完整数字，已回退到自绘数字。" : hint;
            refresh();
        }
        Bind(ChineseFont, "系统默认", saved.Chinese);
        Bind(LatinFont, "系统默认", saved.Latin);
        Bind(DisplayFont, "跟随英文与数字", saved.Display);
        Bind(DateFont, "自绘数字", saved.Numerals);
        FontHint.Text = missing ? "部分已选字体不可用，已使用默认字体。重新添加字体后请重启应用。" : hint;
        loading = false;
        syncFontChoices = () =>
        {
            var current = state.Fonts ?? new();
            int Index(string? key) => catalog.Find(key) is { } match ? names.IndexOf(match) + 1 : 0;
            loading = true;
            ChineseFont.SelectedIndex = Index(current.Chinese);
            LatinFont.SelectedIndex = Index(current.Latin);
            DisplayFont.SelectedIndex = Index(current.Display);
            DateFont.SelectedIndex = Index(current.Numerals);
            loading = false;
        };
        ResetFonts.Click += (_, _) =>
        {
            loading = true;
            ChineseFont.SelectedIndex = LatinFont.SelectedIndex = DisplayFont.SelectedIndex = DateFont.SelectedIndex = 0;
            loading = false;
            Apply();
        };
        OpenFonts.Click += (_, _) =>
        {
            try
            {
                Directory.CreateDirectory(FontCatalog.Folder);
                Process.Start(new ProcessStartInfo(FontCatalog.Folder) { UseShellExecute = true });
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                FontHint.Text = "无法打开本地字体文件夹，请检查目录权限。";
            }
        };
    }
}
