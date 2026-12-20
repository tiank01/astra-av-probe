using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using Obj = System.Collections.Generic.Dictionary<string, object>;

[assembly: AssemblyVersion("0.2.2.0")]
[assembly: AssemblyFileVersion("0.2.2.0")]
[assembly: AssemblyInformationalVersion(AstraProbe.Probe.Version)]
[assembly: System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.8")]
[assembly: AssemblyProduct("Astra 原生音视频 API 线路检测器")]
[assembly: AssemblyCopyright("Astra Probe contributors")]

namespace AstraProbe
{
    public static class Json
    {
        static JavaScriptSerializer Serializer() => new JavaScriptSerializer {
            MaxJsonLength = 32 * 1024 * 1024, RecursionLimit = 48
        };

        public static string Stringify(object value) => Serializer().Serialize(value);
        public static Obj Parse(string text)
        {
            try
            {
                var value = Serializer().DeserializeObject(text) as Obj;
                if (value != null) return value;
            }
            catch (Exception) { /* Never include untrusted content in an exception. */ }
            throw new ProbeException("malformed");
        }

        public static object Get(Obj map, string field) =>
            map != null && map.TryGetValue(field, out var value) ? value : null;
        public static string Str(Obj map, string field) => Get(map, field) as string;
        public static object[] Array(Obj map, string field) => Get(map, field) as object[];

        // Indent serialized output without modifying escaped characters in strings.
        internal static string Pretty(object value)
        {
            var text = Stringify(value);
            var result = new StringBuilder();
            int depth = 0;
            bool quoted = false;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (quoted && c == '\\') { result.Append(c).Append(text[++i]); continue; }
                if (c == '"') quoted = !quoted;
                if (!quoted && ((c == '[' && text[i + 1] == ']') || (c == '{' && text[i + 1] == '}')))
                { result.Append(c).Append(text[++i]); continue; }
                if (!quoted && (c == '}' || c == ']')) result.AppendLine().Append(' ', --depth * 2);
                result.Append(c);
                if (quoted) continue;
                if (c == ':') result.Append(' ');
                if (c == '{' || c == '[') depth++;
                if (c == '{' || c == '[' || c == ',') result.AppendLine().Append(' ', depth * 2);
            }
            return result.ToString();
        }
    }

    public sealed class ProbeException : Exception
    {
        public readonly string Code;
        internal readonly string Field, SseEvent, Feature;
        public ProbeException(string code) : this(code, null, null) { }
        internal ProbeException(string code, string field, string sseEvent, string feature = null) : base(Describe(code))
        {
            Code = code; Field = field; SseEvent = sseEvent; Feature = feature;
        }

        public static string Describe(string code)
        {
            switch (code)
            {
                case "complete": return "已完成";
                case "cancelled": return "已取消，未再发送新请求。";
                case "budget": return "已到请求上限，未完成的项目需重新确认后再测。";
                case "invalid_url": return "请填写 HTTPS 接口地址，移除密钥、用户信息、查询参数和片段。";
                case "model": return "请填写有效模型 ID，不要填入网址、路径或密钥。";
                case "key": return "请重新输入临时 API Key（至少 6 个字符，无空格或换行）。每次检测需单独确认。";
                case "limit": return "本次总请求上限须为 1 至 12 的整数。";
                case "media": return "本地声画生成或解码失败。请重新完整解压，检查 assets 中的数字录音。";
                case "self_test": return "离线协议或评分自检异常。请核实下载来源和完整性后重试。";
                case "auth": return "鉴权或访问权限不足，请核对临时密钥和模型权限。";
                case "model_access": return "模型不可用或无权访问。请核对模型 ID 和令牌可用分组。";
                case "route": return "接口路由不可用。请核对服务商提供的 Responses 完整路径。";
                case "parameter": return "请求字段或取值不符合要求。请核对服务商的 Responses 参数和允许值。";
                case "quota": return "上游提示额度不足，请检查账户额度。";
                case "rate_limit": return "上游限流。请稍后重新确认检测。";
                case "server": return "上游服务异常，本次无法验证线路。请查看服务状态。";
                case "timeout": return "请求超时，请检查线路后重试。";
                case "unsupported_video": return "上游明确拒绝本次客户端视频请求组合。请核对该线路的原生视频工具支持情况。";
                case "unsupported_audio": return "上游明确拒绝本次独立音频输入组合。请核对该线路的音频输入支持情况。";
                case "redirect": return "接口请求重定向，已阻止。请核实最终 HTTPS 地址。";
                case "http_error": return "接口拒绝请求，具体原因未知。请核对 Responses 地址、模型 ID 和令牌可用分组。";
                case "network": return "网络或证书异常，请核实连接和接口地址。";
                case "interrupted": return "响应流中断，未确认本轮结果。请检查连接和代理超时设置。";
                case "missing_terminal": return "响应流缺少完整结束事件。请检查线路是否完整转发 Responses 事件。";
                case "malformed": return "未收到有效的 Responses 事件，请检查接口协议。";
                case "incomplete": return "上游未正常完成本轮响应。请核对服务状态和响应限制。";
                case "invalid_call": return "视频调用的标识、参数、范围或顺序不符。";
                case "pairing": return "原生调用与回传结果未能一一配对。";
                case "oversized": return "请求或响应超过本地安全上限，已停止。";
                default: return "本地检测异常，已停止。请检查程序完整性。";
            }
        }
    }

    public sealed class Settings
    {
        public readonly Uri Endpoint;
        public readonly string Model;
        public readonly int Limit;
        public readonly bool Audio;
        string key;
        internal Settings(Uri endpoint, string model, string secret, int limit, bool audio)
        {
            Endpoint = endpoint; Model = model; key = secret; Limit = limit; Audio = audio;
        }
        // Settings cannot be reused for a second, unconfirmed run.
        internal string TakeKey() => Interlocked.Exchange(ref key, null) ?? throw new ProbeException("key");
    }

    public sealed class MediaProof
    {
        public bool Metadata;
        public int FrameCount;
        public bool[] Frames = new bool[2], Sound = new bool[2];
        public List<double[]> AudioRanges = new List<double[]>();
    }
}
