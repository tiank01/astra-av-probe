using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Obj = System.Collections.Generic.Dictionary<string, object>;

namespace AstraProbe
{
    // Created at dispatch, never for a budget check or a cancelled preparation.
    // HTTP receipt and completion of the Responses stream are independent facts.
    internal sealed class RequestTrace
    {
        internal readonly int Number;
        internal readonly string Stage;
        internal int? HttpStatus;
        internal bool BodyWritten, Completed;
        internal string Category, Field, SseEvent;

        internal RequestTrace(int number, string stage) { Number = number; Stage = stage; }
        internal void Fail(string code, string field = null, string sseEvent = null)
        { Category = code; Field = field; SseEvent = sseEvent; }

        internal object Export() => new {
            request = Number, stage = Stage, bodyWritten = BodyWritten, httpStatus = HttpStatus,
            completed = Completed, category = Category, field = Field, sseEvent = SseEvent
        };

        internal string Location()
        {
            string label = Stage == "video_initial" ? "视频初始请求" :
                Stage == "tool_output" ? "工具结果回传" : "独立音频请求";
            string http = HttpStatus.HasValue ? "HTTP " + HttpStatus : "无 HTTP 状态";
            return $"第 {Number} 次 · {label}（{http}" + (SseEvent == null ? "" : " · SSE " + SseEvent) +
                (Field == null ? "" : " · " + Field) + "）";
        }

        internal string Detail() => Location() + " · " + (BodyWritten ? "已写入正文" : "未确认写入") +
            (Completed ? " · 响应已完整结束" : " · 未确认响应完整结束") + (Category == null ? "" : " · " + Category);
    }

    // Whitelist, not a redacted copy of a request. No URL, credentials, call IDs,
    // responses, prompts, media or ground truth enter this object.
    internal sealed class Evidence
    {
        internal readonly string Model;
        internal readonly int Limit;
        internal readonly bool AudioSelected, Simulated;
        internal readonly MediaProof Media = new MediaProof();
        internal readonly DateTime Started = DateTime.UtcNow;
        internal long ElapsedMs, ReplayChars;
        internal readonly List<RequestTrace> Traces = new List<RequestTrace>();
        internal int Requests => Traces.Count;
        internal int BodiesWritten, VideoRequests, Pairs, Payloads, Reads, MetadataCalls, Completed;
        internal int? VisualScore, SpokenScore, AudioScore;
        internal bool VideoComplete, DeclarationAccepted, AudioAttempted, AudioSent, AudioComplete;
        internal string VideoError, AudioError;
        long? input = 0, output = 0;
        internal long? Input => Completed == Requests && Completed != 0 ? input : null;
        internal long? Output => Completed == Requests && Completed != 0 ? output : null;

        internal Evidence(string model, int limit, bool audio, bool simulated)
        { Model = model; Limit = limit; AudioSelected = audio; Simulated = simulated; }

        static long? Count(object value)
        {
            if (value is int n && n >= 0) return n;
            if (value is long l && l >= 0 && l <= 1000000000000L) return l;
            return null;
        }
        internal void RecordUsage(Obj usage)
        {
            Completed++;
            input += Count(Json.Get(usage, "input_tokens"));
            output += Count(Json.Get(usage, "output_tokens"));
        }
    }

    public sealed class Report
    {
        public string Summary { get; }
        public string Details { get; }
        public string Json { get; }
        public string SafeDiagnostic { get; }
        public string Visual { get; }
        public string Spoken { get; }
        public string Standalone { get; }
        public string StopReason { get; }
        internal const string Pass = "通过", Rejected = "明确不支持", Fail = "测试未通过",
                              Unknown = "证据不足", Untested = "未测试";

        static string Judge(bool started, bool rejected, bool evidence, int? score)
        {
            if (!started) return Untested;
            if (rejected) return Rejected;
            if (!evidence || !score.HasValue) return Unknown;
            return score.Value == 2 ? Pass : Fail;
        }
        static string Mark(bool b) => b ? "已确认" : "未确认";
        static string Segments(bool[] parts) => "前段" + Mark(parts[0]) + " · 后段" + Mark(parts[1]);
        static string Grade(int? n) => n.HasValue ? n + "/2" : "无可评分答案";
        static string Tokens(long? n) => n?.ToString(CultureInfo.InvariantCulture) ?? "未知";

