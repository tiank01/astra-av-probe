using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using Obj = System.Collections.Generic.Dictionary<string, object>;

namespace AstraProbe
{
    public static class Probe
    {
        public const string Version = "0.2.1";
        public const string DefaultModel = "gpt-6.3-astra";

        // An ID routes the request; an alias is not evidence about the backend model.
        // Responses video_read support: https://developers.openai.com/api/docs/guides/tools-video-understanding
        internal static string ModelHint(string model)
        {
            string id = (model ?? "").Trim();
            if (id == "" || string.Equals(id, DefaultModel, StringComparison.OrdinalIgnoreCase))
                return "Responses 原生视频目前仅支持 GPT-6.3 Astra。";
            if (string.Equals(id, "gpt-6.2-sol", StringComparison.OrdinalIgnoreCase))
                return "GPT-6.2 Sol 不支持原生音视频，请改用 GPT-6.3 Astra。";
            return "若使用线路别名，请确认它映射到 GPT-6.3 Astra。";
        }

        public static Settings Configure(string rawUrl, string model, string key, int limit, bool audio)
        {
            var url = Wire.Endpoint((rawUrl ?? "").Trim());
            model = (model ?? "").Trim();
            if (limit < 1 || limit > 12) throw new ProbeException("limit");
            if (string.IsNullOrEmpty(key) || key.Length < 6 || key.Length > 4096 || key.Any(c => c < 33 || c > 126))
                throw new ProbeException("key");
            if (!Regex.IsMatch(model, @"\A[A-Za-z0-9][A-Za-z0-9._-]{0,63}(/[A-Za-z0-9][A-Za-z0-9._-]{0,63})?\z") ||
                Regex.IsMatch(model, @"(?i)(^|/)(sk-|gh[pousr]_|github_pat_|bearer|api[_-]?key)") ||
                model.IndexOf(key, StringComparison.OrdinalIgnoreCase) >= 0) throw new ProbeException("model");
            if (url.AbsoluteUri.IndexOf(key, StringComparison.OrdinalIgnoreCase) >= 0)
                throw new ProbeException("invalid_url");
            return new Settings(url, model, key, limit, audio);
        }

        public static string SelfTest() => Offline.Verify();

        public static Report Run(Settings settings, CancellationToken token, Action<string> progress)
        {
            string key = settings.TakeKey();
            try
            {
                var run = new Detection(settings, false, token, progress);
                return run.Execute(sample => (body, dispatched, written, observed) =>
                    Wire.Send(settings.Endpoint, key, body, token, dispatched, written, observed));
            }
            finally { key = null; }
        }
    }

    internal delegate Obj Exchange(Obj body, Action dispatched, Action written, Action<int> observed);

    // One object per confirmation. Only Evidence can cross the report boundary.
    internal sealed class Detection
    {
        readonly Settings options;
        readonly CancellationToken token;
        readonly Action<string> progress;
        readonly Evidence log;
        readonly HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
        readonly string videoId = "clip_" + Guid.NewGuid().ToString("N");
        Exchange send;
        bool audioStage;

        internal Detection(Settings options, bool simulated, CancellationToken token, Action<string> progress)
        {
            this.options = options; this.token = token; this.progress = progress;
            log = new Evidence(options.Model, options.Limit, options.Audio, simulated);
        }

        internal Report Execute(Func<Sample, Exchange> createExchange, Action<Obj> simulateResult = null)
        {
            var clock = Stopwatch.StartNew();
            try
            {
                token.ThrowIfCancellationRequested();
                progress?.Invoke("正在本地生成随机声画…");
                using (var sample = Sample.Create())
                {
                    sample.Verify();
                    send = createExchange(sample);
                    try { Video(sample, log.Simulated ? simulateResult : null); }
                    catch (ProbeException e) when (e.Code == "unsupported_video")
                    {
                        // Only a specific rejection lets us move to the *separate*,
                        // pre-authorized audio item. Don't retry general failures.
                        log.VideoError = e.Code;
                    }
                    if (options.Audio)
                    {
                        audioStage = true;
                        Guard();
                        Audio(sample);
                    }
                }
            }
            catch (OperationCanceledException) { Stop("cancelled"); }
            catch (ProbeException e) { Stop(e.Code); }
            catch (Exception) { Stop("local_error"); }
            finally { send = null; }
            log.ElapsedMs = clock.ElapsedMilliseconds;
            return new Report(log);
        }

        void Stop(string code)
        {
            // Protocol validation can fail *after* the terminal event, for example
            // when a returned tool call belongs to another clip. Keep both facts.
            var last = log.Traces.LastOrDefault();
            if (last != null && last.Completed && (code == "invalid_call" || code == "pairing" || code == "malformed") &&
                (last.Stage == "standalone_audio") == audioStage) last.Fail(code);
            if (audioStage) log.AudioError = code;
            else log.VideoError = code;
        }

