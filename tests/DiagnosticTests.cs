using System;
using System.Linq;
using System.Threading;
using Obj = System.Collections.Generic.Dictionary<string, object>;

namespace AstraProbe
{
    internal static class DiagnosticTests
    {
        const string P = Report.Pass, U = Report.Unknown, N = Report.Untested, R = Report.Rejected;
        const string Init = "video_initial", Return = "tool_output", Audio = "standalone_audio";
        const string Previous = "previous_failure";

        static Obj Inspect(Report report, string label, string visual, string spoken, string audio, int count, string stop, string skip)
        {
            var data = Json.Parse(report.Json);
            var evidence = (Obj)data["evidence"];
            var usage = (Obj)data["usage"];
            var rows = Json.Array(data, "diagnostics").Cast<Obj>().ToArray();
            Check.That(rows.Length == count && Equals(data["requests"], count), label + " one row per attempt");
            Check.That(Equals(evidence["bodiesWritten"], rows.Count(x => Equals(x["bodyWritten"], true))) &&
                       Equals(evidence["completedResponses"], rows.Count(x => Equals(x["completed"], true))), label + " trace counters agree");
            Check.That(report.Visual == visual && report.Spoken == spoken && report.Standalone == audio &&
                       Equals(data["stopReason"], stop) && Equals(data["standaloneSkipReason"], skip), label + " verdicts/stop/skip");
            Check.That(Json.Str(data, "schemaVersion") == "1.1" && Json.Str(data, "detectorVersion") == Probe.Version &&
                       Json.Str(data, "mode") == "offline-simulation", label + " schema and simulation version");
            var results = (Obj)data["results"];
            Check.That(Json.Str((Obj)results["visual"], "status") == visual && Json.Str((Obj)results["spoken"], "status") == spoken &&
                       Json.Str((Obj)results["standalone"], "status") == audio, label + " JSON verdicts agree");
            if (count == 0 || rows.Any(x => Equals(x["completed"], false)))
                Check.That(usage["inputTokens"] == null && usage["outputTokens"] == null, label + " missing usage stays unknown");
            Check.That(Json.Str(data, "model") == "example-astra" && report.Details.Contains("example-astra") &&
                       !report.SafeDiagnostic.Contains("example-astra"), label + " copy excludes model unlike details/export");
            return data;
        }

        static void Trace(Obj data, int request, string stage, bool written, int? status, bool completed,
                          string category = null, string field = null, string sseEvent = null)
        {
            var row = (Obj)Json.Array(data, "diagnostics")[request - 1];
            Check.That(Equals(row["request"], request) && Equals(row["stage"], stage) && Equals(row["bodyWritten"], written) &&
                       Equals(row["httpStatus"], status) && Equals(row["completed"], completed) && Equals(row["category"], category) &&
                       Equals(row["field"], field) && Equals(row["sseEvent"], sseEvent), stage + " trace #" + request + ": " + Json.Stringify(row));
        }

        static void FirstRejections()
        {
            foreach (int status in new[] { 400, 404, 422 })
            {
                string name = "http-" + status;
                var report = Offline.Scenario(name, audio: true);
                Trace(Inspect(report, name, U, U, N, 1, "http_error", Previous), 1, Init, true, status, false, "http_error");
                string http = "HTTP " + status;
                Check.That(report.Summary.Contains(http) && report.Summary.Contains("独立音频") && report.Details.Contains(http) &&
                           report.SafeDiagnostic.Contains(http) && Cli.FormatReport(report).Contains(http), name + " human-readable status");
            }
            var bad = Offline.Scenario("bad-compression", audio: true);
            Trace(Inspect(bad, "compression", U, U, N, 1, "parameter", Previous), 1, Init, true, 422, false, "parameter", "compression");
            Check.That(bad.Summary.Contains("compression") && bad.SafeDiagnostic.Contains("compression"), "copy retains safe field");
            Trace(Inspect(Offline.Scenario("allowed-values", audio: true), "allowed values", U, U, N, 1, "parameter", Previous),
                  1, Init, true, 400, false, "parameter", "compression");
            var stream = Offline.Scenario("refusal", audio: true);
            var rejected = Inspect(stream, "SSE refusal then audio", R, R, P, 2, "unsupported_video", null);
            Trace(rejected, 1, Init, true, 200, false, "unsupported_video", "video_read", "error");
            Trace(rejected, 2, Audio, true, 200, true);
            Check.That(Json.Str(rejected, "videoError") == "unsupported_video" && stream.Summary.Contains("video_read"), "audio success retains video refusal");
            rejected = Inspect(Offline.Scenario("http-video-refusal", audio: true), "HTTP refusal then audio", R, R, P, 2, "unsupported_video", null);
            Trace(rejected, 1, Init, true, 400, false, "unsupported_video", "input_video_reference");
            Trace(rejected, 2, Audio, true, 200, true);
        }

