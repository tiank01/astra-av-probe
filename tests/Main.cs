using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Obj = System.Collections.Generic.Dictionary<string, object>;

namespace AstraProbe
{
    public static class Check
    {
        public static int Count { get; private set; }
        public static void That(bool passed, string label)
        {
            if (!passed) throw new Exception("FAILED: " + label);
            Count++;
        }
        public static void Throws(string code, Action action)
        {
            try { action(); }
            catch (ProbeException e) { That(e.Code == code, "expected " + code + ", got " + e.Code); return; }
            throw new Exception("Expected exception: " + code);
        }
    }

    public static class Tests
    {
        static Obj AssertFlow(string scenario, string visual, string spoken, string standalone,
                              int rounds, string stop = "complete", int limit = 6, bool? audio = null)
        {
            var result = Offline.Scenario(scenario, limit, audio);
            var data = Json.Parse(result.Json);
            Check.That(result.Visual == visual && result.Spoken == spoken && result.Standalone == standalone,
                scenario + " verdicts: " + result.Summary);
            Check.That((int)data["requests"] == rounds && Json.Str(data, "stopReason") == stop, scenario + " requests/termination");
            Check.That(Json.Str(data, "mode") == "offline-simulation" && result.Summary.Contains("模拟"), scenario + " marked as offline");
            Check.That(!new[] { "https:", "call_id", "video_id", "data:", "encrypted_content", "input_text", "output_text", "opaque", "Acknowledged" }
                .Any(s => result.Json.Contains(s) || result.Details.Contains(s)), scenario + " public fields only");
            return data;
        }

        static void Flows()
        {
            const string P = Report.Pass, U = Report.Unknown, N = Report.Untested, R = Report.Rejected, F = Report.Fail;
            var full = AssertFlow("full", P, P, P, 4);
            var proof = (Obj)full["evidence"];
            var usage = (Obj)full["usage"];
            Check.That((int)proof["pairedCalls"] == 2 && (int)proof["frameCount"] == 8 && (bool)proof["metadataReturned"], "replay not double-counted");
            Check.That((int)usage["inputTokens"] == 100 && (int)usage["outputTokens"] == 28, "usage from each completed response");
            AssertFlow("full", P, P, N, 3, audio: false);
            AssertFlow("full", P, P, N, 3, "budget", 3);
            AssertFlow("full", U, U, N, 1, "budget", 1);
            AssertFlow("refusal", R, R, N, 1, "unsupported_video");
            AssertFlow("refusal", R, R, P, 2, "unsupported_video", audio: true);
            AssertFlow("declaration", U, U, N, 1);
            var meta = AssertFlow("metadata", U, U, N, 2);
            Check.That((bool)((Obj)meta["evidence"])["metadataReturned"], "metadata-only identified");
            var fake = AssertFlow("receipt", U, U, N, 2);
            var scores = (Obj)fake["results"];
            Check.That((int)((Obj)scores["visual"])["score"] == 2 && (int)((Obj)scores["spoken"])["score"] == 2,
                "a perfect 4/4 with only a receipt is not a pass");
            AssertFlow("partial", U, U, N, 2);
            var mixed = (Obj)AssertFlow("mixed", U, U, N, 3)["evidence"];
            Check.That((int)mixed["pairedCalls"] == 2 && (int)mixed["nonemptyResults"] == 1,
                "an empty receipt after a full read is not a complete chain");
            AssertFlow("silent", P, U, N, 2);
            AssertFlow("wrong", P, F, N, 2);
            AssertFlow("audio-wrong", P, P, F, 3);
            AssertFlow("audio-refusal", P, P, R, 3, "unsupported_audio");
            AssertFlow("audio-interrupt", P, P, U, 3, "incomplete");
            var failedAudio = (Obj)AssertFlow("audio-network", P, P, U, 3, "network")["evidence"];
            Check.That((bool)failedAudio["standaloneAttempted"] && !(bool)failedAudio["standaloneSent"] &&
                       (int)failedAudio["bodiesWritten"] == 2, "DNS failure is not an audio upload");
            AssertFlow("commentary", U, U, N, 2);
            AssertFlow("bad-pair", U, U, N, 1, "pairing");
            AssertFlow("duplicate", U, U, N, 2, "pairing");
            var broken = AssertFlow("interrupted", U, U, N, 2, "interrupted");
            Check.That((int)((Obj)broken["evidence"])["pairedCalls"] == 0 && ((Obj)broken["usage"])["inputTokens"] == null,
                "unconfirmed delivery and incomplete usage");
            AssertFlow("missing", U, U, N, 1, "missing_terminal");
            foreach (var name in new[] { "timeout", "auth", "quota", "rate_limit", "server" })
                AssertFlow(name, U, U, N, 1, name, audio: true);
            var unknown = AssertFlow("no-usage", P, P, N, 2);
            Check.That(((Obj)unknown["usage"])["inputTokens"] == null, "usage unknown is not zero");
            var missing = AssertFlow("no-answer", U, U, N, 2);
            Check.That(((Obj)((Obj)missing["results"])["spoken"])["score"] == null, "unscorable is not zero");
            var example = new Obj { ["visual"] = new[] { "007", "704" } };
            Check.That(Detection.Score(example, "visual", new[] { "007", "704" }) == 2, "preserve leading zeros");
            Check.That(Detection.Score(example, "visual", new[] { "007", "047" }) == 1, "partial score");
            using (var cancel = new CancellationTokenSource())
            {
                var result = Offline.Scenario("full", token: cancel.Token, progress: text => {
                    if (text.Contains("独立音频")) cancel.Cancel();
                });
                Check.That(result.Visual == P && result.Spoken == P && result.Standalone == N &&
                    (int)Json.Parse(result.Json)["requests"] == 3 && result.StopReason.Contains("取消"), "cancel before dispatch retains completed video");
            }
        }

