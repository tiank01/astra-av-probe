#if DESKTOP_FIXTURE
using System;
using System.Threading;
using System.Windows;
using System.Windows.Controls;

namespace AstraProbe
{
    // Separate test executable. No runtime switch or credential is needed.
    internal static class DesktopFixture
    {
        internal const string Address = "https://example.invalid/v1/responses";
        const string Model = "example-astra";
        internal static bool Full { get; private set; }

        [STAThread]
        public static void Main()
        {
            var app = new Application();
            app.Run(Desktop.CreateWindow());
        }

        internal static void Prepare(Window window, Action edited)
        {
            T Find<T>(string name) where T : FrameworkElement => (T)window.FindName(name);
            var slot = Find<StackPanel>("Credentials");
            slot.Children.Clear();
            var full = new CheckBox { Content = "模拟正常回传（不勾选则模拟 HTTP 400）",
                VerticalContentAlignment = VerticalAlignment.Center, Padding = new Thickness(6, 0, 0, 0), TabIndex = 3 };
            full.Checked += (s, e) => { Full = true; edited(); };
            full.Unchecked += (s, e) => { Full = false; edited(); };
            slot.Children.Add(full);
            window.Title = "【离线模拟】" + window.Title;
            Find<TextBlock>("VersionLabel").Text = "离线模拟 · 不联网";
            Find<TextBlock>("Introduction").Text = "模拟 API 线路的响应，不使用密钥，不代表真实线路结果。";
            Find<TextBlock>("EndpointHint").Text = "只读示例，不会访问此地址。";
            Find<TextBox>("Endpoint").Text = Address;
            Find<TextBox>("Model").Text = Model;
            Find<TextBox>("Endpoint").IsReadOnly = Find<TextBox>("Model").IsReadOnly = true;
            Find<TextBlock>("State").Text = "等待离线模拟";
            Find<TextBlock>("Summary").Text = "选择模拟场景、请求上限和独立音频选项，确认后开始。";
            Find<Button>("Start").Content = "开始模拟";
            Find<TextBlock>("StartHint").Text = "纯本地模拟，不联网，不计费。";
        }

        internal static Settings Options(int limit, bool audio) => new Settings(null, Model, null, limit, audio);

        internal static Report Run(Settings settings, CancellationToken token, Action<string> progress)
        {
            // Pass even an already-cancelled token into the real offline report path.
            token.WaitHandle.WaitOne(TimeSpan.FromSeconds(5));
            return Offline.Scenario(Full ? "full" : "tool-type", settings.Limit, settings.Audio, token, progress);
        }
    }
}
#endif