        static void FailureStages()
        {
            foreach (var pair in new[] { (401, "auth"), (403, "auth"), (402, "quota"), (429, "rate_limit"),
                                         (503, "server"), (307, "redirect"), (408, "timeout") })
            {
                string name = "http-" + pair.Item1;
                Trace(Inspect(Offline.Scenario(name, audio: true), name, U, U, N, 1, pair.Item2, Previous),
                      1, Init, true, pair.Item1, false, pair.Item2);
            }
            Trace(Inspect(Offline.Scenario("network", audio: true), "connection", U, U, N, 1, "network", Previous), 1, Init, false, null, false, "network");
            Trace(Inspect(Offline.Scenario("timeout", audio: true), "timeout without response", U, U, N, 1, "timeout", Previous), 1, Init, true, null, false, "timeout");
            Trace(Inspect(Offline.Scenario("missing", audio: true), "missing terminal", U, U, N, 1, "missing_terminal", Previous), 1, Init, true, 200, false, "missing_terminal");
            foreach (var item in new[] { ("return-400", 400, "http_error"), ("interrupted", 200, "interrupted") })
            {
                var data = Inspect(Offline.Scenario(item.Item1, audio: true), item.Item1, U, U, N, 2, item.Item3, Previous);
                Trace(data, 1, Init, true, 200, true);
                Trace(data, 2, Return, true, item.Item2, false, item.Item3);
                Check.That(Equals(((Obj)data["evidence"])["pairedCalls"], 0), item.Item1 + " failed return is not confirmed");
            }
            var audio = Inspect(Offline.Scenario("audio-interrupt"), "incomplete audio", P, P, U, 3, "incomplete", null);
            Trace(audio, 1, Init, true, 200, true);
            Trace(audio, 2, Return, true, 200, true);
            Trace(audio, 3, Audio, true, 200, false, "incomplete", sseEvent: "response.incomplete");
            var unsent = Inspect(Offline.Scenario("audio-network"), "audio connection", P, P, U, 3, "network", null);
            Trace(unsent, 3, Audio, false, null, false, "network");
            Check.That(Equals(((Obj)unsent["evidence"])["standaloneSent"], false), "failed connection is not an upload");
        }

        static void StopsAndControls()
        {
            var report = Offline.Scenario("full");
            var full = Inspect(report, "full", P, P, P, 4, "complete", null);
            Trace(full, 1, Init, true, 200, true);
            Trace(full, 2, Return, true, 200, true);
            Trace(full, 3, Return, true, 200, true);
            Trace(full, 4, Audio, true, 200, true);
            Check.That(report.SafeDiagnostic.Contains("模拟"), "copy identifies simulation");
            var receipt = Inspect(Offline.Scenario("receipt"), "receipt", U, U, N, 2, "complete", "not_selected");
            var results = (Obj)receipt["results"];
            Check.That(Equals(((Obj)results["visual"])["score"], 2) && Equals(((Obj)results["spoken"])["score"], 2) &&
                       ((Obj)results["standalone"])["score"] == null, "4/4 without media is not a pass, untested is not zero");
            Inspect(Offline.Scenario("full", audio: false), "opt out", P, P, N, 3, "complete", "not_selected");
            Inspect(Offline.Scenario("full", limit: 3), "budget after video", P, P, N, 3, "budget", "budget");
            Inspect(Offline.Scenario("full", limit: 1), "budget during video", U, U, N, 1, "budget", "budget");
            Inspect(Offline.Scenario("full", token: new CancellationToken(true)), "cancel before attempt", N, N, N, 0, "cancelled", "cancelled");
            using (var cancel = new CancellationTokenSource())
            {
                var cancelled = Offline.Scenario("full", token: cancel.Token, progress: text => {
                    if (text.Contains("独立音频")) cancel.Cancel();
                });
                Inspect(cancelled, "cancel before audio dispatch", P, P, N, 3, "cancelled", "cancelled");
            }
            var local = Offline.Scenario("full", progress: text => {
                if (text.Contains("独立音频")) throw new InvalidOperationException("local-private-fragment");
            });
            Inspect(local, "local error before audio dispatch", P, P, N, 3, "local_error", "local_error");
            CheckNoEcho(local, "local-private-fragment");
        }

        static void CheckNoEcho(Report report, params string[] fragments)
        {
            var outputs = new[] { report.Summary, report.Details, report.Json, report.SafeDiagnostic, Cli.FormatReport(report) };
            Check.That(outputs.All(output => fragments.All(fragment => !output.Contains(fragment))), "no sensitive echo in any report output");
        }

        static void Privacy()
        {
            var report = Offline.Scenario("upstream-echo", audio: true);
            Trace(Inspect(report, "upstream echo", U, U, N, 1, "http_error", Previous), 1, Init, true, 400, false, "http_error");
            var longBody = Offline.Scenario("oversized-error", audio: true);
            Trace(Inspect(longBody, "oversized error", U, U, N, 1, "http_error", Previous), 1, Init, true, 422, false, "http_error");
            var stream = Offline.Scenario("sse-echo", audio: true);
            Trace(Inspect(stream, "SSE echo", U, U, N, 1, "incomplete", Previous), 1, Init, true, 200, false, "incomplete", sseEvent: "response.failed");
            foreach (var output in new[] { report, longBody, stream })
                CheckNoEcho(output, "sk-fake-diagnostic-key", "private-diagnostic.invalid", "PrivateDiagnosticPath",
                            "diagnostic-request-fragment", "diagnostic-account-marker", "diagnostic-call-marker",
                            "diagnostic-overflow-marker", "data:audio/", "\u001b", "\\u001b");
        }

        internal static void Run()
        {
            FirstRejections();
            FailureStages();
            StopsAndControls();
            Privacy();
        }
    }
}
