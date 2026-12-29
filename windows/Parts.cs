// 读一个窗口里有哪些按钮、输入框、文字（Windows 自带的无障碍接口），和读屏软件看到的一样。
// 服务器按编号说“点第 12 个”，真要点的时候再问一次它现在在哪，窗口挪了、列表滚了也不会点歪。密码框里的字不读。
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Threading;
using System.Windows.Automation;

namespace FoxranAssist
{
    sealed class Parts
    {
        const int Most = 250, MostSeen = 4000, ReadMs = 3000, AnswerMs = 5000, Remember = 1000;

        /// <summary>一个控件现在在哪、属于哪个窗口。</summary>
        public struct Place { public Box Rect; public IntPtr Window; public Spot Middle { get { return new Spot(Rect.X + Rect.W / 2, Rect.Y + Rect.H / 2); } } }
        class Kept { public AutomationElement Thing; public IntPtr Window; }

        static readonly Dictionary<ControlType, string> Kinds = new Dictionary<ControlType, string> {
            { ControlType.Button, "button" }, { ControlType.CheckBox, "checkbox" }, { ControlType.RadioButton, "radio" }, { ControlType.ComboBox, "combobox" }, { ControlType.Edit, "edit" },
            { ControlType.Document, "document" }, { ControlType.Hyperlink, "link" }, { ControlType.ListItem, "item" }, { ControlType.DataItem, "item" }, { ControlType.TreeItem, "treeitem" },
            { ControlType.MenuItem, "menuitem" }, { ControlType.TabItem, "tab" }, { ControlType.Slider, "slider" }, { ControlType.Spinner, "spinner" }, { ControlType.SplitButton, "button" },
            { ControlType.HeaderItem, "header" }, { ControlType.Text, "text" }
        };
        static readonly AutomationProperty[] Wanted = {
            AutomationElement.NameProperty, AutomationElement.ControlTypeProperty, AutomationElement.BoundingRectangleProperty, AutomationElement.IsOffscreenProperty, AutomationElement.IsEnabledProperty,
            AutomationElement.IsPasswordProperty, AutomationElement.HasKeyboardFocusProperty, ValuePattern.ValueProperty, TogglePattern.ToggleStateProperty, SelectionItemPattern.IsSelectedProperty,
            ExpandCollapsePattern.ExpandCollapseStateProperty
        };

        readonly SortedDictionary<int, Kept> known = new SortedDictionary<int, Kept>();
        int last, reading;

        /// <summary>列一个窗口里的控件；0 是最前面那个窗口。别的程序可能卡住不回话，所以另开线程，等不到就算了。</summary>
        public Dictionary<string, object> List(IntPtr window)
        {
            if (Win.SecureDesktop()) throw new Wrong("电脑上弹出了管理员确认或锁了屏，等对方处理");
            if (window == IntPtr.Zero) window = Desktop.Front();
            if (window == IntPtr.Zero || !Win.IsWindow(window)) throw new Wrong("没有这个窗口");
            if (Win.Owner(window) == Win.Self) throw new Wrong("这是协助程序自己的窗口");
            if (Win.IsIconic(window)) throw new Wrong("窗口收在任务栏里，先切到它");
            if (Win.IsHungAppWindow(window)) throw new Wrong("那个程序现在没有响应");
            if (Interlocked.Exchange(ref reading, 1) != 0) throw new Wrong("上一次还没读完，等几秒再试");
            return Timed(AnswerMs, delegate {
                try { return Read(window); }
                finally { reading = 0; }
            });
        }

        /// <summary>编号对应的控件现在在哪。</summary>
        public Place Find(int number)
        {
            Kept kept;
            lock (known) if (!known.TryGetValue(number, out kept)) throw new Wrong("没有 " + number + " 号控件，重新列一次");
            return Timed(2000, delegate {
                try
                {
                    AutomationElement.AutomationElementInformation now = kept.Thing.Current;
                    Box rect = BoxOf(now.BoundingRectangle).Cut(Win.Bounds(Holder(kept)));
                    if (now.IsOffscreen || rect.Empty) throw new Wrong(number + " 号控件现在看不到了，可能滚出去了，重新列一次");
                    if (!now.IsEnabled) throw new Wrong(number + " 号控件是灰的，现在点不了");
                    return new Place { Rect = rect, Window = kept.Window };
                }
                catch (ElementNotAvailableException) { throw new Wrong(number + " 号控件已经没有了，重新列一次"); }
            });
        }

        static IntPtr Holder(Kept kept)
        {
            if (!Win.IsWindow(kept.Window)) throw new Wrong("窗口已经关了");
            return kept.Window;
        }

        static T Timed<T>(int ms, Func<T> ask)
        {
            T answer = default(T);
            Exception problem = null;
            var done = new ManualResetEvent(false);
            new Thread(delegate() {
                try { answer = ask(); }
                catch (Exception error) { problem = error; }
                done.Set();
            }) { IsBackground = true, Name = "读控件" }.Start();
            if (!done.WaitOne(ms)) throw new Wrong("那个程序没有回话，读不到它的控件");
            if (problem is Wrong) throw new Wrong(problem.Message);
            if (problem != null) throw new Wrong("读不到它的控件：" + problem.Message);
            return answer;
        }