        void Guard()
        {
            token.ThrowIfCancellationRequested();
            if (log.Requests >= options.Limit) throw new ProbeException("budget");
        }

        Obj Request(Obj request)
        {
            Guard();
            progress?.Invoke((audioStage ? "独立音频" : "视频声画") + "  ·  请求 " +
                             (log.Requests + 1) + " / " + options.Limit);
            Guard();
            RequestTrace trace = null;
            void Dispatch() {
                Guard();
                if (trace != null) throw new ProbeException("pairing");
                trace = new RequestTrace(log.Requests + 1, audioStage ? "standalone_audio" :
                    log.VideoRequests == 0 ? "video_initial" : "tool_output");
                log.Traces.Add(trace);
                if (audioStage) log.AudioAttempted = true;
                else log.VideoRequests++;
            }
            void Written() {
                if (trace == null || trace.BodyWritten) throw new ProbeException("pairing");
                trace.BodyWritten = true;
                log.BodiesWritten++;
                if (audioStage) log.AudioSent = true;
            }
            void Observed(int status) {
                if (trace == null || trace.HttpStatus.HasValue) throw new ProbeException("pairing");
                trace.HttpStatus = status;
            }
            try
            {
                var response = send(request, Dispatch, Written, Observed);
                if (trace == null || !trace.BodyWritten || Json.Array(response, "output") == null)
                    throw new ProbeException("malformed");
                log.RecordUsage(Json.Get(response, "usage") as Obj);
                trace.Completed = true;
                return response;
            }
            catch (ProbeException ex)
            {
                // An unrelated feature in a rejection must not enable the next paid request.
                bool outputRefusal = ex.Feature == "video_read_call_output" || ex.Feature == "video_metadata_call_output";
                bool mismatch = ex.Code == (audioStage ? "unsupported_video" : "unsupported_audio") ||
                    (outputRefusal && !Json.Array(request, "input").OfType<Obj>().Any(x => Json.Str(x, "type") == ex.Feature));
                string code = mismatch ? "http_error" : ex.Code;
                trace?.Fail(code, mismatch ? null : ex.Field, ex.SseEvent);
                if (mismatch) throw new ProbeException(code);
                throw;
            }
            catch (OperationCanceledException) { trace?.Fail("cancelled"); throw; }
            catch (Exception) { trace?.Fail("local_error"); throw; }
        }

        Obj Body(object[] input) => new Obj {
            ["model"] = options.Model, ["store"] = false, ["stream"] = true, ["input"] = input,
            ["instructions"] = "Analyze only the supplied synthetic sample. Answer with exactly the requested JSON."
        };

        static Obj Message(string prompt, Obj media) => new Obj {
            ["role"] = "user", ["type"] = "message", ["content"] = new object[] {
                new Obj { ["type"] = "input_text", ["text"] = prompt }, media
            }
        };

        void Audio(Sample sample)
        {
            var wav = sample.AudioWav();
            if (!Sample.ValidWav(wav)) throw new ProbeException("media");
            const string prompt = "Listen to the two groups of three spoken English digits, in order. " +
                "Keep leading zeros. Return one JSON object with key audio and an array of two three-digit strings.";
            var part = new Obj { ["type"] = "input_audio", ["audio_url"] = "data:audio/wav;base64," + Convert.ToBase64String(wav) };
            var response = Request(Body(new object[] { Message(prompt, part) }));
            var items = Json.Array(response, "output");
            if (items.Any(x => !Ordinary(x as Obj))) throw new ProbeException("invalid_call");
            log.AudioComplete = true;
            log.AudioScore = Score(Answer(items), "audio", sample.Standalone);
        }

        static bool Ordinary(Obj item) => Json.Str(item, "type") == "reasoning" ||
            (Json.Str(item, "type") == "message" && Json.Str(item, "role") == "assistant" &&
             (Json.Str(item, "status") ?? "completed") == "completed");

        // Never echo arbitrary server-supplied input items (file references, calls,
        // extra tools, roles) back into the next request.
        static Obj Replay(Obj item)
        {
            var clean = new Obj();
            if (Json.Str(item, "type") == "reasoning")
            {
                clean["type"] = "reasoning";
                var summary = Json.Array(item, "summary") ?? new object[0];
                clean["summary"] = summary.OfType<Obj>().Where(p => Json.Str(p, "type") == "summary_text")
                    .Select(p => new { type = "summary_text", text = Json.Str(p, "text") ?? "" }).ToArray();
                if (Json.Str(item, "encrypted_content") is string encrypted) clean["encrypted_content"] = encrypted;
            }
            else
            {
                clean["type"] = "message"; clean["role"] = "assistant";
                var content = Json.Array(item, "content") ?? new object[0];
                clean["content"] = content.OfType<Obj>().Where(p => Json.Str(p, "type") == "output_text")
                    .Select(p => new { type = "output_text", text = Json.Str(p, "text") ?? "", annotations = new object[0] }).ToArray();
                if (Json.Str(item, "phase") is string phase && (phase == "commentary" || phase == "final_answer"))
                    clean["phase"] = phase;
            }
            if (Json.Str(item, "id") is string id) clean["id"] = id;
            return clean;
        }

