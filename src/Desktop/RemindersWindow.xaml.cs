using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using WindowsCalendar.Desktop.Widgets;

namespace WindowsCalendar.Desktop;

internal partial class RemindersWindow : Window
{
    private readonly CalendarBook book;
    private readonly PanelState state;
    private readonly AccountWorkspace? accounts;
    private readonly Action settings;
    private bool dark, writingQuery;
    private double previousWidth = 280;
    private (string? Id, TaskFilter Filter, bool Done) previousView;
    private bool Inactive => state.Privacy || !book.Demo && state.Paused;
    internal TaskCard Card { get; }

    internal RemindersWindow(CalendarBook book, PanelState state, AccountWorkspace? accounts,
        SavedConnections preferences, Action settings)
    {
        this.book = book;
        this.state = state;
        this.accounts = accounts;
        this.settings = settings;
        InitializeComponent();
        dark = Palette.ResolveDark(state.Theme);
        MacFrame.Prepare(this, 58, dark);
        Card = new TaskCard(book, state, settings, accounts, preferences, full: true);
        ContentPane.Child = Card;
        Card.NavigationChanged += RenderNavigation;
        Card.ClearTags.Click += (_, _) => Search([]);
        ToggleSidebar.Click += (_, _) => ShowSidebar(SideWidth.Width.Value == 0);
        Create.Click += (_, _) => Card.AddFrom(Create);
        Section.Click += (_, _) => Card.ManageList("createSection", Card.CurrentList);
        More.Click += (_, _) => ShowActions();
        AddList.Click += (_, _) =>
        {
            if (Inactive) return;
            if (accounts?.ReminderUI?.CanCreateList == true) Card.ManageList("createList", Card.CurrentList);
            else settings();
        };
        Query.TextChanged += (_, _) => Search(Card.FilterTags);
        ClearQuery.Click += (_, _) => { Query.Clear(); Query.Focus(); };
        PreviewKeyDown += KeyPressed;
        Closing += (_, args) => { if (!CanExit()) args.Cancel = true; };
        Closed += (_, _) =>
        {
            if (Card.ContextMenu != null) Card.ContextMenu.IsOpen = false;
            Card.NavigationChanged -= RenderNavigation;
        };
        RenderNavigation();
    }

    private void KeyPressed(object sender, KeyEventArgs e)
    {
        if (Inactive || e.Handled) return;
        bool control = Keyboard.Modifiers == ModifierKeys.Control;
        if (control && e.Key == Key.F)
        {
            Query.Focus();
            Query.SelectAll();
        }
        else if (control && e.Key == Key.N && Create.IsEnabled) Card.AddFrom(Create);
        else if (control && e.Key == Key.H && !Card.CompletedOnly) Card.ToggleCompleted();
        else if (control && e.Key == Key.S && Card.NoteChanged) Card.SaveDraft();
        else if (control && e.Key is >= Key.D1 and <= Key.D6) OpenSmart(e.Key - Key.D1);
        else if (Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && e.Key == Key.N && AddList.IsEnabled)
            AddList.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        else if (e.Key == Key.Escape && Query.IsKeyboardFocusWithin && Query.Text.Length > 0) Query.Clear();
        else if (e.Key == Key.Escape && Query.IsKeyboardFocusWithin && Card.FilterTags.Length > 0) Search([]);
        else if (e.Key == Key.Escape && Card.SelectionBar.Visibility == Visibility.Visible)
            Card.FinishSelection.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        else if (e.Key == Key.F2 && !Card.IsKeyboardFocusWithin && Card.CurrentList is { } id &&
            accounts?.Reminders?.Target(id) is { Writable: true, Account.CanManage: true, List.Version: not null })
            Card.ManageList("renameList", id);
        else return;
        e.Handled = true;
    }

    private void ShowSidebar(bool visible)
    {
        if (visible == (SideWidth.Width.Value > 0)) return;
        if (!visible) previousWidth = SideWidth.ActualWidth > 0 ? SideWidth.ActualWidth : SideWidth.Width.Value;
        SideWidth.MinWidth = visible ? 236 : 0;
        SideWidth.Width = new(visible ? previousWidth : 0);
        Sidebar.Visibility = Divider.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        ToggleSidebar.ToolTip = visible ? "隐藏边栏" : "显示边栏";
    }

    private void ShowActions()
    {
        if (Inactive) return;
        if (Card.ContextMenu is not { } menu) { settings(); return; }
        menu.PlacementTarget = More;
        menu.Placement = PlacementMode.Bottom;
        menu.Closed += Restore;
        menu.IsOpen = true;
        void Restore(object sender, RoutedEventArgs e)
        {
            menu.Closed -= Restore;
            menu.ClearValue(ContextMenu.PlacementTargetProperty);
            menu.ClearValue(ContextMenu.PlacementProperty);
        }
    }

