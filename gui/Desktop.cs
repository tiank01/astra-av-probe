using System;
using System.ComponentModel;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace AstraProbe
{
    public static class Desktop
    {
        [STAThread]
        public static void Main()
        {
            var app = new Application();
            app.Run(CreateWindow());
        }

        public static Window CreateWindow()
        {
            // Never parse a loose XAML file from the application directory.
            using (var stream = typeof(Desktop).Assembly.GetManifestResourceStream("AstraProbe.Desktop.xaml"))
            {
                var window = (Window)XamlReader.Load(stream);
                using (var icon = typeof(Desktop).Assembly.GetManifestResourceStream("AstraProbe.ico"))
                {
                    var frames = new IconBitmapDecoder(icon, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames;
                    window.Icon = frames[0];
                    ((Image)window.FindName("Brand")).Source = frames[frames.Count - 1];
                }
                new Session(window);
                return window;
            }
        }

        internal static string CopyStatus(Report report, Action<string> write)
        {
            try
            {
                write(report.SafeDiagnostic);
                return "已复制脱敏诊断，不含接口地址和模型 ID。";
            }
            catch (Exception)
            {
                return "复制失败，请稍后重试。仍可预览和导出报告。";
            }
        }

        // ResultsScroll measures its child with infinite height. Ask only for a few
        // lines there; Grid arranges this presenter to fill the remaining star row.
        sealed class EvidenceViewport : Decorator
        {
            public bool SingleColumn { get; set; }

            protected override Size MeasureOverride(Size available)
            {
                if (double.IsInfinity(available.Height)) available.Height = SingleColumn ? 242 : 66;
                return base.MeasureOverride(available);
            }
        }

        sealed class Session
        {
            readonly Window window;
            readonly Button start, preview, copy, local;
            readonly PasswordBox password;
            readonly TextBox endpoint, model;
            readonly ComboBox limit;
            readonly CheckBox audio;
            readonly Expander evidence;
            readonly EvidenceViewport viewport = new EvidenceViewport();
            readonly TextBlock state, summary;
            string localMessage;
            bool ready, closing, confirming;
            CancellationTokenSource active;
            Report report;

            T Get<T>(string name) where T : FrameworkElement => (T)window.FindName(name);
            static Brush Color(string hex) => (Brush)new BrushConverter().ConvertFromString(hex);

            internal Session(Window window)
            {
                this.window = window;
                endpoint = Get<TextBox>("Endpoint");
                model = Get<TextBox>("Model");
                audio = Get<CheckBox>("Audio");
                limit = Get<ComboBox>("Limit");
                start = Get<Button>("Start");
                local = Get<Button>("LocalCheck");
                preview = Get<Button>("Preview");
                copy = Get<Button>("Copy");
                evidence = Get<Expander>("Evidence");
                state = Get<TextBlock>("State");
                summary = Get<TextBlock>("Summary");
                Get<TextBlock>("VersionLabel").Text = "v" + Probe.Version + " 公开预览版";
#if DESKTOP_FIXTURE
                password = null;
                DesktopFixture.Prepare(window, Edited);
#else
                model.Text = Probe.DefaultModel;
                password = Get<PasswordBox>("Key");
                password.PasswordChanged += (s, e) => Notice("FormError", null);
#endif
                for (int i = 1; i <= 12; i++) limit.Items.Add(i);
                limit.SelectedItem = 6;
                limit.SelectionChanged += (s, e) => UpdateBudget();
                audio.Checked += (s, e) => UpdateBudget();
                audio.Unchecked += (s, e) => UpdateBudget();
                UpdateBudget();
                endpoint.TextChanged += (s, e) => Edited();
                var modelHint = Get<TextBlock>("ModelHint");
                modelHint.Text = Probe.ModelHint(model.Text);
                model.TextChanged += (s, e) => {
                    modelHint.Text = Probe.ModelHint(model.Text);
                    Edited();
                };
                start.TabIndex = 7;
                start.Click += async (s, e) => await StartOrCancel();
                local.Click += async (s, e) => {
                    await Task.Yield();
                    if (!closing) MessageBox.Show(window, localMessage, "离线自检 · 未调用 API",
                        MessageBoxButton.OK, ready ? MessageBoxImage.Information : MessageBoxImage.Warning);
                };
                copy.Click += (s, e) => CopyDiagnostic();
                preview.Click += async (s, e) => { await Task.Yield(); Export(); };
                window.Closing += Closing;
                window.PreviewKeyDown += (s, e) => {
                    if (e.Key == Key.Escape && active != null) { Cancel(); e.Handled = true; }
                };
                var area = SystemParameters.WorkArea;
                window.Width = Math.Min(window.Width, area.Width - 12);
                window.Height = Math.Min(window.Height, area.Height - 12);
                var page = Get<ScrollViewer>("Page");
                var body = (Border)evidence.Content;
                var details = body.Child;
                body.Child = null;
                viewport.Child = details;
                body.Child = viewport;
                page.SizeChanged += (s, e) => Layout();
                page.PreviewMouseWheel += ScrollUnderPointer;
                evidence.Expanded += (s, e) => {
                    Layout();
                    Get<ScrollViewer>("EvidenceScroll").BringIntoView();
                };
                evidence.Collapsed += (s, e) => Layout();
                Get<Expander>("Budget").Expanded += (s, e) => limit.BringIntoView();
                Layout();
                window.Loaded += Loaded;
            }

            void Layout()
            {
                var page = Get<ScrollViewer>("Page");
                bool narrow = page.ActualWidth > 0 ? page.ActualWidth < 874 : window.Width < 890;
                page.VerticalScrollBarVisibility = narrow ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
                var setup = Get<Border>("SetupCard");
                var results = Get<Border>("ResultsCard");
                Grid.SetColumnSpan(setup, narrow ? 2 : 1);
                Grid.SetColumnSpan(results, narrow ? 2 : 1);
                Grid.SetColumn(results, narrow ? 0 : 1);
                Grid.SetRow(results, narrow ? 1 : 0);
                setup.Margin = narrow ? new Thickness(0, 0, 0, 18) : new Thickness(0, 0, 10, 0);
                results.Margin = narrow ? new Thickness(0) : new Thickness(10, 0, 0, 0);

                // In a single column the page owns scrolling. In two columns each
                // card has its own overflow path, with actions outside the scroller.
                var rows = ((Grid)Get<ScrollViewer>("ResultsScroll").Content).RowDefinitions;
                // Keep the disclosure under the pointer while the details open above it.
                evidence.ExpandDirection = narrow ? ExpandDirection.Down : ExpandDirection.Up;
                bool fillDetails = !narrow && evidence.IsExpanded;
                var star = new GridLength(1, GridUnitType.Star);
                for (int i = 2; i <= 4; i++) rows[i].Height = fillDetails || narrow ? GridLength.Auto : star;
                rows[5].Height = fillDetails ? star : GridLength.Auto;
                Get<ScrollViewer>("SummaryScroll").MaxHeight = fillDetails ? 84 : 147;
                if (viewport.SingleColumn == narrow) return;
                viewport.SingleColumn = narrow;
                viewport.InvalidateMeasure();
            }

            // WPF ScrollViewer consumes wheel events even at its boundary. Prefer
            // the innermost pane that can still move, then its card or the page.
            void ScrollUnderPointer(object sender, MouseWheelEventArgs e)
            {
                foreach (var name in new[] { "EvidenceScroll", "SummaryScroll", "ResultsScroll", "SetupScroll", "Page" })
                {
                    var pane = Get<ScrollViewer>(name);
                    if (!pane.IsMouseOver || (e.Delta > 0 ? pane.VerticalOffset <= 0 : pane.VerticalOffset >= pane.ScrollableHeight)) continue;
                    pane.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta) {
                        RoutedEvent = Mouse.MouseWheelEvent
                    });
                    e.Handled = true;
                    break;
                }
            }

            void Notice(string name, string text)
            {
                var block = Get<TextBlock>(name);
                block.Text = text ?? "";
                block.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
            }

            void Edited()
            {
                Notice("FormError", null);
                if (report != null) Get<TextBlock>("ResultTitle").Text = "上次 API 线路检测结果";
            }

            void UpdateBudget()
            {
                Edited();
                Get<TextBlock>("LimitLabel").Text = $"请求总上限：{limit.SelectedItem} 次";
                Get<TextBlock>("BudgetHint").Text = audio.IsChecked == true
                    ? "视频和独立音频共用上限。若视频用完请求次数，将跳过独立音频。"
                    : "视频通常需要多次请求。达到上限后，检测会停止。";
            }

            async void Loaded(object sender, RoutedEventArgs e)
            {
                window.Loaded -= Loaded;
                endpoint.Focus();
                try
                {
                    localMessage = await Task.Run(() => Probe.SelfTest());
                    ready = true;
                }
                catch (ProbeException error) { localMessage = error.Message; }
                catch (Exception) { localMessage = "自检异常，请重新完整解压官方便携包后再试。"; }
                if (closing) return;
                Get<TextBlock>("LocalState").Text = ready ? "离线自检通过" : "离线自检失败";
                local.Background = Color(ready ? "#DDF4EC" : "#FCE8E7");
                local.Foreground = Color(ready ? "#14634F" : "#AD2C3A");
                local.IsEnabled = true;
                start.IsEnabled = ready;
                if (!ready)
                {
                    Get<StackPanel>("Fields").IsEnabled = false;
                    password?.Clear();
                    state.Text = "离线自检失败";
                    summary.Text = localMessage + " 未发送 API 请求。";
                    Notice("FormError", localMessage);
                }
            }

            void Closing(object sender, CancelEventArgs e)
            {
                closing = true;
                password?.Clear();
                // Let the core finish cancellation and release its in-memory samples.
                if (active != null) { e.Cancel = true; Cancel(); }
            }

            void Cancel()
            {
                if (active == null || active.IsCancellationRequested) return;
                start.IsEnabled = false;
                start.Content = "正在取消…";
#if DESKTOP_FIXTURE
                state.Text = "正在取消离线模拟";
                summary.Text = "未联网，正在整理模拟结果。";
#else
                state.Text = "正在取消";
                summary.Text = "不再发送新请求，正在整理已完成项目。";
#endif
                active.Cancel();
            }

            async Task StartOrCancel()
            {
                if (active != null) { Cancel(); return; }
                if (!ready || confirming || closing) return;
                Notice("FormError", null);
#if DESKTOP_FIXTURE
                var settings = DesktopFixture.Options((int)limit.SelectedItem, audio.IsChecked == true);
#else
                Settings settings;
                try
                {
                    settings = Probe.Configure(endpoint.Text, model.Text, password.Password,
                        (int)limit.SelectedItem, audio.IsChecked == true);
                }
                catch (ProbeException error)
                {
                    Notice("FormError", error.Message);
                    if (error.Code == "invalid_url") endpoint.Focus();
                    if (error.Code == "model") model.Focus();
                    if (error.Code == "key") password.Focus();
                    return;
                }
                password.Clear();
#endif
                confirming = true;
                try
                {
                    // Finish the button invocation before entering a modal message loop.
                    await Task.Yield();
                    if (closing || !Confirm(settings)) return;
                }
                finally { confirming = false; }
                if (closing) return;

                var startLabel = start.Content;
                var run = active = new CancellationTokenSource();
                Get<StackPanel>("Fields").IsEnabled = false;
                start.Content = "取消检测";
                start.Background = Color("#AF3347");
                Get<ProgressBar>("Progress").Visibility = Visibility.Visible;
                Get<TextBlock>("ResultTitle").Text = "API 线路检测结果";
                Notice("ExportStatus", null);
                copy.IsEnabled = preview.IsEnabled = evidence.IsEnabled = evidence.IsExpanded = false;
                report = null;
                SetResults(null);
                Get<ScrollViewer>("SummaryScroll").ScrollToTop();
                Get<ScrollViewer>("EvidenceScroll").ScrollToTop();
#if DESKTOP_FIXTURE
                state.Text = "正在离线模拟";
                summary.Text = "5 秒后生成模拟结果。可点击「取消检测」。";
#else
                state.Text = "正在检测 API 线路";
                summary.Text = "正在本机生成随机声画…";
#endif
                var progress = new Progress<string>(message => {
                    if (active == run && !run.IsCancellationRequested) summary.Text = message;
                });
                try
                {
#if DESKTOP_FIXTURE
                    report = await Task.Run(() => DesktopFixture.Run(settings, run.Token, ((IProgress<string>)progress).Report));
                    state.Text = "离线模拟 · " + settings.Model;
#else
                    report = await Task.Run(() => Probe.Run(settings, run.Token, ((IProgress<string>)progress).Report));
                    state.Text = "本次检测 · " + settings.Model;
#endif
                    summary.Text = report.Summary;
                    Get<ScrollViewer>("SummaryScroll").ScrollToTop();
                    SetResults(report);
                    copy.IsEnabled = preview.IsEnabled = evidence.IsEnabled = true;
                }
                catch (Exception error)
                {
                    state.Text = "检测已停止";
                    summary.Text = error is ProbeException ? error.Message : "本地检测异常，未能生成报告。请检查程序完整性。";
                }
                finally
                {
                    active = null;
                    run.Dispose();
                    start.Content = startLabel;
                    start.ClearValue(Control.BackgroundProperty);
                    start.IsEnabled = true;
                    Get<StackPanel>("Fields").IsEnabled = true;
                    Get<ProgressBar>("Progress").Visibility = Visibility.Collapsed;
                    if (closing) window.Close();
                    else state.BringIntoView();
                }
            }

            void SetResults(Report result)
            {
                // Only style the core's verdicts; the UI never computes a pass or a score.
                Badge("Visual", result?.Visual);
                Badge("Spoken", result?.Spoken);
                Badge("Standalone", result?.Standalone);
                Get<TextBlock>("Details").Text = result?.Details ?? "";
            }

            void Badge(string name, string value)
            {
                var text = Get<TextBlock>(name);
                var badge = (Border)text.Parent;
                text.Text = value ?? "未测试";
                switch (value)
                {
                    case "通过": text.Foreground = Color("#11634E"); badge.Background = Color("#DDF4EC"); break;
                    case "明确不支持":
                    case "测试未通过": text.Foreground = Color("#A3323F"); badge.Background = Color("#FDEBED"); break;
                    case "证据不足": text.Foreground = Color("#855107"); badge.Background = Color("#FFF1D2"); break;
                    default:
                        text.ClearValue(TextBlock.ForegroundProperty);
                        badge.ClearValue(Border.BackgroundProperty);
                        break;
                }
            }

            bool Confirm(Settings target)
            {
                var body = new StackPanel();
                void Item(string label, string value)
                {
                    body.Children.Add(new TextBlock { Text = label, FontWeight = FontWeights.SemiBold });
                    body.Children.Add(new TextBlock { Text = value, TextWrapping = TextWrapping.Wrap,
                        LineHeight = 22, Margin = new Thickness(0, 4, 0, 16), Foreground = Color("#405674") });
                }
#if DESKTOP_FIXTURE
                Item("示例地址（不会访问）", DesktopFixture.Address);
                Item("示例模型", target.Model);
                Item("模拟项目", (DesktopFixture.Full ? "模拟正常回传视频画面和声音。" : "模拟第 1 次视频请求返回 HTTP 400。") +
                    (target.Audio ? "\n已勾选独立音频。" : "\n本次不测独立音频。"));
                Item("模拟请求总上限", $"最多 {target.Limit} 次。所有事件均在本机生成，不发送数据，不计费。");
                return Dialog("确认离线模拟", "纯本地模拟 · 不联网，不计费", new ScrollViewer { Content = body,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto }, "确认并模拟", "返回修改", 570, 500);
#else
                Item("最终请求地址", target.Endpoint.AbsoluteUri);
                Item("线路使用的模型 ID 或别名", target.Model + "\n" + Probe.ModelHint(target.Model));
                Item("将发送的测试内容", "视频：在本机生成 8 秒短片，按需回传画面和英文数字口播，不预先上传整片。" +
                    (target.Audio ? "\n独立音频：另开一次会话，发送两组新的英文数字录音。" : "\n本次不测独立音频。"));
                Item("本次请求总上限", $"最多发起 {target.Limit} 次 API 请求。达到上限即停止，部分项目可能未测。请求上限不是费用上限。");
                body.Children.Add(new Border { Background = Color("#FFF2D9"), Padding = new Thickness(14, 12, 14, 12),
                    CornerRadius = new CornerRadius(7), Child = new TextBlock { Foreground = Color("#754607"),
                    Text = "请求可能产生费用。临时密钥会发送到上方地址用于 Bearer 认证，请确认该地址可信。取消检测无法撤回已发送的数据。",
                    TextWrapping = TextWrapping.Wrap, LineHeight = 22 } });
                return Dialog("确认联网检测", "请核对线路、发送内容和请求上限", new ScrollViewer { Content = body,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto }, "确认并联网", "返回修改", 570, 630);
#endif
            }

            void CopyDiagnostic()
            {
                if (report == null || active != null || closing) return;
                Notice("ExportStatus", CopyStatus(report, Clipboard.SetText));
                Get<TextBlock>("ExportStatus").BringIntoView();
            }

            void Export()
            {
                if (report == null || active != null || closing) return;
                var json = report.Json;
                var text = new TextBox { Text = json, IsReadOnly = true, IsUndoEnabled = false,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                    FontFamily = new FontFamily("Consolas, Microsoft YaHei UI"), FontSize = 14,
                    Background = Color("#F6F8FC"), BorderBrush = Color("#DDE5F2"), Padding = new Thickness(12) };
                AutomationProperties.SetName(text, "脱敏 JSON 报告");
                if (!Dialog("脱敏报告预览", "导出前请检查模型 ID 和检测记录。只保存下方 JSON。", text,
                    "另存为 JSON", "关闭", 720, 650)) return;
                try
                {
                    var picker = new SaveFileDialog { Title = "导出脱敏报告", DefaultExt = ".json", AddExtension = true,
                        Filter = "JSON 报告 (*.json)|*.json", FileName = $"Astra-{DateTime.Now:yyyyMMdd-HHmmss}.json",
                        OverwritePrompt = true, CheckPathExists = true };
                    if (picker.ShowDialog(window) != true) return;
                    if (!string.Equals(Path.GetExtension(picker.FileName), ".json", StringComparison.OrdinalIgnoreCase))
                    {
                        Notice("ExportStatus", "未保存，请使用 .json 扩展名。");
                        return;
                    }
                    File.WriteAllText(picker.FileName, json, new UTF8Encoding(false));
                    Notice("ExportStatus", "已保存脱敏 JSON 报告。");
                }
                catch (Exception) { Notice("ExportStatus", "无法写入报告，请检查文件名和保存位置。"); }
            }

            bool Dialog(string title, string note, FrameworkElement body, string action, string dismiss, double width, double height)
            {
                var area = SystemParameters.WorkArea;
                var dialog = new Window { Title = title, Owner = window, Icon = window.Icon, ShowInTaskbar = false,
                    WindowStartupLocation = WindowStartupLocation.CenterOwner, Width = Math.Min(width, area.Width - 16),
                    Height = Math.Min(height, area.Height - 16), MinWidth = 430, MinHeight = 320,
                    FontFamily = window.FontFamily, FontSize = window.FontSize, Foreground = window.Foreground,
                    Background = Brushes.White, UseLayoutRounding = true };
                var panel = new DockPanel { Margin = new Thickness(24) };
                var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
                    Margin = new Thickness(0, 20, 0, 0) };
                var cancel = new Button { IsCancel = true, Content = dismiss, Style = (Style)window.FindResource("Button"),
                    Margin = new Thickness(0, 0, 10, 0) };
                var accept = new Button { Content = action, Style = (Style)window.FindResource("Primary") };
                accept.Click += (s, e) => dialog.DialogResult = true;
                buttons.Children.Add(cancel);
                buttons.Children.Add(accept);
                DockPanel.SetDock(buttons, Dock.Bottom);
                panel.Children.Add(buttons);
                var heading = new TextBlock { Text = note, FontSize = 17, FontWeight = FontWeights.SemiBold,
                    TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 18) };
                DockPanel.SetDock(heading, Dock.Top);
                panel.Children.Add(heading);
                panel.Children.Add(body);
                dialog.Content = panel;
                // No default affirmative action: Enter on the initial focus cannot spend credits.
                dialog.Loaded += (s, e) => cancel.Focus();
                return dialog.ShowDialog() == true;
            }
        }
    }
}
