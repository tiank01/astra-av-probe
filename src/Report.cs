using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Obj = System.Collections.Generic.Dictionary<string, object>;

namespace AstraProbe
{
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
        internal int Requests, BodiesWritten, VideoRequests, Pairs, Payloads, Reads, MetadataCalls, Completed;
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
            if (e.VideoError != null && e.AudioError != null) note = ProbeException.Describe(e.VideoError);
            else if (e.VideoComplete && e.Reads == 0) note = p.Metadata ? "只回传了元数据，不能证明读到了声画。" : "请求被接受，但没有原生声画读取。";
            else if (e.VideoComplete && (!p.Frames.All(v => v) || !p.Sound.All(v => v))) note = "两段声画证据不齐，即使答对也不能判为通过。";
            else if (Visual == Fail || Spoken == Fail || Standalone == Fail) note = "答题有误不等于线路不支持该能力。";
            else if (Visual == Unknown || Spoken == Unknown || Standalone == Unknown) note = "缺少完整证据或可评分的回答，不能判定是否支持。";
            var stats = $"请求尝试 {e.Requests}/{e.Limit} · 耗时 {e.ElapsedMs / 1000.0:0.0} 秒 · Token 输入 {Tokens(e.Input)} / 输出 {Tokens(e.Output)}";
            Summary = (e.Simulated ? "【离线模拟，非真实线路】" : "") + StopReason + (note == "" ? "" : "  " + note) + "\n" + stats;
            string intervals = string.Join("、", p.AudioRanges.Select(a => $"{a[0]:0.###}–{a[1]:0.###} s"));
            Details = string.Join("\n", new[] {
                e.Simulated ? "模拟事件 · 不代表真实服务能力" : "Responses SSE · 客户端视频工具独占",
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
                schemaVersion = "1.0", detectorVersion = Probe.Version,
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
                stopReason = code, videoError = e.VideoError, standaloneError = e.AudioError
            });
        }
    }
}
