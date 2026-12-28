// 界面：一个小窗口，几页来回换；要客户点头时盖一层弹窗。
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace FoxranAssist
{
    public class MainWindow : Window, IConsent
    {
        const int AskSeconds = 60, PictureSeconds = 120;
        const string Letters = "ABCDEFGHJKMNPQRSTUVWXYZ23456789";
        static readonly Brush Ink = Of("#18181B"), Gray = Of("#71717A"), Line = Of("#E4E4E7"), Paper = Of("#FAFAFA"), Green = Of("#15803D"), Amber = Of("#B45309"), Red = Of("#EF4444");

        readonly Grid page = new Grid(), cover = new Grid { Background = Of("#59000000"), Visibility = Visibility.Collapsed };
        readonly DispatcherTimer clock = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        Session session;
        Offer offer;
        Uri server;
        TextBlock left, status, doing;
        Ellipse dot;
        UIElement spinner;
        StackPanel log;
        Island island;
        bool closing;
        readonly SemaphoreSlim asking = new SemaphoreSlim(1, 1);  // 弹窗一次只放一个，后来的排队

        public MainWindow(Uri server, string code = "")
        {
            this.server = server;
            Title = "Foxran 远程协助";
            Width = 420; Height = Math.Min(700, SystemParameters.WorkArea.Height);
            WindowStyle = WindowStyle.None; ResizeMode = ResizeMode.CanMinimize; WindowStartupLocation = WindowStartupLocation.CenterScreen;
            Background = Paper; Foreground = Ink;
            FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI"); FontSize = 14;
            TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
            UseLayoutRounding = true;
            Resources = (ResourceDictionary)XamlReader.Parse(Styles.Xaml);
            Icon = Picture("logo.png");

            var root = new Grid();
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(46) });
            root.RowDefinitions.Add(new RowDefinition());
            root.Children.Add(TitleBar());
            Grid.SetRow(page, 1);
            root.Children.Add(page);
            Grid.SetRow(cover, 1);
            root.Children.Add(cover);
            Content = new Border { BorderBrush = Of("#D4D4D8"), BorderThickness = new Thickness(1), Child = root };

            clock.Tick += delegate { Tick(); };
            SourceInitialized += delegate { RoundCorners(); };
            Closing += OnClosing;
            ShowCode("", code);
        }

        // ---- 小零件 ----

        public static Brush Of(string color)
        {
            var brush = (Brush)new BrushConverter().ConvertFromString(color);
            brush.Freeze();
            return brush;
        }

        public static BitmapSource Picture(string name)
        {
            using (Stream stream = typeof(MainWindow).Assembly.GetManifestResourceStream(name))
                return BitmapFrame.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        }

        public static TextBlock Say(string text, double size = 14, Brush color = null, bool bold = false, double top = 0)
        {
            return new TextBlock { Text = text, FontSize = size, Foreground = color ?? Ink, FontWeight = bold ? FontWeights.Bold : FontWeights.Normal, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, top, 0, 0) };
        }

        Button Push(string text, string style, Action act)
        {
            var button = new Button { Content = text, Style = (Style)Resources[style] };
            button.Click += delegate { act(); };
            return button;
        }

        static Grid Pair(UIElement first, UIElement second)
        {
            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
            row.ColumnDefinitions.Add(new ColumnDefinition());
            Grid.SetColumn(second, 2);
            row.Children.Add(first);
            row.Children.Add(second);
            return row;
        }

        static Border Card(UIElement inside, double padding = 14)
        {
            return new Border { Background = Brushes.White, BorderBrush = Line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(padding), Child = inside };
        }

        public static Shape Mark(string data, Brush color, double size, double thick = 1.6)
        {
            return new System.Windows.Shapes.Path { Data = Geometry.Parse(data), Stroke = color, StrokeThickness = thick, Width = size, Height = size, Stretch = Stretch.Uniform, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round, VerticalAlignment = VerticalAlignment.Center };
        }
        const string Tick_ = "M0,5 L4,9 L12,0", Cross = "M0,0 L10,10 M10,0 L0,10", Down = "M0,0 L5,5 L10,0";

        UIElement TitleBar()
        {
            var bar = new Border { Background = Paper, BorderBrush = Line, BorderThickness = new Thickness(0, 0, 0, 1) };
            var row = new DockPanel { LastChildFill = false, Margin = new Thickness(16, 0, 4, 0) };
            var face = new Border { Width = 26, Height = 26, CornerRadius = new CornerRadius(7), Background = new ImageBrush(Picture("logo.png")), VerticalAlignment = VerticalAlignment.Center };
            RenderOptions.SetBitmapScalingMode(face, BitmapScalingMode.HighQuality);
            row.Children.Add(face);
            TextBlock name = Say("Foxran 远程协助", 14, null, true);
            name.Margin = new Thickness(10, 0, 0, 0);
            name.VerticalAlignment = VerticalAlignment.Center;
            row.Children.Add(name);
            foreach (string shape in new[] { Cross, "M0,0 H10" })
            {
                bool shut = shape == Cross;
                Button button = Push("", "Plain", delegate { if (shut) Close(); else WindowState = WindowState.Minimized; });
                Shape mark = Mark(shape, Ink, 12, 1.3);
                if (!shut) { mark.Height = 2; mark.Stretch = Stretch.Fill; }
                button.Content = mark;
                button.Width = 40; button.Height = 36;
                AutomationProperties.SetName(button, shut ? "关闭" : "最小化");
                DockPanel.SetDock(button, Dock.Right);
                row.Children.Add(button);
            }
            bar.Child = row;
            bar.MouseLeftButtonDown += delegate(object sender, MouseButtonEventArgs e) { if (e.ButtonState == MouseButtonState.Pressed) DragMove(); };
            return bar;
        }

        [DllImport("dwmapi.dll")]
        static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

        [DllImport("kernel32.dll")]
        static extern uint SetThreadExecutionState(uint flags);

        /// <summary>协助时别自动睡眠，睡了就断线。屏幕照常可以关，结束就恢复。</summary>
        static void StayAwake(bool on) { SetThreadExecutionState(on ? 0x80000001u : 0x80000000u); }

        void RoundCorners()
        {
            int round = 2;
            try { DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, 33, ref round, 4); }  // Win10 没有这个属性，返回错误码而已
            catch (DllNotFoundException) { }
        }

        /// <summary>上面放内容，底下固定放按钮。</summary>
        void Show(UIElement body, UIElement foot)
        {
            var frame = new DockPanel { Margin = new Thickness(24) };
            DockPanel.SetDock(foot, Dock.Bottom);
            frame.Children.Add(foot);
            frame.Children.Add(body);
            page.Children.Clear();
            page.Children.Add(frame);
        }

        // ---- 1 输入配对码 ----

        public void ShowCode(string error, string ready = "")
        {
            TextBlock head = Say("输入配对码", 26, null, true), hint = Say("请向帮助你的人索取 8 位配对码", 14, Gray, false, 10);
            head.HorizontalAlignment = hint.HorizontalAlignment = HorizontalAlignment.Center;
            var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            stack.Children.Add(head);
            stack.Children.Add(hint);

            var cells = new List<Border>();
            var row = new Grid { Margin = new Thickness(0, 26, 0, 0), Height = 54 };
            var line = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
            for (int i = 0; i < 8; i++)
            {
                if (i == 4)
                {
                    TextBlock dash = Say("–", 16, Gray);
                    dash.VerticalAlignment = VerticalAlignment.Center;
                    dash.Margin = new Thickness(4, 0, 5, 0);
                    line.Children.Add(dash);
                }
                var letter = new TextBlock { FontSize = 23, FontWeight = FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                var cell = new Border { Width = 39, Height = 54, CornerRadius = new CornerRadius(8), Background = Brushes.White, BorderBrush = Line, BorderThickness = new Thickness(1), Margin = new Thickness(0, 0, 5, 0), Child = letter };
                cells.Add(cell);
                line.Children.Add(cell);
            }
            // 真正接收输入的是盖在上面的透明文本框：粘贴、退格、读屏软件都照常
            var input = new TextBox { Opacity = 0, MaxLength = 20, CharacterCasing = CharacterCasing.Upper };
            InputMethod.SetIsInputMethodEnabled(input, false);
            AutomationProperties.SetName(input, "配对码");
            row.Children.Add(line);
            row.Children.Add(input);
            stack.Children.Add(row);

            TextBlock wrong = Say(error, 13, Red, false, 10);
            AutomationProperties.SetLiveSetting(wrong, AutomationLiveSetting.Assertive);
            wrong.TextAlignment = TextAlignment.Center;
            stack.Children.Add(wrong);

            var address = new TextBox { Style = (Style)Resources["Field"], Text = server == null ? "" : server.ToString().TrimEnd('/'), Margin = new Thickness(0, 6, 0, 0) };
            InputMethod.SetIsInputMethodEnabled(address, false);
            AutomationProperties.SetName(address, "服务器地址");
            Button go = null;
            Action paint = delegate {
                string code = CodeOf(input.Text);
                for (int i = 0; i < 8; i++)
                {
                    ((TextBlock)cells[i].Child).Text = i < code.Length ? code[i].ToString() : "";
                    bool here = input.IsKeyboardFocused && i == Math.Min(code.Length, 7);
                    cells[i].BorderBrush = wrong.Text.Length > 0 ? Red : here ? Ink : Line;
                    cells[i].BorderThickness = new Thickness(here ? 2 : 1);
                }
                go.IsEnabled = code.Length == 8;
            };
            go = Push("连接", "Dark", async delegate {
                Uri found = Session.ParseServer(address.Text);
                if (found == null) { wrong.Text = "服务器地址不对。要用 https:// 开头的地址"; paint(); return; }
                server = found;
                string code = CodeOf(input.Text), problem = "";
                go.IsEnabled = false;
                go.Content = "正在连接…";
                var trying = new Session(server, this);
                try { offer = await trying.Look(code); }
                catch (ServerSaid said) { problem = said.Message; }
                catch (HttpRequestException) { problem = "连不上服务器，检查一下网络和服务器地址"; }
                catch (OperationCanceledException) { problem = "服务器很久没有回应，再试一次"; }
                catch (KeyNotFoundException) { problem = "这个地址不是 Foxran 服务器"; }
                if (problem.Length == 0) { session = trying; ShowOffer(code); return; }
                go.Content = "连接";
                wrong.Text = problem;
                paint();
            });
            go.Margin = new Thickness(0, 14, 0, 0);
            go.IsDefault = true;
            input.TextChanged += delegate { wrong.Text = ""; paint(); };
            input.GotKeyboardFocus += delegate { input.CaretIndex = input.Text.Length; paint(); };
            input.LostKeyboardFocus += delegate { paint(); };
            stack.Children.Add(go);

            // 地址一般已经从文件名里读到了，收成一行小字
            var where = new StackPanel { Margin = new Thickness(0, 16, 0, 0) };
            var edit = new StackPanel { Visibility = server == null ? Visibility.Visible : Visibility.Collapsed };
            edit.Children.Add(Say("服务器地址", 13, Gray));
            edit.Children.Add(address);
            if (server != null)
            {
                var small = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
                small.Children.Add(Say("服务器：" + server.Authority, 12, Gray));
                Button change = Push("更改", "Link", delegate { small.Visibility = Visibility.Collapsed; edit.Visibility = Visibility.Visible; address.Focus(); });
                small.Children.Add(change);
                where.Children.Add(small);
            }
            where.Children.Add(edit);
            stack.Children.Add(where);

            TextBlock foot = Say("只在你主动打开时运行，关掉窗口就断开", 12, Gray);
            foot.HorizontalAlignment = HorizontalAlignment.Center;
            Show(stack, foot);
            paint();
            Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(delegate {
                input.Focus();
                if (CodeOf(ready).Length != 8) return;
                input.Text = ready;  // 换成管理员身份重新打开的，接着走到同意页，不替客户同意
                go.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            }));
        }

        static string CodeOf(string text)
        {
            string code = new string((text ?? "").ToUpperInvariant().Where(c => Letters.IndexOf(c) >= 0).ToArray());
            return code.Length > 8 ? code.Substring(0, 8) : code;
        }

        // ---- 2 同意连接 ----

        public void Preview(Session session, Offer offer) { this.session = session; this.offer = offer; }

        public void ShowOffer(string code)
        {
            var stack = new StackPanel();
            stack.Children.Add(Say("允许远程协助这台电脑？", 23, null, true));
            var table = new StackPanel();
            string time = offer.Minutes % 60 == 0 ? offer.Minutes / 60 + " 小时" : offer.Minutes + " 分钟";
            foreach (var item in new[] { new[] { "协助人", offer.Operator }, new[] { "服务器", session.Server.Authority }, new[] { "最长时间", time } })
            {
                var row = new DockPanel { Height = 36 };
                TextBlock name = Say(item[0], 14, Gray), value = Say(item[1], 14, null, true);
                name.VerticalAlignment = value.VerticalAlignment = VerticalAlignment.Center;
                value.HorizontalAlignment = HorizontalAlignment.Right;
                value.TextWrapping = TextWrapping.NoWrap;
                value.TextTrimming = TextTrimming.CharacterEllipsis;
                value.Margin = new Thickness(16, 0, 0, 0);
                row.Children.Add(name);
                row.Children.Add(value);
                table.Children.Add(new Border { BorderBrush = Line, BorderThickness = new Thickness(0, table.Children.Count == 0 ? 0 : 1, 0, 0), Child = row });
            }
            Border card = Card(table, 14);
            card.Padding = new Thickness(14, 0, 14, 0);
            card.Margin = new Thickness(0, 12, 0, 14);
            stack.Children.Add(card);
            Dictionary<string, string> chosen = session.Permits.All();
            stack.Children.Add(Say("对方能做什么，由你来定", 14, null, true));
            stack.Children.Add(Choices(Permits.Kinds, chosen));
            stack.Children.Add(AdminRow(code));
            string note = "随时能改。对方还能查系统信息和日志；由 AI 助手协助操作，记录在对方服务器上留 30 天" + (session.Server.Scheme == "http" ? "。这个地址没有加密，只在自己的局域网里用" : "");
            stack.Children.Add(Say(note, 12, Gray, false, 12));

            Button yes = null;
            yes = Push("同意并连接", "Dark", async delegate {
                yes.IsEnabled = false;
                yes.Content = "正在连接…";
                string problem = "";
                session.Changed += delegate { Dispatcher.BeginInvoke(new Action(Refresh)); };
                session.Ended += delegate(string reason) { Dispatcher.BeginInvoke(new Action(delegate { ShowEnd(reason); })); };
                session.LiveStarted += delegate(Live live) { Dispatcher.BeginInvoke(new Action(delegate { Follow(live); })); };
                session.Permits.Take(chosen);
                try { await session.Join(code); }
                catch (ServerSaid said) { problem = said.Message; }
                catch (HttpRequestException) { problem = "连不上服务器，再试一次"; }
                catch (OperationCanceledException) { problem = "服务器很久没有回应，再试一次"; }
                if (problem.Length > 0) { session = null; ShowCode(problem); }
                else ShowWork();
            });
            Show(new ScrollViewer { Content = stack, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 0, 0, 12), Focusable = false }, Pair(Push("不同意", "Light", delegate { session = null; ShowCode(""); }), yes));
        }

        static readonly Dictionary<string, string[]> Words = new Dictionary<string, string[]> {
            { Permits.Folder, new[] { "看文件", "文件夹和文件内容" } }, { Permits.Picture, new[] { "看屏幕", "截图和实时画面" } }, { Permits.Run, new[] { "运行命令", "会改动电脑" } },
            { Permits.Write, new[] { "修改文件", "会改动电脑" } }, { Permits.Control, new[] { "键盘鼠标", "替你点击和打字" } }
        };
        static readonly string[][] Answers = { new[] { Permits.Ask, "每次问我" }, new[] { Permits.Always, "直接允许" }, new[] { Permits.Never, "不允许" } };

        /// <summary>逐项选：每次问我、直接允许、不允许。选了就写进 chosen，由调用的地方决定什么时候生效。</summary>
        UIElement Choices(string[] kinds, Dictionary<string, string> chosen)
        {
            var all = new StackPanel();
            foreach (string each in kinds)
            {
                string kind = each;
                bool risky = kind != Permits.Folder && kind != Permits.Picture;
                var names = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                names.Children.Add(Say(Words[kind][0], 14, null, true));
                names.Children.Add(Say(Words[kind][1], 12, risky ? Amber : Gray, false, 1));
                var bar = new StackPanel { Orientation = Orientation.Horizontal };
                foreach (string[] answer in Answers)
                {
                    string value = answer[0];
                    var one = new RadioButton { Style = (Style)Resources["Pick"], Content = answer[1], IsChecked = chosen[kind] == value };
                    AutomationProperties.SetName(one, Words[kind][0] + "：" + answer[1]);
                    one.Checked += delegate { chosen[kind] = value; };
                    bar.Children.Add(one);
                }
                var box = new Border { Background = Of("#F0F0F1"), CornerRadius = new CornerRadius(8), Padding = new Thickness(2), Child = bar, VerticalAlignment = VerticalAlignment.Center };
                DockPanel.SetDock(box, Dock.Right);
                var row = new DockPanel { Height = 50 };
                row.Children.Add(box);
                row.Children.Add(names);
                all.Children.Add(new Border { BorderBrush = Line, BorderThickness = new Thickness(0, all.Children.Count == 0 ? 0 : 1, 0, 0), Child = row });
            }
            Border card = Card(all, 12);
            card.Padding = new Thickness(12, 0, 10, 0);
            card.Margin = new Thickness(0, 8, 0, 6);
            return card;
        }

        UIElement AdminRow(string code)
        {
            bool already = Queries.IsAdmin();
            var row = new DockPanel { Margin = new Thickness(0, 6, 0, 0) };
            TextBlock said = Say(already ? "正以管理员身份运行，能修改系统设置" : "要重启服务、改系统设置，需要管理员身份", 12, already ? Green : Gray);
            said.VerticalAlignment = VerticalAlignment.Center;
            if (!already)
            {
                Button up = Push("用管理员身份重新打开", "Small", delegate { said.Text = Elevate(code); });
                up.Margin = new Thickness(10, 0, 0, 0);
                DockPanel.SetDock(up, Dock.Right);
                row.Children.Add(up);
            }
            row.Children.Add(said);
            return row;
        }

        /// <summary>由 Windows 弹提示问客户。换了进程，只把地址和配对码带过去，同意页还要客户自己点。</summary>
        string Elevate(string code)
        {
            var info = new System.Diagnostics.ProcessStartInfo(System.Reflection.Assembly.GetExecutingAssembly().Location, "--server " + session.Server.GetLeftPart(UriPartial.Authority) + " --code " + CodeOf(code)) { Verb = "runas", UseShellExecute = true };
            try { using (System.Diagnostics.Process.Start(info)) { } }
            catch (System.ComponentModel.Win32Exception error) { return error.NativeErrorCode == 1223 ? "你取消了，可以继续用普通身份连接" : "没打开：" + error.Message; }
            Dispatcher.BeginInvoke(new Action(Close));
            return "";
        }

        // ---- 3 协助中 ----

        public void ShowWork()
        {
            var body = new DockPanel();
            var top = new DockPanel();
            dot = new Ellipse { Width = 9, Height = 9, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
            status = Say("", 14, null, true);
            left = Say("", 13, Gray);
            left.HorizontalAlignment = HorizontalAlignment.Right;
            foreach (UIElement item in new UIElement[] { dot, status, left }) top.Children.Add(item);
            Border bar = Card(top, 13);
            DockPanel.SetDock(bar, Dock.Top);
            body.Children.Add(bar);

            var now = new DockPanel();
            var ring = new Grid { Width = 26, Height = 26, Margin = new Thickness(0, 0, 14, 0), RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = new RotateTransform() };
            ring.Children.Add(new Ellipse { Stroke = Line, StrokeThickness = 3 });
            ring.Children.Add(new System.Windows.Shapes.Path { Data = Geometry.Parse("M13,1.5 A11.5,11.5 0 0 1 21,21"), Stroke = Ink, StrokeThickness = 3 });
            ring.RenderTransform.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(0, 360, TimeSpan.FromSeconds(1.1)) { RepeatBehavior = RepeatBehavior.Forever });
            spinner = ring;
            var words = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            words.Children.Add(Say("当前操作", 12, Gray));
            doing = Say("", 15, null, true, 2);
            doing.TextWrapping = TextWrapping.NoWrap;
            doing.TextTrimming = TextTrimming.CharacterEllipsis;
            words.Children.Add(doing);
            now.Children.Add(ring);
            now.Children.Add(words);
            Border card = Card(now);
            card.Margin = new Thickness(0, 14, 0, 20);
            DockPanel.SetDock(card, Dock.Top);
            body.Children.Add(card);

            var head = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
            Button rule = Push("更改权限", "Link", ChangeRule);
            DockPanel.SetDock(rule, Dock.Right);
            head.Children.Add(rule);
            head.Children.Add(Say("操作记录", 16, null, true));
            DockPanel.SetDock(head, Dock.Top);
            body.Children.Add(head);
            log = new StackPanel();
            Border list = Card(new ScrollViewer { Content = log, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }, 0);
            list.VerticalAlignment = VerticalAlignment.Top;
            list.Margin = new Thickness(0, 0, 0, 18);
            body.Children.Add(list);
            Show(body, Push("断开连接", "Danger", delegate { Leave("你断开了连接"); }));
            clock.Start();
            StayAwake(true);
            Refresh();
        }

        void Refresh()
        {
            if (log == null || session == null) return;
            Brush color = session.Online ? Green : Amber;
            status.Text = session.Online ? "已连接" : "网络断了，正在重连";
            status.Foreground = dot.Fill = color;
            Tick();
            Op[] ops;
            lock (session.Ops) ops = session.Ops.ToArray();
            Op current = ops.LastOrDefault(op => !op.Finished);
            doing.Text = current == null ? "等待对方操作" : "正在" + current.Title;
            spinner.Visibility = current == null ? Visibility.Collapsed : Visibility.Visible;
            log.Children.Clear();
            if (ops.Length == 0)
            {
                TextBlock none = Say("还没有操作", 13, Gray);
                none.Margin = new Thickness(14);
                log.Children.Add(none);
            }
            foreach (Op op in ops.Reverse()) log.Children.Add(Row(op, log.Children.Count == 0));  // 新的在上面，不用自己往下翻
        }

        UIElement Row(Op op, bool first)
        {
            var row = new DockPanel { Height = 46, Background = Brushes.Transparent };
            TextBlock time = Say(op.At.ToString("HH:mm"), 12, Gray), name = Say(op.Title, 14);
            time.Width = 48;
            time.VerticalAlignment = name.VerticalAlignment = VerticalAlignment.Center;
            name.TextWrapping = TextWrapping.NoWrap;
            name.TextTrimming = TextTrimming.CharacterEllipsis;
            var state = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(8, 0, 0, 0) };
            bool good = op.Status == "完成" || op.Status == "你已同意" || op.Status == "已自动允许";
            Brush color = !op.Finished ? Gray : good ? Green : Amber;
            if (op.Finished)
            {
                Shape mark = Mark(good ? Tick_ : Cross, color, 9);
                mark.Margin = new Thickness(0, 0, 5, 0);
                state.Children.Add(mark);
            }
            TextBlock said = Say(op.Finished ? op.Status : "进行中", 12, color);
            said.VerticalAlignment = VerticalAlignment.Center;
            state.Children.Add(said);
            DockPanel.SetDock(state, Dock.Right);
            row.Children.Add(time);
            row.Children.Add(state);
            row.Children.Add(name);
            var button = new Button { Style = (Style)Resources["Row"], Content = row, ToolTip = "看具体内容" };
            AutomationProperties.SetName(button, op.Title + "，" + said.Text);
            button.Click += delegate { ShowDetail(op); };
            return new Border { Margin = new Thickness(14, 0, 14, 0), BorderBrush = Line, BorderThickness = new Thickness(0, first ? 0 : 1, 0, 0), Child = button };
        }

        public void ChangeRule()
        {
            if (cover.Visibility == Visibility.Visible) return;
            Dictionary<string, string> chosen = session.Permits.All();
            var stack = new StackPanel();
            stack.Children.Add(Say("对方能做什么？", 18, null, true));
            stack.Children.Add(Say("点确定后马上生效", 13, Gray, false, 6));
            stack.Children.Add(Choices(Permits.Kinds, chosen));
            Button done = Push("确定", "Dark", delegate { session.SetPermits(chosen); Uncover(); });
            done.Margin = new Thickness(0, 10, 0, 0);
            stack.Children.Add(done);
            Cover(stack);
        }

        void ShowDetail(Op op)
        {
            if (cover.Visibility == Visibility.Visible) return;
            var stack = new StackPanel();
            stack.Children.Add(Say(op.Title, 18, null, true));
            if (op.Reason.Length > 0) stack.Children.Add(Say("原因：" + op.Reason, 13, null, false, 8));
            string text = (op.Detail + (op.Output.Length > 0 ? "\n\n结果：\n" + op.Output : "")).Trim();
            stack.Children.Add(Code(text.Length > 0 ? text : "没有更多内容", 250));
            Button shut = Push("关闭", "Light", delegate { Uncover(); });
            shut.Margin = new Thickness(0, 14, 0, 0);
            stack.Children.Add(shut);
            Cover(stack);
        }

        static UIElement Code(string text, double tall)
        {
            var box = new TextBox { Text = text.Length > 20000 ? text.Substring(0, 20000) + "\n…（保存操作记录可以看全部）" : text, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, FontFamily = new FontFamily("Consolas, Microsoft YaHei UI"), FontSize = 12, BorderThickness = new Thickness(0), Background = Brushes.Transparent, Foreground = Ink, MaxHeight = tall, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            return new Border { Background = Paper, BorderBrush = Line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Padding = new Thickness(8), Margin = new Thickness(0, 10, 0, 0), Child = box };
        }

        void Tick()
        {
            if (session == null || left == null) return;
            TimeSpan rest = session.Until - DateTime.Now;
            if (rest <= TimeSpan.Zero) { Leave("到时间了"); return; }
            left.Text = "剩余 " + (int)rest.TotalHours + rest.ToString(@"\:mm\:ss");
        }

        async void Leave(string reason)
        {
            if (session != null) await session.Leave(reason);
        }

        /// <summary>程序出错时用：不等服务器回话，立刻停。</summary>
        public void StopNow() { Session now = session; if (now != null) System.Threading.Tasks.Task.Run(() => now.Leave("对方的程序出错了")).Wait(1500); }

        // ---- 弹窗 ----

        void Cover(UIElement inside)
        {
            Border box = Card(inside, 20);
            box.Margin = new Thickness(18, 14, 18, 14);
            box.VerticalAlignment = VerticalAlignment.Center;
            cover.Children.Clear();
            cover.Children.Add(box);
            cover.Visibility = Visibility.Visible;
        }

        public void Uncover()
        {
            cover.Children.Clear();
            cover.Visibility = Visibility.Collapsed;
        }

        /// <summary>放一个弹窗等客户选；到时间没选、协助结束了都当不同意。</summary>
        async Task<bool> Ask(Action<Panel> fill, string no, string yes, int seconds, CancellationToken stop, string[] kinds = null, string more = "")
        {
            try { await asking.WaitAsync(stop); }
            catch (OperationCanceledException) { return false; }
            bool small = WindowState == WindowState.Minimized;
            if (island != null) island.Asking = true;
            try { return await AskNow(fill, no, yes, seconds, stop, kinds, more); }
            finally
            {
                asking.Release();
                if (island != null) { island.Asking = false; if (small && IsVisible) WindowState = WindowState.Minimized; }  // 别挡着正在操作的地方
            }
        }

        async Task<bool> AskNow(Action<Panel> fill, string no, string yes, int seconds, CancellationToken stop, string[] kinds, string more)
        {
            var answer = new TaskCompletionSource<bool>();
            var stack = new StackPanel();
            fill(stack);
            Button agree = Push(yes, "Dark", delegate { answer.TrySetResult(true); }), refuse = Push(no, "Light", delegate { answer.TrySetResult(false); });
            var always = new CheckBox { Content = Say(more, 13), Margin = new Thickness(0, 14, 0, 0), Cursor = Cursors.Hand };
            AutomationProperties.SetName(always, more);
            if (kinds != null) stack.Children.Add(always);
            Grid buttons = Pair(refuse, agree);
            buttons.Margin = new Thickness(0, 14, 0, 14);
            stack.Children.Add(buttons);
            var bar = new System.Windows.Controls.ProgressBar { Height = 3, Maximum = 1, Value = 1, Foreground = Of("#C2803D"), Background = Line, BorderThickness = new Thickness(0) };
            bar.BeginAnimation(System.Windows.Controls.Primitives.RangeBase.ValueProperty, new DoubleAnimation(1, 0, TimeSpan.FromSeconds(seconds)));
            stack.Children.Add(bar);
            TextBlock note = Say(seconds + " 秒内没有选择会自动拒绝", 12, Gray, false, 8);
            note.HorizontalAlignment = HorizontalAlignment.Center;
            stack.Children.Add(note);
            Cover(stack);
            // 刚弹出来的一瞬间不让点「同意」：客户可能正在点别的东西
            agree.IsEnabled = false;
            var ready = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(900) };
            ready.Tick += delegate { ready.Stop(); agree.IsEnabled = true; };
            ready.Start();
            refuse.Focus();
            ComeForward();
            using (stop.Register(delegate { answer.TrySetResult(false); }))
            {
                Task first = await Task.WhenAny(answer.Task, Task.Delay(seconds * 1000));
                bool agreed = first == answer.Task && answer.Task.Result && !stop.IsCancellationRequested;
                Uncover();
                if (agreed && kinds != null && always.IsChecked == true) session.StopAsking(kinds);
                return agreed;
            }
        }

        void ComeForward()
        {
            if (!IsVisible) return;
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Topmost = true;
            Topmost = false;
            Activate();
        }

        Task<T> OnScreen<T>(Func<Task<T>> act) { return Dispatcher.InvokeAsync(act).Task.Unwrap(); }

        public Task<bool> Allow(Op op, CancellationToken stop)
        {
            return OnScreen(() => Ask(delegate(Panel stack) { FillAsk(stack, "要" + op.Title + "吗？", op.Reason, op.Impact, op.Kind == "run" ? "查看具体命令" : "查看要写的内容", op.Detail); }, "拒绝", "同意", AskSeconds, stop, new[] { op.Kind }, op.Kind == "run" ? "这次协助里，运行命令都不用再问我" : "这次协助里，改文件都不用再问我"));
        }

        public Task<bool> AllowFolder(Op op, string folder, CancellationToken stop)
        {
            return OnScreen(() => Ask(delegate(Panel stack) {
                FillAsk(stack, "允许查看这个文件夹吗？", op.Reason, "对方能看里面的所有文件，直到这次协助结束。不能改动", "", "");
                stack.Children.Add(Code(folder, 80));
            }, "拒绝", "允许查看", AskSeconds, stop, new[] { Permits.Folder }, "这次协助里，所有文件夹都可以看"));
        }

        public Task<bool> AllowList(Op op, CancellationToken stop)
        {
            return OnScreen(() => Ask(delegate(Panel stack) { FillAsk(stack, "让对方看看你开着哪些窗口吗？", op.Reason, "对方会看到每个窗口的标题，看不到里面的内容", "", ""); }, "拒绝", "同意", AskSeconds, stop, new[] { Permits.Picture }, "这次协助里，看屏幕都不用再问我"));
        }

        public Task<bool> AllowLive(string title, bool control, CancellationToken stop)
        {
            return OnScreen(() => Ask(delegate(Panel stack) {
                FillAsk(stack, control ? "让对方操作你的电脑吗？" : "让对方实时看你的屏幕吗？", title, control ? "对方能看到你的屏幕，还能用你的鼠标和键盘" : "对方能一直看到你的屏幕，不能操作", "", "");
                stack.Children.Add(Say((control ? "你一动鼠标或键盘，对方就停手。" : "") + "按 Ctrl+Alt+F12，或者点屏幕上方的「停止」，马上结束。有不想给看的窗口，先关掉", 13, Of("#3F3F46"), false, 12));
            }, "拒绝", "同意", AskSeconds, stop, control ? new[] { Permits.Picture, Permits.Control } : new[] { Permits.Picture }, control ? "这次协助里，看屏幕和操作都不用再问我" : "这次协助里，看屏幕都不用再问我"));
        }

        public Task<Dictionary<string, string>> Grant(Op op, string[] want, CancellationToken stop)
        {
            return OnScreen(async delegate {
                Dictionary<string, string> chosen = session.Permits.All();
                foreach (string kind in want) if (chosen[kind] == Permits.Never) chosen[kind] = Permits.Ask;  // 先停在最稳妥的放开方式上，点「确定」才算
                bool agreed = await Ask(delegate(Panel stack) {
                    FillAsk(stack, "对方想请你放开几项权限", op.Reason, op.Impact, "", "");
                    var rows = (FrameworkElement)Choices(want, chosen);
                    rows.Margin = new Thickness(0, 14, 0, 0);
                    stack.Children.Add(rows);
                }, "都不给", "确定", AskSeconds, stop);
                return agreed ? want.ToDictionary(kind => kind, kind => chosen[kind]) : null;
            });
        }

        /// <summary>开始实时操控：上面出现状态条，这个窗口收到任务栏去，不挡着。</summary>
        void Follow(Live live)
        {
            Action look = delegate {
                if (live.State == "over")
                {
                    if (island == null || island.Live != live) return;
                    island.Leave();
                    island = null;
                    if (IsVisible && WindowState == WindowState.Minimized) Win.ShowWindow(new WindowInteropHelper(this).Handle, 4);  // 露出来，但不抢对方正在用的窗口
                }
                else if (live.State == "on" && island == null)
                {
                    island = new Island(live);
                    island.Show();
                    WindowState = WindowState.Minimized;
                }
            };
            live.Changed += delegate { Dispatcher.BeginInvoke(look); };
            look();
        }

        void FillAsk(Panel stack, string title, string reason, string impact, string more, string detail)
        {
            var sign = new Border { Width = 36, Height = 36, CornerRadius = new CornerRadius(18), Background = Of("#FFF1E0"), HorizontalAlignment = HorizontalAlignment.Left, Child = new TextBlock { Text = "!", FontSize = 20, FontWeight = FontWeights.Bold, Foreground = Amber, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } };
            stack.Children.Add(sign);
            stack.Children.Add(Say(title, 21, null, true, 14));
            foreach (var item in new[] { new[] { "原因：", reason }, new[] { "影响：", impact } })
            {
                if (item[1].Length == 0) continue;
                TextBlock line = Say("", 14, null, false, 12);
                line.LineHeight = 22;
                line.Inlines.Add(new Bold(new Run(item[0])));
                line.Inlines.Add(new Run(item[1]));
                stack.Children.Add(line);
            }
            if (more.Length == 0) return;
            UIElement code = Code(detail, 130);
            code.Visibility = Visibility.Collapsed;
            var label = new DockPanel();
            Shape arrow = Mark(Down, Ink, 10, 1.3);
            arrow.HorizontalAlignment = HorizontalAlignment.Right;
            label.Children.Add(Say(more, 13));
            label.Children.Add(arrow);
            var open = new Button { Style = (Style)Resources["Fold"], Content = label, Margin = new Thickness(0, 14, 0, 0) };
            AutomationProperties.SetName(open, more);
            open.Click += delegate { code.Visibility = code.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible; };
            stack.Children.Add(open);
            stack.Children.Add(code);
        }

        // ---- 5 截图 ----

        public Task<byte[]> Screenshot(Op op, View view, CancellationToken stop)
        {
            return OnScreen(async delegate {
                double before = Opacity;
                Opacity = 0;  // 自己不入镜
                BitmapSource shot;
                try { await Task.Delay(250); shot = Screen.Capture(view); }
                finally { Opacity = before; }
                return op.Auto ? Screen.Encode(shot) : await AskPicture(op, shot, stop);
            });
        }

        public async Task<byte[]> AskPicture(Op op, BitmapSource shot, CancellationToken stop)
        {
            var hidden = new List<Rect>();
            BitmapSource final = shot;
            Window editor = null;
            bool agreed = await Ask(delegate(Panel stack) {
                stack.Children.Add(Say("要发送这张屏幕截图吗？", 20, null, true));
                if (op.Reason.Length > 0) stack.Children.Add(Say("原因：" + op.Reason, 13, null, false, 8));
                var preview = new Image { Source = shot, MaxHeight = 190, Stretch = Stretch.Uniform, Cursor = Cursors.Hand, ToolTip = "点开看大图" };
                RenderOptions.SetBitmapScalingMode(preview, BitmapScalingMode.HighQuality);
                stack.Children.Add(new Border { BorderBrush = Line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Margin = new Thickness(0, 14, 0, 0), Child = preview });
                stack.Children.Add(Say("请先检查有没有密码、聊天等私人内容", 13, Of("#3F3F46"), false, 12));
                Action edit = delegate {
                    if (editor != null) { editor.Activate(); return; }
                    editor = new Redact(this, shot, hidden);
                    editor.Closed += delegate { editor = null; final = Screen.Cover(shot, hidden); preview.Source = final; };
                    editor.Show();
                };
                preview.MouseLeftButtonUp += delegate { edit(); };
                Button hide = Push("看大图、涂抹遮挡", "Small", edit);
                hide.HorizontalAlignment = HorizontalAlignment.Left;
                hide.Margin = new Thickness(0, 10, 0, 0);
                stack.Children.Add(hide);
            }, "不发送", "发送", PictureSeconds, stop, new[] { Permits.Picture }, "这次协助里，看屏幕都不用再问我");
            if (editor != null) { editor.Close(); }  // 涂到一半的也算数
            return agreed ? Screen.Encode(final) : null;
        }

        // ---- 6 已结束 ----

        public void ShowEnd(string reason)
        {
            clock.Stop();
            StayAwake(false);
            Uncover();
            log = null; left = null;
            if (closing) return;
            Op[] ops;
            lock (session.Ops) ops = session.Ops.ToArray();
            var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
            Shape mark = Mark("M0,7 L7,14 L20,0", Gray, 30, 3);
            stack.Children.Add(new Border { Width = 76, Height = 76, CornerRadius = new CornerRadius(38), Background = Of("#F0F0F1"), BorderBrush = Line, BorderThickness = new Thickness(1), Child = mark, HorizontalAlignment = HorizontalAlignment.Center });
            int minutes = Math.Max(1, (int)Math.Round((DateTime.Now - session.Started).TotalMinutes));
            Border card = Card(Say("用时 " + minutes + " 分钟  ·  " + ops.Length + " 项操作  ·  " + ops.Count(op => op.Changed) + " 项改动", 13, Of("#3F3F46")), 12);
            card.Margin = new Thickness(0, 22, 0, 0);
            foreach (UIElement item in new UIElement[] { Say("协助已结束", 26, null, true, 24), Say("对方已无法再访问这台电脑", 14, Gray, false, 10), Say(reason, 12, Gray, false, 6), card })
            {
                ((FrameworkElement)item).HorizontalAlignment = HorizontalAlignment.Center;
                stack.Children.Add(item);
            }
            Show(stack, Pair(Push("保存操作记录", "Light", Save), Push("关闭", "Dark", Close)));
        }

        void Save()
        {
            var ask = new Microsoft.Win32.SaveFileDialog { FileName = "远程协助记录 " + session.Started.ToString("yyyy-MM-dd HHmm") + ".txt", Filter = "文本文件|*.txt" };
            if (ask.ShowDialog(this) != true) return;
            try { File.WriteAllText(ask.FileName, session.Report(offer.Operator), new UTF8Encoding(true)); }
            catch (Exception error) { MessageBox.Show(this, "没保存成：" + error.Message, Title); }
        }

        async void OnClosing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            if (closing || session == null || !clock.IsEnabled) return;
            closing = true;
            e.Cancel = true;  // 先把正在跑的停掉、告诉服务器，再真的关
            Hide();
            await session.Leave("对方关了窗口");
            var ignored = Dispatcher.BeginInvoke(new Action(Close));
        }
    }

    /// <summary>大图上拖一下，盖住一块。</summary>
    class Redact : Window
    {
        public Redact(Window owner, BitmapSource shot, List<Rect> hidden)
        {
            Owner = owner;
            Title = "拖动鼠标盖住不想给看的地方";
            Resources = owner.Resources;
            FontFamily = owner.FontFamily;
            Width = SystemParameters.WorkArea.Width * 0.85; Height = SystemParameters.WorkArea.Height * 0.85;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            Background = owner.Background;
            ShowInTaskbar = false;
            var canvas = new Canvas { Width = shot.PixelWidth, Height = shot.PixelHeight, Background = new ImageBrush(shot), Cursor = Cursors.Cross, ClipToBounds = true };
            foreach (Rect area in hidden) canvas.Children.Add(Block(area));
            Point from = new Point();
            Rectangle drawing = null;
            canvas.MouseLeftButtonDown += delegate(object sender, MouseButtonEventArgs e) {
                from = e.GetPosition(canvas);
                canvas.Children.Add(drawing = Block(new Rect(from, from)));
                canvas.CaptureMouse();
            };
            canvas.MouseMove += delegate(object sender, MouseEventArgs e) { if (drawing != null) Place(drawing, new Rect(from, e.GetPosition(canvas))); };
            canvas.MouseLeftButtonUp += delegate(object sender, MouseButtonEventArgs e) {
                if (drawing == null) return;
                canvas.ReleaseMouseCapture();
                var area = new Rect(from, e.GetPosition(canvas));
                if (area.Width > 4 && area.Height > 4) hidden.Add(area); else canvas.Children.Remove(drawing);
                drawing = null;
            };
            var undo = new Button { Content = "撤销上一块", Style = (Style)Resources["Light"], Width = 130 };
            undo.Click += delegate { if (hidden.Count > 0) { hidden.RemoveAt(hidden.Count - 1); canvas.Children.RemoveAt(canvas.Children.Count - 1); } };
            var done = new Button { Content = "完成", Style = (Style)Resources["Dark"], Width = 130, Margin = new Thickness(12, 0, 0, 0) };
            done.Click += delegate { Close(); };
            var foot = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
            foot.Children.Add(undo);
            foot.Children.Add(done);
            var frame = new DockPanel { Margin = new Thickness(16) };
            DockPanel.SetDock(foot, Dock.Bottom);
            frame.Children.Add(foot);
            frame.Children.Add(new Viewbox { Child = canvas });
            Content = frame;
        }

        static Rectangle Block(Rect area)
        {
            var block = new Rectangle { Fill = Brushes.Black };
            Place(block, area);
            return block;
        }

        static void Place(Rectangle block, Rect area)
        {
            Canvas.SetLeft(block, area.X);
            Canvas.SetTop(block, area.Y);
            block.Width = area.Width;
            block.Height = area.Height;
        }
    }

    static class Screen
    {
        const int MaxImage = 5500000;

        /// <summary>按要求抓一张。画面选择和实时操控是同一套。</summary>
        public static BitmapSource Capture(View view)
        {
            using (var eye = new Eye())
            {
                if (!new Viewer(view, 0).Grab(eye)) throw new InvalidOperationException("现在抓不到那块画面，窗口可能收在任务栏里，或者锁了屏");
                byte[] pixels = eye.Pixels(view.Max);
                BitmapSource shot = BitmapSource.Create(eye.Wide, eye.High, 96, 96, PixelFormats.Bgr32, null, pixels, eye.Wide * 4);
                shot.Freeze();
                return shot;
            }
        }

        /// <summary>把盖住的地方直接画进像素里，发出去的图里没有原来的内容。</summary>
        public static BitmapSource Cover(BitmapSource shot, List<Rect> hidden)
        {
            if (hidden.Count == 0) return shot;
            var visual = new DrawingVisual();
            using (DrawingContext draw = visual.RenderOpen())
            {
                draw.DrawImage(shot, new Rect(0, 0, shot.PixelWidth, shot.PixelHeight));
                foreach (Rect area in hidden) draw.DrawRectangle(Brushes.Black, null, area);
            }
            var made = new RenderTargetBitmap(shot.PixelWidth, shot.PixelHeight, 96, 96, PixelFormats.Pbgra32);
            made.Render(visual);
            made.Freeze();
            return made;
        }

        public static byte[] Encode(BitmapSource shot)
        {
            byte[] data = Save(new PngBitmapEncoder(), shot);
            for (int quality = 88; data.Length > MaxImage && quality > 20; quality -= 20) data = Save(new JpegBitmapEncoder { QualityLevel = quality }, shot);
            return data;
        }

        static byte[] Save(BitmapEncoder encoder, BitmapSource shot)
        {
            encoder.Frames.Add(BitmapFrame.Create(shot));
            using (var memory = new MemoryStream()) { encoder.Save(memory); return memory.ToArray(); }
        }
    }
}