        static void SettingsAndPrivacy()
        {
            const string url = "https://probe.invalid/v1", model = "example-astra", key = "fixture-private";
            Check.Throws("invalid_url", () => Probe.Configure(url + "/FIXTURE-private", model, key, 6, true));
            Check.Throws("model", () => Probe.Configure(url, "bad/" + key, key, 6, true));
            Check.Throws("model", () => Probe.Configure(url, "C:\\example\\file", key, 6, true));
            Check.Throws("model", () => Probe.Configure(url, "sk-placeholder", key, 6, true));
            Check.Throws("limit", () => Probe.Configure(url, model, key, 0, false));
            Check.Throws("limit", () => Probe.Configure(url, model, key, 13, false));
            Check.Throws("key", () => Probe.Configure(url, model, "", 1, false));
            Check.Throws("key", () => Probe.Configure(url, model, "short", 1, false));
            var settings = Probe.Configure(url, model, key, 6, true);
            var report = Probe.Run(settings, new CancellationToken(true), null);
            Check.That(!report.Json.Contains(key) && !report.Json.Contains("probe.invalid") && report.Visual == Report.Untested &&
                report.Standalone == Report.Untested && (int)Json.Parse(report.Json)["requests"] == 0, "no secrets or incorrect claims after cancel");
            Check.Throws("key", () => Probe.Run(settings, new CancellationToken(true), null));
        }

        static void AudioContract()
        {
            // Golden inline form per https://developers.openai.com/api/docs/guides/audio-understanding
            var settings = new Settings(null, "example-astra", null, 2, true);
            bool checkedAudio = false;
            var run = new Detection(settings, true, CancellationToken.None, null);
            run.Execute(sample => (body, dispatched, written) => {
                dispatched(); written();
                if (body.ContainsKey("tools")) throw new ProbeException("unsupported_video");
                var req = Json.Parse(Json.Stringify(body));
                var message = (Obj)Json.Array(req, "input").Single();
                var part = Json.Array(message, "content").OfType<Obj>().Single(x => Json.Str(x, "type") == "input_audio");
                const string golden = "{\"type\":\"input_audio\",\"audio_url\":\"data:audio/wav;base64,...\"}";
                checkedAudio = Json.Str(message, "role") == "user" && Json.Stringify(part).Replace(Convert.ToBase64String(sample.AudioWav()), "...") == golden;
                return new Obj { ["output"] = new object[0] };
            });
            Check.That(checkedAudio, "independent inline WAV golden request, no nested chat input or uploaded file");
        }

