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

        [STAThread]
        public static void Main()
        {
            var app = new Application();
            app.Run(Desktop.CreateWindow());
        }

        internal static void Prepare(Window window)
        {
            T Find<T>(string name) where T : FrameworkElement => (T)window.FindName(name);
            Find<StackPanel>("Fields").Children.Remove(Find<StackPanel>("Credentials"));
            window.Title = "【离线模拟】" + window.Title;
            Find<TextBlock>("VersionLabel").Text = "离线模拟 · 不联网";
            Find<TextBlock>("Introduction").Text = "模拟 API 线路未接通原生视频工具，不使用密钥，不代表真实线路结果。";
            Find<TextBlock>("EndpointHint").Text = "只读示例，不会访问此地址。";
            Find<TextBox>("Endpoint").Text = Address;
            Find<TextBox>("Model").Text = Model;
            Find<TextBox>("Endpoint").IsReadOnly = Find<TextBox>("Model").IsReadOnly = true;
            Find<TextBlock>("State").Text = "等待离线模拟";
            Find<TextBlock>("Summary").Text = "可修改请求上限和独立音频选项，确认后模拟首个视频请求被拒。";
            Find<Button>("Start").Content = "开始模拟";
            Find<TextBlock>("StartHint").Text = "纯本地模拟，不联网，不计费。";
        }

        internal static Settings Options(int limit, bool audio) => new Settings(null, Model, null, limit, audio);

        internal static Report Run(Settings settings, CancellationToken token, Action<string> progress)
        {
            // Pass even an already-cancelled token into the real offline report path.
            token.WaitHandle.WaitOne(TimeSpan.FromSeconds(5));
            return Offline.Scenario("tool-type", settings.Limit, settings.Audio, token, progress);
        }
    }
}
#endif