        static string SkipReason(Evidence e)
        {
            if (!e.AudioSelected) return "not_selected";
            if (e.AudioAttempted) return null;
            string stop = e.AudioError ?? e.VideoError;
            if (stop == "cancelled" || stop == "budget") return stop;
            return e.AudioError != null || stop == "local_error" || stop == "media" ? "local_error" : "previous_failure";
        }

        static string SkipText(string reason)
        {
            switch (reason)
            {
                case "not_selected": return "未勾选独立音频。";
                case "cancelled": return "已取消，未发起独立音频请求。";
                case "budget": return "请求上限已用完，未发起独立音频请求。";
                case "previous_failure": return "已勾选独立音频，但视频阶段出错，未发起音频请求。";
                case "local_error": return "本地准备失败，未发起独立音频请求。请检查程序和素材是否完整。";
                default: return null;
            }
        }

        string Outcome(Evidence e, string code, string skip)
        {
            var lines = new List<string>();
            foreach (var t in e.Traces.Where(t => t.Category != null))
            {
                // This detector declares exactly one tool. A rejected field locates
                // the failure, but does not tell us which intermediary caused it.
                bool declaration = t.Stage == "video_initial" && t.Category == "parameter" && t.Field == "tools[0].type";
                lines.Add(t.Location() + "：" + (declaration
                    ? "这条线路未接受 video_read 工具声明。请向服务商确认是否支持客户端视频读取。"
                    : ProbeException.Describe(t.Category)));
            }
            // Cancellation, budget and local failures can occur between requests. Never
            // relabel an already completed response or invent a request for those stops.
            if (code == "complete")
            {
                bool verified = Visual == Pass && Spoken == Pass && (!e.AudioSelected || Standalone == Pass);
                lines.Add(verified ? "这条线路通过了所有已选项目的检测。" : "线路请求已完成，请查看各项检测结果。");
            }
            else if (!e.Traces.Any(t => t.Category == code) && skip != code)
                lines.Add(ProbeException.Describe(code));
            if (skip == "cancelled" && e.Traces.Any(t => t.Category == "cancelled")) lines.Add("未发起独立音频请求。");
            else if (skip != null) lines.Add(SkipText(skip));
            else if (e.VideoError != null && e.AudioComplete) lines.Add("独立音频请求已单独完成。");
            return string.Join("\n", lines);
        }

