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

        public static Obj Send(Uri endpoint, string key, Obj body, CancellationToken token, Action dispatched, Action written = null)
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
                        using (var stream = request.GetRequestStream()) stream.Write(bytes, 0, bytes.Length);
                        written?.Invoke();
                        HttpWebResponse response;
                        try { response = (HttpWebResponse)request.GetResponse(); }
                        catch (WebException ex) when (ex.Response is HttpWebResponse)
                        {
                            response = (HttpWebResponse)ex.Response;
                        }
                        using (response)
                        {
                            int status = (int)response.StatusCode;
                            if (status < 200 || status >= 300)
                            {
                                Obj detail = status == 400 || status == 422 || status == 429 ? ReadError(response) : null;
                                throw new ProbeException(Failure(status, detail));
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

        static Obj ReadError(HttpWebResponse response)
        {
            try
            {
                using (var reader = new StreamReader(response.GetResponseStream(), Utf8))
                {
                    var buffer = new char[32768];
                    int count = reader.ReadBlock(buffer, 0, buffer.Length);
                    return Json.Get(Json.Parse(new string(buffer, 0, count)), "error") as Obj;
                }
            }
            catch (Exception) { return null; }
        }

        // Only stable categories escape. A generic 400 or model refusal proves no feature limit.
        public static string Failure(int status, Obj error)
        {
            if (status >= 300 && status < 400) return "redirect";
            if (status == 401 || status == 403) return "auth";
            if (status == 402) return "quota";
            if (status == 408 || status == 504) return "timeout";
            if (status >= 500) return "server";
            string code = error == null ? "" : (Json.Str(error, "code") + " " + Json.Str(error, "type")).ToLowerInvariant();
            string message = (Json.Str(error, "message") ?? "").ToLowerInvariant();
            if (code.Contains("insufficient_quota") || code.Contains("quota_exceeded") || code.Contains("billing_hard_limit")
                || message.Contains("exceeded your current quota") || message.Contains("insufficient quota") || message.Contains("额度不足")) return "quota";
            if (status == 429 || code.Contains("rate_limit")) return "rate_limit";
            if (code.Contains("invalid_api_key") || code.Contains("authentication_error") || code.Contains("permission_denied")) return "auth";
            if (code.Contains("server_error")) return "server";
            if (code.Contains("timeout")) return "timeout";
            if (error != null && (status == 0 || status == 400 || status == 422))
            {
                // An allowed-values list can mention capabilities unrelated to the rejected field.
                int allowed = message.IndexOf("supported values", StringComparison.Ordinal);
                string text = (allowed < 0 ? message : message.Substring(0, allowed)).Replace("'", "").Replace("\"", "").Replace("`", "");
                string param = (Json.Str(error, "param") ?? "").ToLowerInvariant();
                // Bind the refusal to the feature, not merely to its occurrence
                // anywhere in the message (e.g. unsupported compression value).
                bool Rejected(string feature)
                {
                    string name = @"\b(?:" + feature + @")\b";
                    return (code.Contains("unsupported") && Regex.IsMatch(param, "^" + name + "$")) ||
                        (allowed >= 0 && Regex.IsMatch(text, @"invalid value\s*:\s*" + name + @"[.\s]*$")) ||
                        Regex.IsMatch(text, name + @"\s+(?:(?:is|are)\s+)?(?:not supported|not allowed|unsupported)\b") ||
                        Regex.IsMatch(text, @"(?:unsupported|not support|unrecognized|unknown|不支持)\s*(?:(?:parameter|tool|type|input|value)\s*)?[:：]?\s*" + name + @"(?=$|[\s,;。]|\.(?:\s|$))");
                }
                bool video = Rejected("video_read|input_video_reference|video_read_call_output|video_metadata_call_output");
                bool audio = Rejected("input_audio|audio inputs?");
                if (video && !audio) return "unsupported_video";
                if (audio && !video) return "unsupported_audio";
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
                                    throw new ProbeException(Failure(0, Json.Get(source, "error") as Obj ?? source));
                                case "response.cancelled":
                                case "response.incomplete": throw new ProbeException("incomplete");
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
