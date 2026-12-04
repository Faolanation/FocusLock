using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;

namespace FocusLock;

internal static class Dialogs
{
    internal static Brush Brush(FrameworkElement element, string key) => (Brush)element.FindResource(key);
    internal static TextBlock Text(string value, double size = 14) =>
        new() { Text = value, FontSize = size, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 9) };
    internal static Button Button(string value, RoutedEventHandler click)
    {
        var button = new Button { Content = value, Margin = new Thickness(6, 0, 0, 0), MinWidth = 78 };
        button.Click += click;
        return button;
    }

    private static (Window Window, StackPanel Panel) Sheet(Window owner, string title, double width)
    {
        var panel = new StackPanel { Margin = new Thickness(24) };
        var window = new Window
        {
            Title = title + " · FocusLock", Owner = owner, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize, Width = Math.Min(width, SystemParameters.WorkArea.Width - 20),
            MaxHeight = SystemParameters.WorkArea.Height, ShowInTaskbar = false
        };
        window.Content = new ScrollViewer { Content = panel, Background = Brush(window, "Paper"), VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var heading = Text(title, 23); heading.FontWeight = FontWeights.SemiBold; panel.Children.Add(heading);
        return (window, panel);
    }

    private static StackPanel Buttons(Panel panel)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 13, 0, 0) };
        panel.Children.Add(row); return row;
    }

    public static SiteRule? Site(Window owner)
    {
        var (win, panel) = Sheet(owner, "添加网页", 492);
        panel.Children.Add(Text("输入域名以允许整站，或粘贴完整网址以允许指定网页。"));
        var field = new TextBox { MinHeight = 36, MaxLength = 2048 };
        System.Windows.Automation.AutomationProperties.SetName(field, "域名或完整网址");
        panel.Children.Add(field);
        var hint = Text("例如 mcgill.ca 仅允许该域名。*.mcgill.ca 允许其子域名。", 12);
        hint.Margin = new Thickness(0, 9, 0, 4); hint.Foreground = Brush(win, "Quiet"); panel.Children.Add(hint);
        var error = Text("", 12); error.Foreground = Brush(win, "ErrorInk"); panel.Children.Add(error);
        SiteRule? result = null;
        var buttons = Buttons(panel);
        var cancel = Button("取消", (_, _) => win.DialogResult = false); cancel.IsCancel = true; buttons.Children.Add(cancel);
        var add = Button("添加", (_, _) =>
        {
            try { result = SiteRule.Parse(field.Text); win.DialogResult = true; }
            catch (FormatException e) { error.Text = e.Message; field.Focus(); }
        });
        add.IsDefault = true; add.Style = (Style)win.FindResource("Primary"); buttons.Children.Add(add);
        win.ContentRendered += (_, _) => field.Focus();
        win.ShowDialog(); return result;
    }

    public static void Chrome(Window owner, string directory, ChromeLink link)
    {
        var (win, panel) = Sheet(owner, "连接常用的 Chrome", 525);
        panel.Children.Add(Text("在你平时登录网站的 Chrome 配置中，打开扩展程序页，启用「开发者模式」，点「加载未打包的扩展程序」，选择下面的文件夹。", 14));
        var path = new TextBox { Text = directory, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 5, 0, 9) };
        panel.Children.Add(path);
        var status = Text("等待 Chrome 扩展连接…", 13); panel.Children.Add(status);
        var row = Buttons(panel);
        row.Children.Add(Button("复制路径", (_, _) => { try { Clipboard.SetText(directory); } catch { path.SelectAll(); path.Focus(); } }));
        row.Children.Add(Button("打开扩展程序页", (_, _) =>
        {
            try { ChromeNative.OpenChrome("chrome://extensions/"); }
            catch (Exception e) { status.Text = e.Message; }
        }));
        var close = Button("完成", (_, _) => win.Close()); row.Children.Add(close);
        void Update() { if (link.Connected) win.Close(); }
        link.Changed += Update;
        try { if (!link.Connected) win.ShowDialog(); } finally { link.Changed -= Update; }
    }

    public static AllowedApp? App(Window owner, DesktopWindows desktop)
    {
        var (win, panel) = Sheet(owner, "添加应用", 535);
        panel.Children.Add(Text("选择已打开的窗口，或从磁盘选择应用的 .exe 文件。"));
        var choices = desktop.Choices();
        var list = new ListBox { Height = 195, Background = Brush(win, "Paper"), BorderBrush = Brush(win, "Rule") };
        foreach (var choice in choices)
        {
            var row = new StackPanel { Margin = new Thickness(6, 3, 6, 3) };
            row.Children.Add(new TextBlock { Text = choice.App.Name, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
            row.Children.Add(new TextBlock { Text = choice.Caption, FontSize = 11, Foreground = Brush(win, "Quiet"), TextTrimming = TextTrimming.CharacterEllipsis });
            list.Items.Add(new ListBoxItem { Content = row, Tag = choice.App, ToolTip = choice.App.Path });
        }
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        panel.Children.Add(list);
        var help = Text(choices.Count == 0 ? "当前没有可选窗口，可从文件选择。" : "浏览器中的工作网页请加入网页白名单。", 12);
        help.Margin = new Thickness(0, 8, 0, 0); help.Foreground = Brush(win, "Quiet"); panel.Children.Add(help);
        var rowButtons = Buttons(panel);
        AllowedApp? result = null;
        rowButtons.Children.Add(Button("从文件选择…", (_, _) =>
        {
            var file = new OpenFileDialog { Title = "选择允许使用的应用", Filter = "应用程序 (*.exe)|*.exe", CheckFileExists = true };
            if (file.ShowDialog(win) != true) return;
            try { result = AppRules.FromPath(file.FileName); win.DialogResult = true; }
            catch (Exception e) { help.Text = e.Message; help.Foreground = Brush(win, "ErrorInk"); }
        }));
        var cancel = Button("取消", (_, _) => win.DialogResult = false); cancel.IsCancel = true; rowButtons.Children.Add(cancel);
        void Accept() { if (list.SelectedItem is ListBoxItem { Tag: AllowedApp app }) { result = app; win.DialogResult = true; } }
        var ok = Button("添加选中应用", (_, _) => Accept());
        ok.IsDefault = true; ok.IsEnabled = false; ok.Style = (Style)win.FindResource("Primary"); rowButtons.Children.Add(ok);
        list.SelectionChanged += (_, _) => ok.IsEnabled = list.SelectedItem != null;
        list.MouseDoubleClick += (_, _) => Accept();
        win.ShowDialog(); return result;
    }

    public static Window Break(Window owner, bool duringFocus, int minutes, Action<SessionKind, int> choose)
    {
        var (win, panel) = Sheet(owner, duringFocus ? "活动休息" : "选择休息模式", 448);
        var free = new RadioButton { Content = "自由休息", FontWeight = FontWeights.SemiBold };
        if (duringFocus)
        {
            panel.Children.Add(Text("离开屏幕活动一下。白名单窗口也会暂时收起，休息结束后自动继续剩余的专注时间。"));
        }
        else
        {
            var locked = new RadioButton { Content = "活动休息", IsChecked = true, FontWeight = FontWeights.SemiBold };
            panel.Children.Add(locked);
            var lockedHint = Text("暂时收起普通应用和网页，起身活动。", 13);
            lockedHint.Margin = new Thickness(18, 4, 0, 12); panel.Children.Add(lockedHint);
            panel.Children.Add(free);
            var freeHint = Text("自由使用电脑上的应用和网站，到点提醒。", 13);
            freeHint.Margin = new Thickness(18, 4, 0, 12); panel.Children.Add(freeHint);
        }
        var length = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 5, 0, 0) };
        length.Children.Add(new TextBlock { Text = "休息时长", VerticalAlignment = VerticalAlignment.Center });
        var field = new TextBox { Text = minutes.ToString(), MaxLength = 4, Width = 65, Margin = new Thickness(10, 0, 7, 0), HorizontalContentAlignment = HorizontalAlignment.Center };
        System.Windows.Automation.AutomationProperties.SetName(field, "休息分钟");
        length.Children.Add(field); length.Children.Add(new TextBlock { Text = "分钟", VerticalAlignment = VerticalAlignment.Center });
        panel.Children.Add(length);
        var validation = Text("", 12); validation.Foreground = Brush(win, "ErrorInk");
        validation.Margin = new Thickness(0, 4, 0, 0); panel.Children.Add(validation);
        var row = Buttons(panel);
        var cancel = Button("取消", (_, _) => win.DialogResult = false); cancel.IsCancel = true; row.Children.Add(cancel);
        var start = Button("开始休息", (_, _) =>
        {
            if (!int.TryParse(field.Text.Trim(), out int value) || value is < 1 or > 1440) return;
            choose(!duringFocus && free.IsChecked == true ? SessionKind.FreeBreak : SessionKind.ActivityBreak, value);
            win.DialogResult = true;
        });
        start.Style = (Style)win.FindResource("Primary"); start.IsDefault = true; row.Children.Add(start);
        void Validate()
        {
            start.IsEnabled = int.TryParse(field.Text.Trim(), out int value) && value is >= 1 and <= 1440;
            validation.Text = start.IsEnabled ? "" : "请输入 1 至 1440 分钟。";
            validation.Visibility = start.IsEnabled ? Visibility.Collapsed : Visibility.Visible;
        }
        field.TextChanged += (_, _) => Validate(); Validate();
        win.ContentRendered += (_, _) => { field.Focus(); field.SelectAll(); };
        return win;
    }

    public static Window Reason(Window owner, bool interrupted, Func<string, string?> commit, string activity = "专注")
    {
        var (win, panel) = Sheet(owner, interrupted ? "补记中断原因" : "提前结束" + activity, 486);
        panel.Children.Add(Text(interrupted ? $"上一次{activity}意外中断。写下当时发生了什么，再开始下一轮。"
            : "发生了什么？为什么需要现在处理？理由会保存在本机的专注记录中。"));
        var field = new TextBox { MinHeight = 110, MaxLength = 2000, TextWrapping = TextWrapping.Wrap, AcceptsReturn = true, VerticalContentAlignment = VerticalAlignment.Top,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = 180 };
        System.Windows.Automation.AutomationProperties.SetName(field, "退出理由");
        panel.Children.Add(field);
        var counter = Text("", 12); counter.Margin = new Thickness(0, 8, 0, 0); counter.Foreground = Brush(win, "Quiet"); panel.Children.Add(counter);
        var error = Text("", 12); error.Foreground = Brush(win, "ErrorInk"); panel.Children.Add(error);
        var row = Buttons(panel);
        var cancel = Button(interrupted ? "稍后填写" : "继续" + activity, (_, _) => win.DialogResult = false);
        cancel.IsCancel = true; row.Children.Add(cancel);
        var save = Button(interrupted ? "保存理由" : "记录并结束", (_, _) =>
        {
            string? issue = commit(field.Text);
            if (issue == null) win.DialogResult = true;
            else { error.Text = issue; field.Focus(); }
        });
        save.Style = (Style)win.FindResource("Primary"); row.Children.Add(save);
        void Validate()
        {
            int count = ExitReason.Count(field.Text);
            save.IsEnabled = ExitReason.Problem(field.Text) == null;
            counter.Text = count >= ExitReason.Minimum && !save.IsEnabled ? ExitReason.Problem(field.Text) :
                $"已写 {count} 个有效字符，至少需要 {ExitReason.Minimum} 个。";
        }
        field.TextChanged += (_, _) => Validate(); Validate();
        win.ContentRendered += (_, _) => field.Focus();
        return win;
    }
}
