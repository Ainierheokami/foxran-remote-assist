// 屏幕顶上的状态条：实时操控的时候一直在，说清楚对方正在做什么，随时能暂停、停止。
// 对方在操作、又一直在说做到哪了的时候不收起来，免得看不出是在想还是卡住了。
// 对方只是看的时候一直收成小条，鼠标移上去才展开：画面可能一天里开开关关很多次。
// 除了狐狸图标（拖动用）和按钮，别的地方都点得穿，不挡对方用电脑。
using System;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace FoxranAssist
{
    class Island : Window
    {
        const int Thin = 36, Tall = 52, StayMs = 2600, LeaveMs = 500, FirstMs = 6000;
        static readonly Brush Quiet = MainWindow.Of("#A1A1AA"), Good = MainWindow.Of("#4ADE80"), Wait = MainWindow.Of("#FBBF24"), Bad = MainWindow.Of("#F87171");
#if TESTS
        /// <summary>给状态条自己照相时用。</summary>
        public static bool Visible_;
        /// <summary>不看系统设置，直接指定要不要动画。</summary>
        public static bool? Animate;
#endif

        /// <summary>系统设置里的动画开关。</summary>
        static bool Moves
        {
            get
            {
#if TESTS
                if (Animate.HasValue) return Animate.Value;
#endif
                return SystemParameters.ClientAreaAnimation;
            }
        }

        public readonly Live Live;
        readonly Border pill;
        readonly FrameworkElement face;
        readonly Ellipse dot;
        readonly TextBlock main, more;
        readonly StackPanel buttons, inside;
        readonly Button pause, stop;
        readonly DispatcherTimer timer = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(50) };
        IntPtr handle;
        string shown = "";
        bool asking, hidden, open, leaving, solid, gone;
        int stayUntil, outsideAt, firstUntil;
        bool first;  // 刚开始操作窗口或游戏：可能没弹窗问过，展开几秒把窗口名和游戏的风险写给人看
        Spot? grabbed;
        Win.Edges grabbedAt;

        /// <summary>有弹窗在等对方选。</summary>
        public bool Asking { get { return asking; } set { asking = value; Refresh(); } }

        public Island(Live live)
        {
            Live = live;
            Title = "Foxran 远程协助状态条";
            Width = 560; Height = 72;
            WindowStyle = WindowStyle.None; ResizeMode = ResizeMode.NoResize; AllowsTransparency = true; Background = Brushes.Transparent;
            ShowInTaskbar = false; ShowActivated = false; Topmost = true; Focusable = false;
            FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI");
            Resources = (ResourceDictionary)XamlReader.Parse(Styles.Xaml);
            UseLayoutRounding = true;
            Left = (SystemParameters.PrimaryScreenWidth - Width) / 2;
            Top = SystemParameters.WorkArea.Top + 8;

            var picture = new ImageBrush(MainWindow.Picture("logo.png"));
            face = new Border { Width = 24, Height = 24, CornerRadius = new CornerRadius(12), Background = picture, Cursor = Cursors.SizeAll, ToolTip = "按住可以拖开", VerticalAlignment = VerticalAlignment.Center };
            RenderOptions.SetBitmapScalingMode(face, BitmapScalingMode.HighQuality);
            dot = new Ellipse { Width = 7, Height = 7, Margin = new Thickness(10, 1, 7, 0), VerticalAlignment = VerticalAlignment.Center };
            main = MainWindow.Say("", 13, Brushes.White, true);
            more = MainWindow.Say("", 11, Quiet, false, 2);
            foreach (TextBlock text in new[] { main, more }) { text.TextWrapping = TextWrapping.NoWrap; text.TextTrimming = TextTrimming.CharacterEllipsis; text.MaxWidth = 290; text.HorizontalAlignment = HorizontalAlignment.Left; }
            more.MaxWidth = 340;
            var words = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            words.Children.Add(main);
            words.Children.Add(more);
            pause = Small("暂停", "Pill", delegate { Live.Pause(Live.Why != "button"); });
            stop = Small("停止", "PillStop", delegate { Live.Halt("对方停止了操控"); });
            buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            buttons.Children.Add(pause);
            buttons.Children.Add(stop);
            inside = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(7, 0, 14, 0), HorizontalAlignment = HorizontalAlignment.Left };
            foreach (UIElement item in new UIElement[] { face, dot, words, buttons }) inside.Children.Add(item);
            pill = new Border { Background = MainWindow.Of("#18181B"), BorderBrush = MainWindow.Of("#3F3F46"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(Thin / 2.0), Height = Thin, Child = inside, ClipToBounds = true, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top };
            AutomationProperties.SetLiveSetting(main, AutomationLiveSetting.Polite);
            Content = pill;

            face.MouseLeftButtonDown += delegate { Spot at; Win.GetCursorPos(out at); grabbed = at; Win.GetWindowRect(handle, out grabbedAt); face.CaptureMouse(); };
            face.MouseLeftButtonUp += delegate { grabbed = null; face.ReleaseMouseCapture(); };
            face.LostMouseCapture += delegate { grabbed = null; };
            face.MouseMove += delegate { Drag(); };
            timer.Tick += delegate { Look(); };
            live.Changed += OnChanged;
            live.Dodge = at => Dispatcher.BeginInvoke(new Action(delegate { StepAside(at); }));
            Closed += delegate { gone = true; timer.Stop(); live.Changed -= OnChanged; Own.Place(new Box(), true); };
            stayUntil = Environment.TickCount + StayMs;
            first = live.Control && (live.Aim.One || live.Aim.Game);
            firstUntil = Environment.TickCount + FirstMs;
            Refresh();
        }

        Button Small(string text, string style, Action act)
        {
            var button = new Button { Content = text, Style = (Style)Resources[style], Margin = new Thickness(6, 0, 0, 0) };
            button.Click += delegate { act(); };
            return button;
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            handle = new WindowInteropHelper(this).Handle;
            // 不抢焦点、不进 Alt+Tab；默认点得穿
            Win.SetWindowLong(handle, -20, Win.GetWindowLong(handle, -20) | 0x08000000 | 0x80 | 0x20);
            hidden = Win.Build >= 19041 && Win.SetWindowDisplayAffinity(handle, 0x11);  // Win10 2004 之前没有这个本事，改在图里涂掉
#if TESTS
            if (Visible_) { Win.SetWindowDisplayAffinity(handle, 0); hidden = false; }
#endif
            timer.Start();
            // 屏幕上边正中，按像素摆：开着时换了缩放，上面按 WPF 坐标算的会偏
            Win.Edges self;
            Desktop.Monitor screen = Desktop.Screens().FirstOrDefault(one => one.Primary);
            if (screen != null && Win.GetWindowRect(handle, out self)) Win.SetWindowPos(handle, IntPtr.Zero, screen.Rect.X + (screen.Rect.W - (self.Right - self.Left)) / 2, screen.Work.Y + (int)(8 * screen.Scale), 0, 0, 0x0001 | 0x0004 | 0x0010);
        }

        void OnChanged() { Dispatcher.BeginInvoke(new Action(Refresh)); }

        // ---- 显示什么 ----

        public void Refresh()
        {
            if (leaving) return;
            string text, hint, why = Live.Why;
            Brush color = Good;
            if (Live.State == "over") { text = Live.Control ? "操作结束了" : "对方不再看屏幕"; hint = Live.Ending; color = Quiet; }
            else if (asking && Live.Control) { text = "等你同意"; hint = "看一下弹出来的窗口"; color = Wait; }
            else if (Live.State == "offline") { text = "网络断了，正在重连"; hint = "对方现在动不了你的电脑"; color = Bad; }
            else if (why == "secure") { text = "先处理系统弹出的窗口"; hint = "对方看不到也点不了，处理完自动继续"; color = Wait; }
            else if (why == "button") { text = "已暂停"; hint = Live.Control ? "点「继续」，对方才能接着操作" : "对方还能看到画面，要断开就点「停止」"; color = Wait; }
            else if (why == "user") { text = "你在用电脑，对方先停手"; hint = "你停下 3 秒后自动继续"; color = Wait; }
            else
            {
                string says = Live.Status.Length > 0 ? Live.Status : Live.Title;
                text = (Live.Control ? "对方正在操作" : "对方正在看") + (Live.Aim.One ? Live.Aim.Name : Live.Control ? "" : "屏幕");  // 对方写的话要标明是对方说的，免得冒充这个程序
                hint = says.Length > 0 ? "对方说：" + says : Live.Control ? "你一动鼠标对方就停手，Ctrl+Alt+F12 马上停止" : "对方只能看，Ctrl+Alt+F12 马上停止";
                if (first && Live.Aim.Game) { hint = "多数游戏不许自动操作或代打，账号可能被处罚"; color = Wait; }
            }
            string state = Live.State + why + asking;
            if (state != shown) { shown = state; stayUntil = Environment.TickCount + StayMs; }  // 情况变了就展开给人看一眼
            main.Text = text;
            more.Text = hint;
            dot.Fill = color;
            pause.Content = why == "button" ? "继续" : "暂停";
            pause.Visibility = Live.State == "on" && (Live.Control || why == "button") ? Visibility.Visible : Visibility.Collapsed;
            Resize(NeedOpen(false));
        }

        bool NeedOpen(bool hover)
        {
            if (!Live.Control) return hover || Live.Why == "button";
            if (Live.State == "on" && Live.Status.Length > 0) return true;
            return first || hover || asking || Live.State == "over" || Live.State == "offline" || Live.Why.Length > 0 || stayUntil - Environment.TickCount > 0;
        }

        public void Resize(bool wide)
        {
            open = wide;
            more.Visibility = wide ? Visibility.Visible : Visibility.Collapsed;
            more.MinWidth = Live.Control && Live.Status.Length > 0 ? more.MaxWidth : 0;  // 话一直在换，宽度别跟着抖
            bool push = wide && Live.State != "over" && !asking;
            if (push && buttons.Visibility != Visibility.Visible) Slide(buttons, OpacityProperty, 0, 1);
            buttons.Visibility = push ? Visibility.Visible : Visibility.Collapsed;
            inside.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double w = Math.Min(Width, Math.Ceiling(inside.DesiredSize.Width) + 2), h = wide ? Tall : Thin;
            Slide(pill, WidthProperty, pill.ActualWidth > 0 ? pill.ActualWidth : w, w);
            Slide(pill, HeightProperty, pill.ActualHeight > 0 ? pill.ActualHeight : h, h);
            pill.CornerRadius = new CornerRadius(h / 2);
        }

        /// <summary>慢慢变过去；系统关了动画就直接变。</summary>
        static void Slide(FrameworkElement what, DependencyProperty property, double from, double to)
        {
            if (!Moves || Math.Abs(from - to) < 0.5)
            {
                what.BeginAnimation(property, null);
                what.SetValue(property, to);
                return;
            }
            what.SetValue(property, to);
            what.BeginAnimation(property, new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(220)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }, FillBehavior = FillBehavior.Stop });
        }

        // ---- 位置和鼠标 ----

        Box On(FrameworkElement what)
        {
            if (what.ActualWidth <= 0 || !what.IsVisible) return new Box();
            Point from = what.PointToScreen(new Point(0, 0)), to = what.PointToScreen(new Point(what.ActualWidth, what.ActualHeight));
            return new Box((int)from.X, (int)from.Y, (int)Math.Ceiling(to.X - from.X), (int)Math.Ceiling(to.Y - from.Y));
        }

        void Look()
        {
            if (!IsVisible) return;
            Box body = On(pill);
            Own.Place(body.Grow(2), hidden);
            Spot at;
            Win.GetCursorPos(out at);
            bool hover = grabbed.HasValue || (body.Has(at) && Live.TheirMouse);  // 只认对方自己的鼠标
            int now = Environment.TickCount;
            if (first && now - firstUntil >= 0) { first = false; Refresh(); }
            if (hover) outsideAt = now;
            bool want = NeedOpen(hover || (open && now - outsideAt < LeaveMs));
            if (want != open) Resize(want);
            // 鼠标在图标和按钮上时才接住点击，别的地方点得穿
            Solid(hover && (grabbed.HasValue || On(face).Grow(4).Has(at) || On(buttons).Grow(4).Has(at)));
            Win.SetWindowPos(handle, new IntPtr(-1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010);  // 后来又有别的窗口置顶，也要看得见
        }

        void Solid(bool on)
        {
            if (on == solid) return;
            solid = on;
            int style = Win.GetWindowLong(handle, -20);
            Win.SetWindowLong(handle, -20, on ? style & ~0x20 : style | 0x20);
        }

        void Drag()
        {
            Spot at;
            if (!grabbed.HasValue || !Win.GetCursorPos(out at)) return;
            Put(grabbedAt.Left + at.X - grabbed.Value.X, grabbedAt.Top + at.Y - grabbed.Value.Y);
        }

        /// <summary>至少把图标留在屏幕里，拖丢了就停不下来了。</summary>
        void Put(int x, int y)
        {
            Win.Edges edges;
            Win.GetWindowRect(handle, out edges);
            Box body = On(pill), whole = Desktop.Whole();
            int side = body.X - edges.Left;
            x = Math.Max(whole.X - side, Math.Min(whole.Right - side - body.W, x));
            y = Math.Max(whole.Y, Math.Min(whole.Bottom - body.H, y));
            Win.SetWindowPos(handle, IntPtr.Zero, x, y, 0, 0, 0x0001 | 0x0004 | 0x0010);
        }

        /// <summary>压着对方要点的地方了：往旁边让。</summary>
        void StepAside(Spot at)
        {
            Box body = On(pill);
            if (!body.Grow(8).Has(at)) return;
            Win.Edges edges;
            Win.GetWindowRect(handle, out edges);
            Box screen = Desktop.Whole();
            foreach (Desktop.Monitor one in Desktop.Screens()) if (one.Rect.Has(at)) screen = one.Rect;
            int middle = edges.Left + (edges.Right - edges.Left) / 2, reach = (edges.Right - edges.Left) / 2 + 40;  // 展开以后也不压着
            Put(edges.Left + (at.X + reach * 2 < screen.Right ? at.X + reach : at.X - reach) - middle, edges.Top);
            Own.Place(On(pill).Grow(2), hidden);
        }

        /// <summary>结束了：说一声，淡出去。</summary>
        public void Leave()
        {
            if (leaving) return;
            Refresh();
            leaving = true;
            Solid(false);
            var wait = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1600) };
            wait.Tick += delegate {
                wait.Stop();
                if (gone) return;  // 下一场来了，已经先收走了
                if (!Moves) { Close(); return; }
                var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(250));
                fade.Completed += delegate { if (!gone) Close(); };
                BeginAnimation(OpacityProperty, fade);
            };
            wait.Start();
        }
    }
}