        internal Report(Evidence e)
        {
            var p = e.Media;
            var totalCalls = e.Reads + e.MetadataCalls;
            bool started = e.VideoRequests != 0, rejected = e.VideoError == "unsupported_video";
            bool paired = e.VideoComplete && e.Reads != 0 && e.Pairs == totalCalls && e.Payloads == totalCalls;
            Visual = Judge(started, rejected, paired && p.FrameCount > 0 && p.Frames.All(v => v), e.VisualScore);
            Spoken = Judge(started, rejected, paired && p.AudioRanges.Count > 0 && p.Sound.All(v => v), e.SpokenScore);
            Standalone = Judge(e.AudioAttempted, e.AudioError == "unsupported_audio", e.AudioSent && e.AudioComplete, e.AudioScore);
            string code = e.AudioError ?? e.VideoError ?? "complete";
            StopReason = ProbeException.Describe(code);
            string note = "";
            if (e.VideoComplete && e.Reads == 0) note = p.Metadata ? "只回传了元数据，不能证明读到了声画。" : "请求被接受，但没有原生声画读取。";
            else if (e.VideoComplete && (!p.Frames.All(v => v) || !p.Sound.All(v => v))) note = "两段声画证据不齐，即使答对也不能判为通过。";
            else if (Visual == Fail || Spoken == Fail || Standalone == Fail) note = "答题有误不等于线路不支持该能力。";
            else if (Visual == Unknown && Spoken == Unknown) note = "证据不足，无法确认这条线路能否传递视频画面和声音。";
            else if (Visual == Unknown || Spoken == Unknown || Standalone == Unknown) note = "回传证据或识别结果不足，无法确认该项线路是否可用。";
            var stats = $"请求尝试 {e.Requests}/{e.Limit} · 耗时 {e.ElapsedMs / 1000.0:0.0} 秒 · Token 输入 {Tokens(e.Input)} / 输出 {Tokens(e.Output)}";
            string skip = SkipReason(e);
            string outcome = (e.Simulated ? "【离线模拟，非真实线路】" : "") + Outcome(e, code, skip);
            Summary = outcome + (note == "" ? "" : "\n" + note) + "\n" + stats;
            string timeline = string.Join("\n", e.Traces.Select(t => t.Detail()));
            // Construct this independently of Details/Json: neither the model alias nor
            // paths, timestamps, token counts or media belong on the clipboard.
            SafeDiagnostic = $"Astra Probe {Probe.Version} · API 线路检测 · 请求尝试 {e.Requests}/{e.Limit}\n" + outcome +
                $"\n视频画面：{Visual}　视频内声音：{Spoken}　独立音频：{Standalone}" +
                (timeline.Length == 0 ? "" : "\n" + timeline);
            string intervals = string.Join("、", p.AudioRanges.Select(a => $"{a[0]:0.###}–{a[1]:0.###} s"));
            Details = string.Join("\n", new[] {
                e.Simulated ? "模拟事件 · 不代表真实线路结果" : "API 线路检测 · Responses SSE · 客户端视频工具独占",
                timeline.Length == 0 ? "未发起请求" : timeline,
                $"请求正文写入 {e.BodiesWritten} 次 · 完整响应 {e.Completed} 次 · 视频终态{Mark(e.VideoComplete)}",
                $"工具声明{Mark(e.DeclarationAccepted)} · 元数据{Mark(p.Metadata)} · 原生读取 {e.Reads} 次",
                $"调用配对 {e.Pairs}/{totalCalls} · 非空结果 {e.Payloads}/{totalCalls}",
                $"画面 {p.FrameCount} 帧 · {Segments(p.Frames)} · {Grade(e.VisualScore)}",
                $"视频内声音 · {Segments(p.Sound)} · {Grade(e.SpokenScore)}",
                "音轨回传区间：" + (intervals == "" ? "无" : intervals),
                $"独立音频 · {(e.AudioSent ? "已写入正文" : e.AudioAttempted ? "未确认写入" : "未发起")} · 终态{Mark(e.AudioComplete)} · {Grade(e.AudioScore)}",
                stats, $"模型 {e.Model} · {e.Started.ToLocalTime():yyyy-MM-dd HH:mm:ss}"
            });
            Json = AstraProbe.Json.Pretty(new {
                schemaVersion = "1.1", detectorVersion = Probe.Version, scope = "api-route",
                testedAt = e.Started.ToString("o", CultureInfo.InvariantCulture), model = e.Model,
                mode = e.Simulated ? "offline-simulation" : "live", transport = "responses-https-sse",
                videoMode = "client-exclusive", standaloneSelected = e.AudioSelected,
                results = new {
                    visual = new { status = Visual, score = e.VisualScore },
                    spoken = new { status = Spoken, score = e.SpokenScore },
                    standalone = new { status = Standalone, score = e.AudioScore }
                },
                evidence = new {
                    bodiesWritten = e.BodiesWritten, completedResponses = e.Completed, videoRequests = e.VideoRequests,
                    declarationAccepted = e.DeclarationAccepted, videoComplete = e.VideoComplete,
                    metadataCalls = e.MetadataCalls, metadataReturned = p.Metadata, readCalls = e.Reads,
                    pairedCalls = e.Pairs, nonemptyResults = e.Payloads, frameCount = p.FrameCount, frameSegments = p.Frames,
                    audioSegments = p.Sound, audioRangesSeconds = p.AudioRanges,
                    standaloneAttempted = e.AudioAttempted, standaloneSent = e.AudioSent, standaloneComplete = e.AudioComplete
                },
                requests = e.Requests, requestLimit = e.Limit, elapsedMs = e.ElapsedMs,
                usage = new { inputTokens = e.Input, outputTokens = e.Output },
                stopReason = code, videoError = e.VideoError, standaloneError = e.AudioError,
                diagnostics = e.Traces.Select(t => t.Export()).ToArray(), standaloneSkipReason = skip
            });
        }
    }
}
