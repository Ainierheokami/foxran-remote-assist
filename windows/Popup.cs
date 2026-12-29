// 要客户点头的时候弹出来的小窗口：在屏幕右下角，压在别的窗口上面，出声提醒，但不抢正在打的字。
// 不从画面里藏起来：客户自己可能也在用远程桌面看这台电脑，藏了就看不到。对方点不了它，见 Input.cs。
using System;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace FoxranAssist
{
    class Popup : Window
    {
        const int Gap = 16;
        readonly DispatcherTimer timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        readonly Window main;
        readonly int remindAt;
        IntPtr handle;
        bool moved, reminded, middle;

        /// <summary>inside 太长就自己滚，foot 里的按钮一直看得见。关掉这个窗口就是没同意。</summary>
        public Popup(Window main, UIElement inside, UIElement foot, int seconds)
        {
            this.main = main;
            Title = "Foxran 远程协助：等你选择";
            Width = 420; SizeToContent = SizeToContent.Height; MaxHeight = SystemParameters.WorkArea.Height - Gap * 2;
            WindowStyle = WindowStyle.None; ResizeMode = ResizeMode.NoResize; WindowStartupLocation = WindowStartupLocation.Manual;
            Topmost = true; ShowActivated = false; ShowInTaskbar = false;
            Background = Brushes.White; Foreground = main.Foreground; Resources = main.Resources;
            FontFamily = main.FontFamily; FontSize = main.FontSize; UseLayoutRounding = true;
            TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);

            var face = new Border { Width = 22, Height = 22, CornerRadius = new CornerRadius(6), Background = new ImageBrush(MainWindow.Picture("logo.png")) };
            RenderOptions.SetBitmapScalingMode(face, BitmapScalingMode.HighQuality);
            TextBlock name = MainWindow.Say("Foxran 远程协助 · 等你选择", 13, MainWindow.Of("#3F3F46"), true);
            name.VerticalAlignment = VerticalAlignment.Center;
            name.Margin = new Thickness(9, 0, 0, 0);
            AutomationProperties.SetLiveSetting(name, AutomationLiveSetting.Assertive);
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(20, 0, 0, 0) };
            row.Children.Add(face);
            row.Children.Add(name);
            var head = new Border { Height = 44, Background = MainWindow.Of("#FFF7ED"), BorderBrush = MainWindow.Of("#FED7AA"), BorderThickness = new Thickness(0, 0, 0, 1), Child = row, Cursor = Cursors.SizeAll };
            head.MouseLeftButtonDown += delegate(object sender, MouseButtonEventArgs e) { if (e.ButtonState == MouseButtonState.Pressed) { moved = true; DragMove(); } };

            var all = new DockPanel { Margin = new Thickness(20, 18, 20, 14) };
            DockPanel.SetDock(foot, Dock.Bottom);
            all.Children.Add(foot);
            all.Children.Add(new ScrollViewer { Content = inside, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false });
            var frame = new DockPanel();
            DockPanel.SetDock(head, Dock.Top);
            frame.Children.Add(head);
            frame.Children.Add(all);
            Content = new Border { Background = Brushes.White, BorderBrush = MainWindow.Of("#C2803D"), BorderThickness = new Thickness(1), Child = frame };

            PreviewKeyDown += delegate(object sender, KeyEventArgs e) { if (e.Key == Key.Escape) { e.Handled = true; Close(); } };
            SizeChanged += delegate { Put(); Dispatcher.BeginInvoke(new Action(Put)); };
            Closed += delegate { timer.Stop(); Win.Flash(Main, false); };
            remindAt = Environment.TickCount + seconds * 500;
            timer.Tick += delegate {
                Win.SetWindowPos(handle, new IntPtr(-1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010);  // 后来又有别的窗口置顶，也要看得见
                if (reminded || Environment.TickCount - remindAt < 0) return;
                reminded = true;  // 时间过半还没选，再提醒一次
                Call();
            };
        }

        IntPtr Main { get { return new WindowInteropHelper(main).Handle; } }

        /// <summary>正看着主窗口的，就在主窗口上弹；不然在右下角。</summary>
        public void Pop()
        {
            middle = main.IsActive && main.WindowState == WindowState.Normal;
            Show();
            Put();
            handle = new WindowInteropHelper(this).Handle;
            MainWindow.Round(handle);
            if (SystemParameters.ClientAreaAnimation) BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)) { FillBehavior = FillBehavior.Stop });
            timer.Start();
            Call();
        }

        void Call()
        {
            Win.Flash(Main, true);
            if (Win.InSight()) System.Media.SystemSounds.Exclamation.Play();
        }

        void Put()
        {
            if (moved || !IsVisible) return;
            // 按屏幕上的像素摆：开着时换了缩放、副屏缩放不一样，WPF 自己的坐标都会算错
            Win.Edges self, over;
            if (!Win.GetWindowRect(new WindowInteropHelper(this).Handle, out self)) return;
            int wide = self.Right - self.Left, high = self.Bottom - self.Top;
            bool above = Win.GetWindowRect(Main, out over) && middle;
            Desktop.Monitor screen = Desktop.Screens().OrderByDescending(one => above ? one.Rect.Cut(over.Box).W * one.Rect.Cut(over.Box).H : one.Primary ? 1 : 0).FirstOrDefault();
            if (screen == null) return;
            int gap = (int)(Gap * screen.Scale), x = above ? over.Left + (over.Right - over.Left - wide) / 2 : screen.Work.Right - wide - gap, y = above ? over.Top + (over.Bottom - over.Top - high) / 2 : screen.Work.Bottom - high - gap;
            x = Math.Max(screen.Work.X, Math.Min(screen.Work.Right - wide, x));
            y = Math.Max(screen.Work.Y, Math.Min(screen.Work.Bottom - high, y));
            Win.SetWindowPos(new WindowInteropHelper(this).Handle, IntPtr.Zero, x, y, 0, 0, 0x0001 | 0x0004 | 0x0010);
        }
    }
}
