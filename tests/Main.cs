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

        static void FirstRejection()
        {
            var fieldError = Offline.Scenario("tool-type", audio: true);
            var route = Json.Parse(fieldError.Json);
            Check.That(Json.Str(route, "scope") == "api-route" && (int)route["requests"] == 1 &&
                fieldError.Visual == Report.Unknown && fieldError.Standalone == Report.Untested,
                "the route is under test; invalid tool type never authorizes a follow-up");
            foreach (string text in new[] { fieldError.Summary, Cli.FormatReport(fieldError), fieldError.SafeDiagnostic })
                Check.That(text.Contains("线路") && text.Contains("video_read") && text.Contains("tools[0].type") &&
                    text.Contains("HTTP 400") && !text.Contains("明确不支持"), "explain the failed tool declaration without attributing blame");
            Check.That(Offline.Scenario("full").Summary.Contains("线路") && !Offline.Scenario("receipt").Summary.Contains("验证通过"),
                "only complete media evidence verifies the route");
            // A generic rejection must explain the failed request without proving a feature limit.
            var report = Offline.Scenario("http-400", audio: true);
            var data = Json.Parse(report.Json);
            Check.That((int)data["requests"] == 1 && report.Visual == Report.Unknown &&
                report.Spoken == Report.Unknown && report.Standalone == Report.Untested, "generic first rejection stops before audio");
            Check.That(report.Summary.Contains("HTTP 400") && report.Summary.Contains("独立音频") &&
                Json.Str(data, "standaloneSkipReason") == "previous_failure", "explain the rejection and skipped audio");
            var trace = (Obj)Json.Array(data, "diagnostics").Single();
            Check.That((int)trace["request"] == 1 && (int)trace["httpStatus"] == 400 &&
                Json.Str(trace, "stage") == "video_initial" && trace["sseEvent"] == null, "first failure evidence");
            var refusal = Offline.Scenario("refusal", audio: true);
            Check.That(refusal.Standalone == Report.Pass && refusal.Summary.Contains("video_read"), "audio cannot erase explicit refusal");
            var invalid = Offline.Scenario("bad-compression", audio: true);
            Check.That(invalid.Visual == Report.Unknown && invalid.Standalone == Report.Untested &&
                invalid.Summary.Contains("compression"), "invalid value is not a media refusal");
        }

        static void DiagnosticBoundaries()
        {
            var settings = new Settings(null, "tenant-private-model", null, 4, true);
            Report Run(Exchange exchange) => new Detection(settings, true, CancellationToken.None, null).Execute(sample => exchange);
            var early = Run((body, dispatch, written, observe) => {
                dispatch(); observe(403); throw Wire.Rejection(403, null);
            });
            var trace = (Obj)Json.Array(Json.Parse(early.Json), "diagnostics").Single();
            Check.That(!(bool)trace["bodyWritten"] && (int)trace["httpStatus"] == 403 &&
                early.SafeDiagnostic.Contains("未确认写入"), "gateway can reject before the body is written");
            string exported = early.Json, copied = null;
            Check.That(Desktop.CopyStatus(early, text => copied = text).Contains("已复制") &&
                copied == early.SafeDiagnostic && !copied.Contains(settings.Model) && exported.Contains(settings.Model),
                "copy uses only the safe view; JSON retains the configured model");
            var failed = Desktop.CopyStatus(early, text => { throw new InvalidOperationException("private-detail"); });
            Check.That(failed.Contains("复制失败") && !failed.Contains("private-detail") && early.Json == exported,
                "clipboard contention leaves preview/export intact");
            var unrelated = Run((body, dispatch, written, observe) => {
                dispatch(); written(); observe(200);
                throw Wire.Rejection(0, new Obj { ["message"] = "input_audio is not supported" }, "error");
            });
            trace = (Obj)Json.Array(Json.Parse(unrelated.Json), "diagnostics").Single();
            Check.That(unrelated.Visual == Report.Unknown && unrelated.Standalone == Report.Untested &&
                (int)trace["httpStatus"] == 200 && Json.Str(trace,"sseEvent") == "error" && trace["field"] == null,
                "cross-stage refusal does not trigger audio or claim a video limitation");
            var absent = Run((body, dispatch, written, observe) => {
                dispatch(); written(); observe(422);
                throw Wire.Rejection(422, new Obj { ["message"] = "video_read_call_output is not supported" });
            });
            Check.That(absent.Visual == Report.Unknown && absent.Standalone == Report.Untested &&
                (int)Json.Parse(absent.Json)["requests"] == 1, "unsubmitted output rejection cannot authorize an audio follow-up");
            var both = Run((body, dispatch, written, observe) => {
                dispatch(); written(); observe(400);
                throw Wire.Rejection(400, new Obj { ["message"] = body.ContainsKey("tools") ?
                    "video_read is not supported" : "input_audio is not supported" });
            });
            Check.That(both.Visual == Report.Rejected && both.Standalone == Report.Rejected &&
                both.Summary.Contains("video_read") && both.Summary.Contains("input_audio") &&
                Json.Array(Json.Parse(both.Json), "diagnostics").Length == 2, "two separate refusals stay visible");
            var badPair = Json.Parse(Offline.Scenario("bad-pair").Json);
            trace = (Obj)Json.Array(badPair, "diagnostics").Single();
            Check.That((bool)trace["completed"] && Json.Str(trace, "category") == "pairing",
                "a complete stream does not imply the tool result validated");
            int outputCount = 0;
            var batch = Run((body, dispatch, written, observe) => {
                dispatch(); written();
                var input = Json.Array(body, "input").Cast<Obj>().ToArray();
                if (input.Length == 1) {
                    observe(200);
                    var media = (Obj)Json.Array(input[0], "content")[1];
                    var calls = new[] { "first_private_id", "second_private_id" }.Select(id => new Obj {
                        ["type"] = "video_metadata_call", ["call_id"] = id,
                        ["execution"] = "client", ["video_id"] = media["video_id"]
                    }).ToArray();
                    return new Obj { ["output"] = calls };
                }
                outputCount = input.Count(item => Json.Str(item, "type") == "video_metadata_call_output");
                observe(400); throw Wire.Rejection(400, null);
            });
            var batchData = Json.Parse(batch.Json);
            trace = (Obj)Json.Array(batchData, "diagnostics").Last();
            Check.That(outputCount == 2 && (int)batchData["requests"] == 2 && (int)((Obj)batchData["evidence"])["pairedCalls"] == 0 &&
                Json.Str(trace, "stage") == "tool_output" && trace["field"] == null && !batch.Json.Contains("private_id") &&
                !batch.SafeDiagnostic.Contains("private_id"), "one generic failure for a batch; no invented attribution or successful pairing");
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
            run.Execute(sample => (body, dispatched, written, observed) => {
                dispatched(); written();
                observed(200);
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

        static void Arrange(FrameworkElement view, Size size)
        {
            view.Measure(size);
            view.Arrange(new Rect(size));
            FlushLayout(view);
        }

        static void FlushLayout(FrameworkElement view)
        {
            view.UpdateLayout();
            // ScrollViewer's offset changes and BringIntoView finish during a layout pass.
            Dispatcher.CurrentDispatcher.Invoke(new Action(() => {}), DispatcherPriority.ApplicationIdle);
            view.UpdateLayout();
        }

        static Rect BoundsIn(FrameworkElement element, FrameworkElement view) =>
            element.TransformToAncestor(view).TransformBounds(new Rect(element.RenderSize));

        // Compare in WPF DIPs, ignoring small differences from pixel rounding.
        const double LayoutTolerance = 2;

        static bool InViewport(FrameworkElement element, FrameworkElement view, Size size)
        {
            if (element.ActualWidth <= 0 || element.ActualHeight <= 0) return false;
            var viewport = new Rect(size);
            // Check nested clipping as well as the outer viewport, not just ActualHeight.
            for (Visual visual = element; visual != view; visual = (Visual)VisualTreeHelper.GetParent(visual))
            {
                // IsVisible is false offscreen even when every ancestor participates in layout.
                if (visual is UIElement item && item.Visibility != Visibility.Visible) return false;
                var clip = VisualTreeHelper.GetClip(visual);
                if (clip != null) viewport.Intersect(visual.TransformToAncestor(view).TransformBounds(clip.Bounds));
            }
            if (viewport.IsEmpty) return false;
            viewport.Inflate(LayoutTolerance, LayoutTolerance);
            return viewport.Contains(BoundsIn(element, view));
        }

        static void EvidenceLayout(Window window, FrameworkElement view, Size size)
        {
            T Find<T>(string name) where T : FrameworkElement => (T)window.FindName(name);
            var start = Find<Button>("Start");
            var copy = Find<Button>("Copy");
            var preview = Find<Button>("Preview");
            var evidence = Find<Expander>("Evidence");
            var scroll = Find<ScrollViewer>("EvidenceScroll");
            var details = Find<TextBlock>("Details");

            // Supply long synthetic evidence directly to the real controls, without
            // starting a detection, showing a dialog, or touching the clipboard.
            evidence.IsEnabled = copy.IsEnabled = preview.IsEnabled = true;
            details.Text = string.Join("\n", Enumerable.Range(1, 64).Select(i => "Offline evidence row " + i));
            evidence.IsExpanded = false;
            Arrange(view, size);
            Check.That(InViewport(start, view, size), "Start is visible at the default size before expanding evidence");
            var before = BoundsIn(start, view).TopLeft;
            var header = Find<TextBlock>("EvidenceLabel");
            var headerBefore = BoundsIn(header, view).TopLeft;
            void AssertStable(string phase)
            {
                var current = BoundsIn(start, view).TopLeft;
                Check.That((current - before).Length <= LayoutTolerance,
                    $"default-size Start stays put {phase}: ({before.X:F1}, {before.Y:F1}) -> ({current.X:F1}, {current.Y:F1}) DIPs");
                Check.That((BoundsIn(header, view).TopLeft - headerBefore).Length <= LayoutTolerance,
                    "disclosure remains under the pointer " + phase);
                Check.That(InViewport(start, view, size) && InViewport(copy, view, size) && InViewport(preview, view, size),
                    "default-size bottom actions remain in the viewport " + phase);
            }

            evidence.IsExpanded = true;
            Arrange(view, size);
            AssertStable("after expanding evidence");
            Check.That(InViewport(scroll, view, size) && scroll.ViewportHeight > 0 && scroll.ScrollableHeight > LayoutTolerance,
                "long evidence has a visible viewport and overflows it");
            var initialOffset = scroll.VerticalOffset;
            var initialTop = BoundsIn(details, view).Top;
            scroll.ScrollToBottom();
            FlushLayout(view);
            Check.That(scroll.VerticalOffset > initialOffset + LayoutTolerance &&
                Math.Abs(scroll.VerticalOffset - scroll.ScrollableHeight) <= LayoutTolerance &&
                BoundsIn(details, view).Top < initialTop - LayoutTolerance, "evidence content actually scrolls to the bottom");
            AssertStable("while evidence is scrolled");

            evidence.IsExpanded = false;
            Arrange(view, size);
            AssertStable("after collapsing evidence");

            var rejected = Offline.Scenario("tool-type", audio: true);
            Find<TextBlock>("Summary").Text = rejected.Summary;
            details.Text = rejected.Details;
            Find<TextBlock>("Visual").Text = rejected.Visual;
            Find<TextBlock>("Spoken").Text = rejected.Spoken;
            Find<Expander>("Budget").IsExpanded = true;
            Arrange(view, size);
            evidence.IsExpanded = true;
            Arrange(view, size);
            AssertStable("with a long rejection and both disclosures open");
            var results = Find<ScrollViewer>("ResultsScroll");
            Check.That(results.ScrollableHeight == 0 && results.ComputedVerticalScrollBarVisibility != Visibility.Visible,
                "no unused outer scrollbar after expanding long failure details");

            foreach (var compact in new[] { new Size(680, size.Height), new Size(size.Width, 430), new Size(680, 430) })
            {
                evidence.IsExpanded = true;
                Arrange(view, compact);
                string label = $"{compact.Width} × {compact.Height} DIP";
                if (compact.Width < size.Width)
                    Check.That(BoundsIn(start, view).Bottom <= BoundsIn(Find<TextBlock>("Visual"), view).Top + LayoutTolerance,
                        label + ": results stack below the setup form");
                void Reach(FrameworkElement target, string name = null)
                {
                    target.BringIntoView();
                    FlushLayout(view);
                    Check.That(InViewport(target, view, compact), label + ": " + (name ?? target.Name) + " can be brought into view");
                }
                Reach(start);
                Reach(scroll, "evidence viewport");
                Reach(copy);
                Reach(preview);
                Reach(start);
            }
        }

        static void Gui(bool render)
        {
            var window = Desktop.CreateWindow();
            T Find<T>(string name) where T : FrameworkElement => (T)window.FindName(name);
            Check.That(window.Icon != null && ((BitmapSource)Find<Image>("Brand").Source).PixelWidth >= 128,
                "embedded title bar and high-resolution header icons");
            Check.That(Find<PasswordBox>("Key").Password.Length == 0 && Find<TextBox>("Endpoint").Text.Length == 0, "no prefilled secrets or host");
            Check.That(!Find<Button>("Start").IsEnabled && !Find<Button>("Preview").IsEnabled &&
                !Find<Button>("Copy").IsEnabled, "disabled until ready");
            Check.That((int)Find<ComboBox>("Limit").SelectedItem == 6 && Find<CheckBox>("Audio").IsChecked == true, "default budget and audio");
            var model = Find<TextBox>("Model");
            var hint = Find<TextBlock>("ModelHint");
            Check.That(model.Text == Probe.DefaultModel && hint.Text.Contains("GPT-6.3 Astra") &&
                Find<TextBlock>("Introduction").Text.Contains("线路"), "explain the supported model and route before asking for credentials");
            model.Text = "private-route-alias";
            Check.That(hint.Text.Contains("映射") && !hint.Text.Contains(model.Text), "route aliases require a mapping check, not an identity verdict");
            model.Text = "gpt-6.2-sol";
            Check.That(hint.Text.Contains("不支持") && hint.Text.Contains("Sol"), "known Sol ID is not an Astra route test");
            model.Text = Probe.DefaultModel;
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
            // Nominal default client area in DIPs; don't depend on the current monitor work area.
            var size = new Size(1040, 716);
            Arrange(view, size);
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

            var layoutWindow = Desktop.CreateWindow();
            EvidenceLayout(layoutWindow, (FrameworkElement)layoutWindow.Content, size);
            layoutWindow.Close();
        }

        [STAThread]
        public static int Main(string[] args)
        {
            Console.OutputEncoding = new UTF8Encoding(false);
            try
            {
                WireTests.Run(); MediaTests.Run(); SettingsAndPrivacy(); AudioContract(); Flows(); FirstRejection();
                DiagnosticBoundaries(); DiagnosticTests.Run(); Gui(args.Contains("--render"));
                if (args.Contains("--samples") || args.Contains("--verify-samples"))
                {
                    if (args.Contains("--samples")) Directory.CreateDirectory("docs/samples");
                    foreach (string name in new[] { "full", "receipt", "refusal", "http-400" })
                    {
                        var data = Json.Parse(Offline.Scenario(name, audio: name != "receipt").Json);
                        data["testedAt"] = "2026-01-01T00:00:00.0000000Z"; data["elapsedMs"] = 1234;
                        string path = "docs/samples/" + name + ".json";
                        string expected = Json.Pretty(data).Replace("\r\n", "\n") + "\n";
                        if (args.Contains("--samples")) File.WriteAllText(path, expected, new UTF8Encoding(false));
                        if (args.Contains("--verify-samples"))
                            Check.That(File.ReadAllText(path).Replace("\r\n", "\n") == expected, "package only generated offline examples: " + name);
                    }
                }
                Console.WriteLine("PASS: {0} offline assertions; no model API contacted.", Check.Count);
                return 0;
            }
            catch (Exception e) { Console.Error.WriteLine(e); return 1; }
        }
    }
}
