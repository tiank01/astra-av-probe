using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Obj = System.Collections.Generic.Dictionary<string, object>;

namespace AstraProbe
{
    // One stateless POST. The caller owns the request budget and all replay state.
    public static class Wire
    {
        const int TimeoutMs = 90000;
        const int MaxRequestBytes = 20 * 1024 * 1024;
        const int MaxStreamChars = 8 * 1024 * 1024;
        static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);

        public static Uri Endpoint(string raw)
        {
            string value = (raw ?? "").Trim();
            // No userinfo, escapes, query, fragment, ambiguous delimiters or key in the URL.
            if (value.Length > 2048 || !Regex.IsMatch(value, @"\Ahttps://[a-zA-Z0-9.\-:\[\]]+(?:/[a-zA-Z0-9._~/\-]*)?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
                || Regex.IsMatch(value.Substring(8), @"//|/\.{1,2}(?:/|$)|(?:^|[./])(?:sk-|api[_-]?key(?:[./_-]|$)|bearer[./_-]|token/|ghp_|github_pat_)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
                || !Uri.TryCreate(value, UriKind.Absolute, out Uri uri) || uri.Scheme != Uri.UriSchemeHttps
                || string.IsNullOrEmpty(uri.Host) || uri.Port <= 0 || uri.UserInfo.Length != 0)
                throw new ProbeException("invalid_url");
            string path = uri.AbsolutePath.TrimEnd('/');
            if (path.Length == 0) path = "/v1";
            if (!path.EndsWith("/responses", StringComparison.OrdinalIgnoreCase)) path += "/responses";
            return new Uri(uri.GetLeftPart(UriPartial.Authority) + path);
        }

        public static Obj Send(Uri endpoint, string key, Obj body, CancellationToken token) =>
            Send(endpoint, key, body, token, () => { });

        public static Obj Send(Uri endpoint, string key, Obj body, CancellationToken token, Action dispatched, Action written = null, Action<int> observed = null)
        {
            token.ThrowIfCancellationRequested();
            if (endpoint == null || !endpoint.IsAbsoluteUri || Endpoint(endpoint.OriginalString) != endpoint
                || (key != null && key.Length >= 6 && endpoint.AbsoluteUri.IndexOf(key, StringComparison.OrdinalIgnoreCase) >= 0))
                throw new ProbeException("invalid_url");
            if (string.IsNullOrEmpty(key) || !Regex.IsMatch(key, @"\A[!-~]{1,8192}\z")) throw new ProbeException("auth");

            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                deadline.CancelAfter(TimeoutMs);
                try
                {
                    string json;
                    try { json = Json.Stringify(body); }
                    catch (InvalidOperationException) { throw new ProbeException("oversized"); }
                    if (Utf8.GetByteCount(json) > MaxRequestBytes) throw new ProbeException("oversized");
                    byte[] bytes = Utf8.GetBytes(json);
                    var request = WebRequest.CreateHttp(endpoint);
                    request.Method = "POST";
                    request.ContentType = "application/json; charset=utf-8";
                    request.Accept = "text/event-stream";
                    request.AllowAutoRedirect = false;
                    request.AllowWriteStreamBuffering = false;
                    request.UseDefaultCredentials = false;
                    request.KeepAlive = false;
                    request.Timeout = request.ReadWriteTimeout = TimeoutMs;
                    request.ContentLength = bytes.Length;
                    request.Headers[HttpRequestHeader.Authorization] = "Bearer " + key;
                    using (deadline.Token.Register(request.Abort))
                    {
                        deadline.Token.ThrowIfCancellationRequested();
                        dispatched();
                        HttpWebResponse response;
                        try
                        {
                            // A gateway can reject the headers before accepting any body bytes.
                            using (var stream = request.GetRequestStream()) stream.Write(bytes, 0, bytes.Length);
                            written?.Invoke();
                            response = (HttpWebResponse)request.GetResponse();
                        }
                        catch (WebException ex) when (ex.Response is HttpWebResponse)
                        {
                            response = (HttpWebResponse)ex.Response;
                        }
                        using (response)
                        {
                            int status = (int)response.StatusCode;
                            observed?.Invoke(status);
                            if (status < 200 || status >= 300)
                            {
                                Obj detail = null;
                                if (status == 400 || status == 403 || status == 404 || status == 422 || status == 429)
                                    detail = ReadError(response.GetResponseStream());
                                throw Rejection(status, detail);
                            }
                            if (!string.Equals((response.ContentType ?? "").Split(';')[0].Trim(), "text/event-stream", StringComparison.OrdinalIgnoreCase))
                                throw new ProbeException("malformed");
                            return Parse(response.GetResponseStream(), deadline.Token);
                        }
                    }
                }
                catch (Exception ex)
                {
                    token.ThrowIfCancellationRequested();
                    if (deadline.IsCancellationRequested || (ex is WebException web && web.Status == WebExceptionStatus.Timeout))
                        throw new ProbeException("timeout");
                    if (ex is ProbeException || ex is OperationCanceledException) throw;
                    // Never expose the original exception, headers, URL or server-supplied text.
                    throw new ProbeException("network");
                }
            }
        }

        // Read one extra byte to distinguish exact EOF from a valid-looking truncated prefix.
        internal static Obj ReadError(Stream stream)
        {
            if (stream == null) return null;
            try
            {
                var buffer = new byte[32768 + 1];
                int count = 0;
                while (count < buffer.Length)
                {
                    int read = stream.Read(buffer, count, buffer.Length - count);
                    if (read == 0) break;
                    count += read;
                }
                if (count == 0 || count == buffer.Length) return null;
                var body = Json.Parse(Utf8.GetString(buffer, 0, count).TrimStart('\ufeff'));
                return Json.Get(body, "error") as Obj;
            }
            catch (Exception) { return null; }
        }

        static readonly string[] Features = { "video_read", "input_video_reference", "video_read_call_output", "video_metadata_call_output", "input_audio" };
        static readonly string[] Parameters = { "model", "tools", "tools[0].type", "type", "input", "input[0].type", "input[0].content[0].type", "input[0].content[1].type",
            "format", "compression", "fps", "frames.fps", "frames", "modalities", "input_audio.format", "video_read.compression", "stream", "store" };
        static readonly string[] ErrorEvents = { "error", "response.failed", "response.incomplete", "response.cancelled" };

        // Return the local constant, never an arbitrary upstream path, index or event name.
        static string Known(string[] names, string value) => Array.Find(names, name => name == value);

        internal static ProbeException Rejection(int status, Obj error, string sseEvent = null)
        {
            string Read(string key, int limit = 128)
            {
                string value = Json.Str(error, key);
                return value != null && value.Length <= limit ? value.ToLowerInvariant() : "";
            }
            string code = Read("code"), type = Read("type"), param = Read("param"), message = Read("message", 4096).Trim();
            bool Is(params string[] codes) => Array.IndexOf(codes, code) >= 0 || Array.IndexOf(codes, type) >= 0;
            string field = Known(Features, param) ?? Known(Parameters, param);
            string evt = status == 0 ? Known(ErrorEvents, sseEvent) : null;
            ProbeException Result(string category) => new ProbeException(category, field, evt);

            if (status >= 300 && status < 400) return Result("redirect");
            if (status == 401) return Result("auth");
            if (status == 402) return Result("quota");
            if (status == 408 || status == 504) return Result("timeout");
            if (status >= 500) return Result("server");
            if (Is("insufficient_quota", "quota_exceeded", "billing_hard_limit", "billing_hard_limit_reached")
                || message.Contains("exceeded your current quota") || message.Contains("insufficient quota") || message.Contains("额度不足")) return Result("quota");
            if (status == 429 || Is("rate_limit", "rate_limit_exceeded", "rate_limit_error")) return Result("rate_limit");
            if (Is("invalid_api_key", "authentication_error")) return Result("auth");
            if (Is("model_not_found", "model_not_allowed", "model_access_denied", "model_not_available", "invalid_model", "unsupported_model")
                || Regex.IsMatch(message, @"\A(?:the )?model (?:not found|does not exist|access denied)\.?\z")) return Result("model_access");
            if (status == 403 || Is("permission_denied", "permission_error")) return Result("auth");
            if (Is("route_not_found", "endpoint_not_found", "invalid_endpoint", "unknown_endpoint", "invalid_url")
                || Regex.IsMatch(message, @"\A(?:(?:route|endpoint) not found|unknown endpoint|invalid url)\.?\z")) return Result("route");
            if (Is("server_error", "internal_server_error")) return Result("server");
            if (Is("timeout", "request_timeout")) return Result("timeout");
            if (status != 0 && status != 400 && status != 422) return Result("http_error");

            // A media refusal can trigger another paid request. Require a complete, unambiguous
            // statement, not an example, a child field, a conditional or an allowed-values list.
            string feature = null;
            foreach (string name in Features)
            {
                string token = "(?<quote>['\"`]?)" + name + @"\k<quote>";
                const string prefix = @"(?:(?:unsupported|unknown|unrecognized|this model does not support)(?: (?:tool|type|parameter|input))?(?:[:：] *| +)|不支持[:：]? *)";
                const string suffix = @" (?:is )?(?:not supported|unsupported|not allowed)(?: by this model)?";
                if (Regex.IsMatch(message, @"\A(?:" + token + suffix + "|" + prefix + token + @")[.。]?\z"))
                    feature = name;
            }
            // Keep the original terminal audio SSE form. Unsupported values never suffice
            // to reject video or authorize another request.
            if (Json.Get(error, "message") == null && (Is("unsupported_parameter", "unsupported_tool", "unsupported_type") ||
                (status == 0 && param == "input_audio" && Is("unsupported_value"))))
                feature = Known(Features, param);
            if (feature != null && (Json.Get(error, "param") == null || field == feature || field == "type" ||
                (field == "tools[0].type" && feature == "video_read") ||
                (field == "input[0].content[1].type" && (feature == "input_audio" || feature == "input_video_reference"))))
            {
                return new ProbeException(feature == "input_audio" ? "unsupported_audio" : "unsupported_video", field ?? feature, evt, feature);
            }
            const string option = @"(?:(?:video_read|input_audio|frames)\.)?(?:compression|fps|format)";
            if (field != null || Is("invalid_parameter", "invalid_value", "invalid_type", "unsupported_value", "unsupported_parameter", "unknown_parameter", "missing_required_parameter", "unsupported_type", "invalid_enum_value")
                || Regex.IsMatch(message, @"\b(?:supported values|allowed values|invalid value|invalid parameter|unsupported type)\b")
                || Regex.IsMatch(message, @"\b(?:invalid|unsupported|missing|requires) " + option + @"\b")
                || Regex.IsMatch(message, @"\b" + option + @" (?:is invalid|is not supported|must be|out of range)\b")
                || Regex.IsMatch(message, @"\A(?:video_read|input_audio) is not supported with \b"))
                return Result("parameter");
            return Result(status == 0 ? "incomplete" : "http_error");
        }

        // The original coarse API recognized explicit enum exclusions. Live requests use
        // Rejection instead: an invalid value alone must not authorize an audio follow-up.
        public static string Failure(int status, Obj error)
        {
            string code = Rejection(status, error).Code;
            if (code != "parameter") return code;
            string message = Json.Str(error, "message") ?? "";
            if (message.Length <= 4096 && (status == 400 || status == 422 || status == 0))
                foreach (string name in Features)
                {
                    string prefix = "Invalid value: " + name + ". Supported values are ";
                    if (message.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && message.IndexOf(name, prefix.Length, StringComparison.OrdinalIgnoreCase) < 0)
                        return name == "input_audio" ? "unsupported_audio" : "unsupported_video";
                }
            return status == 0 ? "incomplete" : "http_error";
        }

        // Limit the entire stream, including comments and a single unterminated line.
        static IEnumerable<string> Lines(StreamReader reader, CancellationToken token)
        {
            var line = new StringBuilder();
            bool cr = false;
            for (int n = 0; ; n++)
            {
                if ((n & 1023) == 0) token.ThrowIfCancellationRequested();
                int ch = reader.Read();
                if (ch < 0) break;
                if (n >= MaxStreamChars) throw new ProbeException("oversized");
                if (n == 0 && ch == 0xfeff) continue;
                if (ch == '\r' || (ch == '\n' && !cr))
                {
                    yield return line.ToString();
                    line.Clear();
                }
                else if (ch != '\n') line.Append((char)ch);
                cr = ch == '\r';
            }
            if (line.Length > 0) yield return line.ToString();
            yield return "";
        }

        public static Obj Parse(Stream stream, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                using (var reader = new StreamReader(stream, Utf8, false, 4096, true))
                {
                    var data = new StringBuilder();
                    var done = new Dictionary<int, Obj>();
                    string name = null, responseId = null;
                    Obj terminal = null;
                    foreach (string line in Lines(reader, token))
                    {
                        if (line.StartsWith("data:", StringComparison.Ordinal))
                        {
                            if (data.Length != 0) data.Append('\n');
                            data.Append(line.Substring(5).TrimStart(' '));
                        }
                        else if (line.StartsWith("event:", StringComparison.Ordinal)) name = line.Substring(6).Trim();
                        else if (line.Length == 0)
                        {
                            token.ThrowIfCancellationRequested();
                            string eventName = name;
                            name = null;
                            if (data.Length == 0) continue;
                            string raw = data.ToString();
                            data.Clear();
                            if (raw.Trim() == "[DONE]") break;
                            if (terminal != null) throw new ProbeException("malformed");
                            Obj evt = Json.Parse(raw);
                            string type = Json.Str(evt, "type");
                            if (string.IsNullOrEmpty(type) || (!string.IsNullOrEmpty(eventName) && eventName != "message" && eventName != type))
                                throw new ProbeException("malformed");
                            Obj response = Json.Get(evt, "response") as Obj;
                            string id = response == null ? null : Json.Str(response, "id");
                            if (id != null && responseId != null && id != responseId) throw new ProbeException("malformed");
                            if (id != null) responseId = id;
                            switch (type)
                            {
                                case "response.failed":
                                case "error":
                                    var source = response ?? evt;
                                    throw Rejection(0, Json.Get(source, "error") as Obj ?? source, type);
                                case "response.cancelled":
                                case "response.incomplete": throw Rejection(0, null, type);
                                case "response.output_item.done":
                                    if (!(Json.Get(evt, "output_index") is int index) || index < 0 || done.ContainsKey(index)
                                        || !(Json.Get(evt, "item") is Obj item)) throw new ProbeException("malformed");
                                    done.Add(index, item);
                                    break;
                                case "response.completed":
                                    ValidateFinal(response, done);
                                    terminal = response;
                                    break;
                            }
                        }
                    }
                    token.ThrowIfCancellationRequested();
                    return terminal ?? throw new ProbeException("missing_terminal");
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (ProbeException) { throw; }
            catch (IOException) { token.ThrowIfCancellationRequested(); throw new ProbeException("interrupted"); }
            catch (WebException ex) { token.ThrowIfCancellationRequested(); throw new ProbeException(ex.Status == WebExceptionStatus.Timeout ? "timeout" : "interrupted"); }
            catch (Exception) { throw new ProbeException("malformed"); }
        }

        static void ValidateFinal(Obj response, Dictionary<int, Obj> done)
        {
            if (response == null || Json.Get(response, "error") != null || Json.Get(response, "incomplete_details") != null ||
                Json.Str(response, "status") != "completed")
                throw new ProbeException("incomplete");
            var output = Json.Array(response, "output") ?? throw new ProbeException("malformed");
            foreach (var entry in done)
                if (entry.Key >= output.Length || !Same(entry.Value, output[entry.Key])) throw new ProbeException("malformed");
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (object value in output)
            {
                if (!(value is Obj item) || string.IsNullOrEmpty(Json.Str(item, "type"))) throw new ProbeException("malformed");
                string type = Json.Str(item, "type");
                if (type == "video_read_call" || type == "video_metadata_call")
                {
                    if (!seen.Add(Json.Str(item, "call_id"))) throw new ProbeException("invalid_call");
                }
                if (type == "reasoning" && Json.Get(item, "status") == null) continue;
                if (item.ContainsKey("status") && Json.Str(item, "status") != "completed") throw new ProbeException("incomplete");
            }
        }

        // JSON object order does not matter; output-item order and nested arrays do.
        static bool Same(object a, object b)
        {
            if (a is Obj x && b is Obj y)
            {
                // Some gateways omit optional reasoning.status in one copy but emit null in the other.
                if (Json.Str(x, "type") == "reasoning" && Json.Str(y, "type") == "reasoning")
                {
                    if (Json.Get(x, "status") == null) x = new Obj(x) { ["status"] = "completed" };
                    if (Json.Get(y, "status") == null) y = new Obj(y) { ["status"] = "completed" };
                }
                if (x.Count != y.Count) return false;
                foreach (var pair in x)
                    if (!y.TryGetValue(pair.Key, out object other) || !Same(pair.Value, other)) return false;
                return true;
            }
            if (a is IList left && b is IList right)
            {
                if (left.Count != right.Count) return false;
                for (int i = 0; i < left.Count; i++) if (!Same(left[i], right[i])) return false;
                return true;
            }
            if ((a is int || a is long || a is decimal) && (b is int || b is long || b is decimal))
                return Convert.ToDecimal(a, CultureInfo.InvariantCulture) == Convert.ToDecimal(b, CultureInfo.InvariantCulture);
            return Equals(a, b);
        }

        static bool SafeId(string value) => value != null && Regex.IsMatch(value, @"\A[a-zA-Z0-9_-]{1,128}\z");

        static double Number(Obj item, string field)
        {
            object value = Json.Get(item, field);
            if (!(value is int || value is long || value is decimal || value is double || value is float)) throw new ProbeException("invalid_call");
            double n = Convert.ToDouble(value, CultureInfo.InvariantCulture);
            if (double.IsNaN(n) || double.IsInfinity(n)) throw new ProbeException("invalid_call");
            return n;
        }

        static Obj Geometry(Obj input, bool crop)
        {
            var clean = new Obj();
            foreach (string key in crop ? new[] { "x", "y", "width", "height" } : new[] { "width", "height" })
            {
                double n = Number(input, key);
                if (Math.Truncate(n) != n || n > int.MaxValue || n < (key == "x" || key == "y" ? 0 : 1)) throw new ProbeException("invalid_call");
                clean[key] = (int)n;
            }
            return clean;
        }

        // Rebuild rather than echo arbitrary fields from the upstream response.
        public static Obj CheckCall(Obj item, string videoId)
        {
            if (item == null) throw new ProbeException("invalid_call");
            string type = Json.Str(item, "type"), callId = Json.Str(item, "call_id");
            if ((type != "video_read_call" && type != "video_metadata_call") || !SafeId(callId) || callId.Length > 64
                || !SafeId(videoId) || Json.Str(item, "video_id") != videoId || Json.Get(item, "file_id") != null
                || Json.Str(item, "execution") != "client" || (item.ContainsKey("status") && Json.Str(item, "status") != "completed"))
                throw new ProbeException("invalid_call");
            var clean = new Obj { ["type"] = type, ["execution"] = "client", ["call_id"] = callId, ["video_id"] = videoId };
            if (Json.Get(item, "id") != null)
            {
                if (!SafeId(Json.Str(item, "id"))) throw new ProbeException("invalid_call");
                clean["id"] = item["id"];
            }
            if (type == "video_metadata_call") return clean;
            double start = Number(item, "start_seconds"), end = Number(item, "end_seconds");
            var modes = Json.Array(item, "modalities");
            if (start < 0 || end <= start || modes == null || modes.Length < 1 || modes.Length > 2) throw new ProbeException("invalid_call");
            var selected = new HashSet<string>(StringComparer.Ordinal);
            foreach (var mode in modes)
                if (!(mode is string name) || (name != "audio" && name != "frames") || !selected.Add(name)) throw new ProbeException("invalid_call");
            clean["status"] = "completed";
            clean["start_seconds"] = item["start_seconds"];
            clean["end_seconds"] = item["end_seconds"];
            clean["modalities"] = modes;
            if (Json.Get(item, "compression") != null)
            {
                double compression = Number(item, "compression");
                if (compression < 0 || compression > 1) throw new ProbeException("invalid_call");
                clean["compression"] = item["compression"];
            }
            if (selected.Contains("frames"))
            {
                if (!(Json.Get(item, "frames") is Obj frames) || Number(frames, "fps") <= 0) throw new ProbeException("invalid_call");
                var options = new Obj { ["fps"] = frames["fps"] };
                foreach (string kind in new[] { "crop", "size" })
                {
                    if (Json.Get(frames, kind) == null) continue;
                    if (!(frames[kind] is Obj box)) throw new ProbeException("invalid_call");
                    options[kind] = Geometry(box, kind == "crop");
                }
                clean["frames"] = options;
            }
            return clean;
        }
    }
}