    internal bool CanExit() => !(Inactive && Card.NoteChanged) && Card.FinishEditing();

    internal void GoTo(string? id, TaskFilter filter)
    {
        if (Inactive) return;
        if (Card.CurrentList == id && Card.SmartList == filter && !Card.CompletedOnly && !Card.HasSearch)
            RefreshData();
        else Card.Navigate(id, filter);
    }

    internal void RefreshData()
    {
        dark = Palette.ResolveDark(state.Theme);
        MacFrame.Theme(this, dark);
        Card.ReloadOrder();
        Card.Render();
        RenderNavigation();
    }

    private void Search(string[] tags)
    {
        if (writingQuery || Inactive) return;
        string query = Query.Text.Trim();
        if (query == Card.Search && tags.SequenceEqual(Card.FilterTags)) { SyncQuery(); return; }
        if (!Card.HasSearch) previousView = (Card.CurrentList, Card.SmartList, Card.CompletedOnly);
        bool changed = query.Length == 0 && tags.Length == 0
            ? Card.ShowView(previousView.Id, previousView.Filter, previousView.Done)
            : Card.ShowView(null, TaskFilter.All, previousView.Done, query, tags);
        if (!changed) SyncQuery();
    }

    private void SyncQuery()
    {
        writingQuery = true;
        if (Card.Search != Query.Text.Trim() || Inactive) Query.Text = Inactive ? "" : Card.Search;
        ClearQuery.Visibility = Query.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        writingQuery = false;
    }

    private void RenderNavigation()
    {
        SyncQuery();
        SmartTiles.Children.Clear();
        ListRows.Children.Clear();
        Suspended.Visibility = Inactive ? Visibility.Visible : Visibility.Collapsed;
        StateLabel.Text = state.Privacy ? "已隐藏内容" : "已暂停读取";
        Sidebar.IsEnabled = ToggleSidebar.IsEnabled = More.IsEnabled = Query.IsEnabled = !Inactive;
        if (Inactive)
        {
            Heading.Text = Count.Text = "";
            Heading.ToolTip = null;
            Section.IsEnabled = Create.IsEnabled = AddList.IsEnabled = false;
            return;
        }
        var selected = Card.CurrentList;
        var target = accounts?.Reminders?.Target(selected);
        var view = SmartViews.First(v => Card.SmartList == v.Filter && Card.CompletedOnly == v.Done);
        Heading.Text = Card.FilterTags.Length > 0 ? string.Join("  ", Card.FilterTags) :
            Card.Search.Length > 0 ? $"“{Card.Search}”的搜索结果" : selected == null ? view.Name :
            target?.Account.ListName(target.List) ?? book.TaskLists.GetValueOrDefault(selected) ?? DemoWorkspace.SourceName(DemoWorkspace.TaskSource);
        Heading.ToolTip = Heading.Text;
        Count.Text = Card.ResultCount.ToString();
        Count.Visibility = Card.HasSearch ? Visibility.Visible : Visibility.Collapsed;
        Heading.Foreground = Count.Foreground = Card.HasSearch ? (Brush)FindResource("MacText") :
            selected == null ? Accent(view) : Card.ListBrush(selected);
        Create.Background = selected != null ? Card.ListBrush(selected) :
            Card.HasSearch || Card.SmartList == TaskFilter.All ? (Brush)FindResource("MacBlue") : Accent(view);
        Create.IsEnabled = Card.Add.Visibility == Visibility.Visible && !Card.CompletedOnly;
        Create.ToolTip = Card.CompletedOnly ? "请在其他列表中新建提醒事项" :
            Create.IsEnabled ? "新建提醒事项  Ctrl+N" : "请先接入可写清单";
        Section.IsEnabled = target is { Writable: true, Account.CanManage: true,
            List.SectionsLoaded: true, List.Version: not null } && accounts?.ReminderUI is { Pending: null };
        Section.ToolTip = Section.IsEnabled ? "新建分区" : "请先选择支持分区的 iCloud 列表";
        More.ToolTip = Card.ContextMenu == null ? "设置" : "更多";
        AddList.IsEnabled = !book.Demo && accounts?.ReminderUI?.Pending == null;
        AddList.ToolTip = book.Demo ? "离线演示使用固定清单" :
            accounts?.ReminderUI?.CanCreateList == true ? "添加列表  Ctrl+Shift+N" : "前往设置接入新版 iCloud 提醒事项";
        DrawSmartTiles();
        DrawSources();
    }
}