        void Video(Sample sample, Action<Obj> simulateResult)
        {
            string duration = sample.Duration.ToString("0.###", CultureInfo.InvariantCulture);
            string prompt = "Use client video_read for the entire " + duration + " second clip. Request frames " +
                "at 1 fps without cropping AND audio. The two equal halves each show three digits and speak " +
                "three English digits independently. Read both halves. Return only a JSON object with keys " +
                "visual and spoken, each an array of two three-digit strings, chronological order. Keep leading zeros.";
            var history = new List<object> { Message(prompt, new Obj {
                ["type"] = "input_video_reference", ["execution"] = "client", ["video_id"] = videoId
            }) };
            var pending = new List<(Obj Call, Obj Result)>();
            while (true)
            {
                var body = Body(history.ToArray());
                body["tools"] = new[] { new { type = "video_read", execution = "client" } };
                body["include"] = new[] { "reasoning.encrypted_content" };
                var items = Json.Array(Request(body), "output");
                log.DeclarationAccepted = true;

                // Count each *new* result once, only after the next SSE response
                // completed. Locally prepared data and replayed history don't count.
                foreach (var pair in pending)
                {
                    sample.Inspect(pair.Call, pair.Result, log.Media);
                    log.Pairs++;
                    var payload = Json.Get(pair.Result, "output") as Obj;
                    if (payload != null && payload.Count > 0) log.Payloads++;
                }
                pending.Clear();
                var calls = new List<Obj>();
                foreach (var raw in items)
                {
                    var item = raw as Obj;
                    if (Ordinary(item)) { history.Add(Replay(item)); continue; }
                    if (item == null) throw new ProbeException("malformed");
                    var call = Wire.CheckCall(item, videoId);
                    if (!seen.Add(Json.Str(call, "call_id"))) throw new ProbeException("pairing");
                    if (seen.Count > 64) throw new ProbeException("oversized");
                    if (Json.Str(call, "type") == "video_read_call") log.Reads++;
                    else log.MetadataCalls++;
                    calls.Add(call);
                    history.Add(call);
                }
                if (calls.Count == 0)
                {
                    log.VideoComplete = true;
                    var answer = Answer(items);
                    log.VisualScore = Score(answer, "visual", sample.Visual);
                    log.SpokenScore = Score(answer, "spoken", sample.Spoken);
                    return;
                }
                Guard();
                foreach (var call in calls)
                {
                    token.ThrowIfCancellationRequested();
                    var result = sample.Respond(call);
                    simulateResult?.Invoke(result);
                    if (Json.Str(result, "call_id") != Json.Str(call, "call_id") ||
                        Json.Str(result, "type") != Json.Str(call, "type") + "_output" ||
                        Json.Str(result, "execution") != "client") throw new ProbeException("pairing");
                    log.ReplayChars += Json.Stringify(result).Length;
                    if (log.ReplayChars > 18 * 1024 * 1024) throw new ProbeException("oversized");
                    pending.Add((call, result));
                    history.Add(result);
                }
            }
        }

        static Obj Answer(object[] output)
        {
            var last = output.OfType<Obj>().LastOrDefault(x => Json.Str(x, "type") == "message" &&
                (Json.Str(x, "phase") ?? "final_answer") == "final_answer");
            var parts = Json.Array(last, "content");
            if (parts == null) return null;
            var text = string.Concat(parts.OfType<Obj>().Where(x => Json.Str(x, "type") == "output_text")
                .Select(x => Json.Str(x, "text"))).Trim();
            if (text.Length == 0 || text.Length > 2048) return null;
            if (text.StartsWith("```", StringComparison.Ordinal) && text.EndsWith("```", StringComparison.Ordinal) && text.Length >= 6)
            {
                text = text.Substring(3, text.Length - 6).Trim();
                if (text.StartsWith("json", StringComparison.OrdinalIgnoreCase)) text = text.Substring(4).Trim();
            }
            try { return Json.Parse(text); }
            catch (ProbeException) { return null; }
        }

        internal static int? Score(Obj answer, string field, string[] truth)
        {
            var groups = Json.Array(answer, field);
            if (groups == null || groups.Length != 2 || groups.Any(d => !(d is string s) || !Regex.IsMatch(s, @"\A[0-9]{3}\z")))
                return null;
            return (groups[0].Equals(truth[0]) ? 1 : 0) + (groups[1].Equals(truth[1]) ? 1 : 0);
        }
    }
}