        static void Gui(bool render)
        {
            var window = Desktop.CreateWindow();
            T Find<T>(string name) where T : FrameworkElement => (T)window.FindName(name);
            Check.That(Find<PasswordBox>("Key").Password.Length == 0 && Find<TextBox>("Endpoint").Text.Length == 0, "no prefilled secrets or host");
            Check.That(!Find<Button>("Start").IsEnabled && !Find<Button>("Preview").IsEnabled, "disabled until ready");
            Check.That((int)Find<ComboBox>("Limit").SelectedItem == 6 && Find<CheckBox>("Audio").IsChecked == true, "default budget and audio");
            var view = (FrameworkElement)window.Content;
            view.SetValue(Control.BackgroundProperty, window.Background);
            // Pump the real startup/self-test handler without displaying a window
            // or interacting with the desktop. Nothing here can confirm a run.
            var loop = new DispatcherFrame();
            var cutoff = new DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
            cutoff.Tick += (s, e) => loop.Continue = false;
            var ready = Find<Button>("LocalCheck");
            ready.IsEnabledChanged += (s, e) => { if (ready.IsEnabled) loop.Continue = false; };
            cutoff.Start();
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            window.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent, window));
            Dispatcher.PushFrame(loop);
            cutoff.Stop();
            Check.That(Find<Button>("Start").IsEnabled && Find<TextBlock>("LocalState").Text == "离线自检通过", "startup completed offline");
            Check.That(Find<TextBlock>("Standalone").Text == "未测试" && !Find<Button>("Preview").IsEnabled, "simulation cannot become a live verdict");
            var size = new Size(1040, 716);
            view.Measure(size); view.Arrange(new Rect(size)); view.UpdateLayout();
            Check.That(Find<Button>("Start").ActualWidth > 200 && Find<TextBlock>("Visual").ActualWidth > 0, "usable desktop layout");
            if (render)
            {
                var bitmap = new RenderTargetBitmap((int)size.Width, (int)size.Height, 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(view);
                var png = new PngBitmapEncoder(); png.Frames.Add(BitmapFrame.Create(bitmap));
                using (var file = File.Create("dist/desktop.png")) png.Save(file);
            }
            Find<TextBox>("Endpoint").Text = "http://bad.invalid";
            Find<Button>("Start").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check.That(Find<TextBlock>("FormError").Text.Contains("HTTPS"), "clear inline validation, no dispatch");
            window.Close();
        }

        [STAThread]
        public static int Main(string[] args)
        {
            Console.OutputEncoding = new UTF8Encoding(false);
            try
            {
                WireTests.Run(); MediaTests.Run(); SettingsAndPrivacy(); AudioContract(); Flows(); Gui(args.Contains("--render"));
                Console.WriteLine("PASS: {0} offline assertions; no model API contacted.", Check.Count);
                if (args.Contains("--samples"))
                {
                    Directory.CreateDirectory("docs/samples");
                    foreach (string name in new[] { "full", "receipt", "refusal" })
                    {
                        var data = Json.Parse(Offline.Scenario(name).Json);
                        data["testedAt"] = "2026-01-01T00:00:00.0000000Z"; data["elapsedMs"] = 1234;
                        File.WriteAllText("docs/samples/" + name + ".json", Json.Pretty(data) + "\n", new UTF8Encoding(false));
                    }
                }
                return 0;
            }
            catch (Exception e) { Console.Error.WriteLine(e); return 1; }
        }
    }
}