        Dictionary<string, object> Read(IntPtr window)
        {
            var spent = Stopwatch.StartNew();
            var found = new List<object>();
            var fresh = new List<Kept>();
            int seen = 0;
            bool more = false;
            var request = new CacheRequest { TreeScope = TreeScope.Element, AutomationElementMode = AutomationElementMode.Full, TreeFilter = Automation.ControlViewCondition };
            foreach (AutomationProperty one in Wanted) request.Add(one);
            // 弹出来的菜单、下拉列表是另外的窗口，排在前面
            foreach (IntPtr each in Desktop.Popups(window))
            {
                Box bounds = Win.Bounds(each);
                var stack = new Stack<KeyValuePair<AutomationElement, string>>();
                try { stack.Push(new KeyValuePair<AutomationElement, string>(AutomationElement.FromHandle(each).GetUpdatedCache(request), "")); }
                catch (ElementNotAvailableException) { continue; }
                while (stack.Count > 0)
                {
                    if (found.Count >= Most || ++seen > MostSeen || spent.ElapsedMilliseconds > ReadMs) { more = true; break; }
                    KeyValuePair<AutomationElement, string> next = stack.Pop();
                    AutomationElement thing = next.Key;
                    string above = next.Value;  // 装着它的那个控件的名字，里面的文字常常只是重复一遍
                    try
                    {
                        if (thing.Cached.IsOffscreen && seen > 1) continue;
                        AutomationElementCollection inside;
                        using (request.Activate()) inside = thing.FindAll(TreeScope.Children, Automation.ControlViewCondition);
                        Dictionary<string, object> said = seen > 1 ? Describe(thing, bounds, above, inside.Count == 0) : null;
                        if (said != null)
                        {
                            found.Add(said);
                            fresh.Add(new Kept { Thing = thing, Window = each });
                            above = (string)said["name"];
                        }
                        for (int i = inside.Count - 1; i >= 0; i--) stack.Push(new KeyValuePair<AutomationElement, string>(inside[i], above));
                    }
                    catch (ElementNotAvailableException) { }  // 读着读着没了
                    catch (InvalidOperationException) { }
                    catch (System.Runtime.InteropServices.COMException) { }
                }
            }
            lock (known)
            {
                for (int i = 0; i < fresh.Count; i++) { known[++last] = fresh[i]; ((Dictionary<string, object>)found[i])["n"] = last; }
                var old = new List<int>();
                foreach (int number in known.Keys) { if (number > last - Remember) break; old.Add(number); }
                foreach (int number in old) known.Remove(number);
            }
            return new Dictionary<string, object> { { "window", "0x" + window.ToInt64().ToString("x") }, { "title", Desktop.Title(window) }, { "parts", found }, { "more", more } };
        }

        static Box BoxOf(System.Windows.Rect rect)
        {
            if (rect.IsEmpty || double.IsInfinity(rect.Width) || Math.Abs(rect.X) > 1e6 || Math.Abs(rect.Y) > 1e6 || rect.Width > 1e6 || rect.Height > 1e6) return new Box();
            return new Box((int)Math.Round(rect.X), (int)Math.Round(rect.Y), (int)Math.Round(rect.Width), (int)Math.Round(rect.Height));
        }

        /// <summary>只能选不能打字的下拉框，有的不把选中的写在“内容”里：问它选了哪项，再不行问窗口上写的字。</summary>
        static string Picked(AutomationElement box)
        {
            object pattern;
            if (box.TryGetCurrentPattern(SelectionPattern.Pattern, out pattern))
            {
                AutomationElement[] chosen = ((SelectionPattern)pattern).Current.GetSelection();
                if (chosen.Length > 0 && !string.IsNullOrEmpty(chosen[0].Current.Name)) return chosen[0].Current.Name;
            }
            int handle = box.Current.NativeWindowHandle;
            if (handle == 0) return "";
            var text = new StringBuilder(300);
            IntPtr length;
            return Win.AskText(new IntPtr(handle), 13, new IntPtr(text.Capacity), text, 2, 200, out length) == IntPtr.Zero ? "" : text.ToString();
        }

        static Dictionary<string, object> Describe(AutomationElement thing, Box bounds, string above, bool leaf)
        {
            string kind;
            AutomationElement.AutomationElementInformation now = thing.Cached;
            string name = Plain.Line(now.Name ?? "", 100);
            if (!Kinds.TryGetValue(now.ControlType, out kind))
            {
                if (!leaf || name.Length == 0) return null;  // 只是用来排版的框
                kind = "other";
            }
            if (kind == "text" && (name.Length == 0 || name == above)) return null;
            Box rect = BoxOf(now.BoundingRectangle).Cut(bounds);
            if (rect.Empty) return null;
            var said = new Dictionary<string, object> { { "n", 0 }, { "type", kind }, { "name", name }, { "rect", rect.List() } };
            if (now.IsPassword) said["password"] = true;
            else
            {
                string value = Plain.Line(thing.GetCachedPropertyValue(ValuePattern.ValueProperty, true) as string ?? "", 200);
                if (value.Length == 0 && kind == "combobox") value = Plain.Line(Picked(thing), 200);
                if (value.Length > 0 && value != name) said["value"] = value;
            }
            if (!now.IsEnabled) said["off"] = true;
            if (now.HasKeyboardFocus) said["focus"] = true;
            object toggle = thing.GetCachedPropertyValue(TogglePattern.ToggleStateProperty, true), chosen = thing.GetCachedPropertyValue(SelectionItemPattern.IsSelectedProperty, true);
            object open = thing.GetCachedPropertyValue(ExpandCollapsePattern.ExpandCollapseStateProperty, true);
            if (toggle is ToggleState) said["on"] = (ToggleState)toggle == ToggleState.On;
            else if (chosen is bool && (bool)chosen) said["on"] = true;
            if (open is ExpandCollapseState && (ExpandCollapseState)open != ExpandCollapseState.LeafNode) said["open"] = (ExpandCollapseState)open != ExpandCollapseState.Collapsed;
            return said;
        }
    }
}
