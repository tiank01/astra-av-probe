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
                new Session(window);
                return window;
            }
        }

        sealed class Session
        {
            readonly Window window;
            readonly Button start, preview, local;
            readonly PasswordBox password;
            readonly TextBox endpoint, model;
            readonly ComboBox limit;
            readonly CheckBox audio;
            readonly Expander evidence;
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
                password = Get<PasswordBox>("Key");
                audio = Get<CheckBox>("Audio");
                limit = Get<ComboBox>("Limit");
                start = Get<Button>("Start");
                local = Get<Button>("LocalCheck");
                preview = Get<Button>("Preview");
                evidence = Get<Expander>("Evidence");
                state = Get<TextBlock>("State");
                summary = Get<TextBlock>("Summary");
                for (int i = 1; i <= 12; i++) limit.Items.Add(i);
                limit.SelectedItem = 6;
                limit.SelectionChanged += (s, e) => UpdateBudget();
                audio.Checked += (s, e) => UpdateBudget();
                audio.Unchecked += (s, e) => UpdateBudget();
                UpdateBudget();
                endpoint.TextChanged += (s, e) => Edited();
                model.TextChanged += (s, e) => Edited();
                password.PasswordChanged += (s, e) => Notice("FormError", null);
                start.TabIndex = 7;
                start.Click += async (s, e) => await StartOrCancel();
                local.Click += (s, e) => MessageBox.Show(window, localMessage, "离线自检 · 未调用 API",
                    MessageBoxButton.OK, ready ? MessageBoxImage.Information : MessageBoxImage.Warning);
                preview.Click += (s, e) => Export();
                window.Closing += Closing;
                window.PreviewKeyDown += (s, e) => {
                    if (e.Key == Key.Escape && active != null) { Cancel(); e.Handled = true; }
                };
                var area = SystemParameters.WorkArea;
                window.Width = Math.Min(window.Width, area.Width - 12);
                window.Height = Math.Min(window.Height, area.Height - 12);
                window.SizeChanged += (s, e) => Layout();
                Layout();
                window.Loaded += Loaded;
            }

            void Layout()
            {
                bool narrow = (window.ActualWidth > 0 ? window.ActualWidth : window.Width) < 890;
                var setup = Get<Border>("SetupCard");
                var results = Get<Border>("ResultsCard");
                Grid.SetColumnSpan(setup, narrow ? 2 : 1);
                Grid.SetColumnSpan(results, narrow ? 2 : 1);
                Grid.SetColumn(results, narrow ? 0 : 1);
                Grid.SetRow(results, narrow ? 1 : 0);
                setup.Margin = narrow ? new Thickness(0, 0, 0, 18) : new Thickness(0, 0, 10, 0);
                results.Margin = narrow ? new Thickness(0) : new Thickness(10, 0, 0, 0);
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
                if (report != null) Get<TextBlock>("ResultTitle").Text = "上次检测结果";
            }

            void UpdateBudget()
            {
                Edited();
                Get<TextBlock>("LimitLabel").Text = $"请求总上限：{limit.SelectedItem} 次";
                Get<TextBlock>("BudgetHint").Text = audio.IsChecked == true
                    ? "视频与独立音频共用。上限过低时，可能来不及测试独立音频。"
                    : "达到上限即停止。视频读取和回传通常需要多次请求。";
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
                    password.Clear();
                    state.Text = "离线自检失败";
                    summary.Text = localMessage + " 未发送 API 请求。";
                    Notice("FormError", localMessage);
                }
            }

            void Closing(object sender, CancelEventArgs e)
            {
                closing = true;
                password.Clear();
                // Let the core finish cancellation and release its in-memory samples.
                if (active != null) { e.Cancel = true; Cancel(); }
            }

            void Cancel()
            {
                if (active == null || active.IsCancellationRequested) return;
                start.IsEnabled = false;
                start.Content = "正在取消…";
                state.Text = "正在取消";
                summary.Text = "不再发送新请求，正在整理已完成项目。";
                active.Cancel();
            }

            async Task StartOrCancel()
            {
                if (active != null) { Cancel(); return; }
                if (!ready || confirming || closing) return;
                Notice("FormError", null);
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
                confirming = true;
                password.Clear();
                try { if (!Confirm(settings)) return; }
                finally { confirming = false; }
                if (closing) return;

                var run = active = new CancellationTokenSource();
                Get<StackPanel>("Fields").IsEnabled = false;
                start.Content = "取消检测";
                start.Background = Color("#AF3347");
                Get<ProgressBar>("Progress").Visibility = Visibility.Visible;
                Get<TextBlock>("ResultTitle").Text = "检测结果";
                Notice("ExportStatus", null);
                preview.IsEnabled = evidence.IsEnabled = evidence.IsExpanded = false;
                report = null;
                SetResults(null);
                state.Text = "正在检测";
                summary.Text = "正在本机生成随机声画…";
                var progress = new Progress<string>(message => {
                    if (active == run && !run.IsCancellationRequested) summary.Text = message;
                });
                try
                {
                    report = await Task.Run(() => Probe.Run(settings, run.Token, ((IProgress<string>)progress).Report));
                    SetResults(report);
                    state.Text = "本次结果 · " + settings.Model;
                    summary.Text = report.Summary;
                    preview.IsEnabled = evidence.IsEnabled = true;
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
                    start.Content = "开始检测";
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
                Item("最终请求地址", target.Endpoint.AbsoluteUri);
                Item("模型 ID", target.Model);
                Item("测试项目与发送内容", "视频画面和视频内声音：按模型请求回传本机合成的 8 秒短片中的画面和英文数字口播，不预先上传整片。" +
                    (target.Audio ? "\n独立音频：在新上下文中另发两组随机英文数字口播。" : "\n本次不测独立音频。"));
                Item("本次请求总上限", $"最多 {target.Limit} 次 API 请求。达到上限即停止，部分项目可能未完成。请求上限不是费用上限。");
                body.Children.Add(new Border { Background = Color("#FFF2D9"), Padding = new Thickness(14, 12, 14, 12),
                    CornerRadius = new CornerRadius(7), Child = new TextBlock { Foreground = Color("#754607"),
                    Text = "请求可能产生费用。临时密钥将用于以上地址的 Bearer 认证。请确认信任该地址；取消不能撤回已发送的数据。",
                    TextWrapping = TextWrapping.Wrap, LineHeight = 22 } });
                return Dialog("确认联网检测", "请核对目标与本次预算", new ScrollViewer { Content = body,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto }, "确认并联网", "返回修改", 570, 630);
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
                var dialog = new Window { Title = title, Owner = window, ShowInTaskbar = false,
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
