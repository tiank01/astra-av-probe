using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Obj = System.Collections.Generic.Dictionary<string, object>;

namespace AstraProbe
{
    // The fixture is an in-process SSE source, not a localhost listener. It has no
    // Settings containing a credential and can never invoke the HTTP transport.
    internal static class Offline
    {
        internal static string Verify()
        {
            try
            {
                using (var sample = Sample.Create()) sample.Verify();
                var ok = Scenario("full");
                if (ok.Visual != Report.Pass || ok.Spoken != Report.Pass || ok.Standalone != Report.Pass)
                    throw new ProbeException("self_test");
                var empty = Scenario("receipt");
                if (empty.Visual != Report.Unknown || empty.Spoken != Report.Unknown ||
                    empty.Standalone != Report.Untested || !empty.Details.Contains("2/2"))
                    throw new ProbeException("self_test");
                return "本机合成、声画解码、模拟响应流与评分正常。已排除只有回执却答对的假成功。未发送 API 请求，真实线路未测试。";
            }
            catch (ProbeException) { throw; }
            catch (Exception) { throw new ProbeException("self_test"); }
        }

        internal static Report Scenario(string name, int limit = 6, bool? audio = null,
                                        CancellationToken token = default, Action<string> progress = null)
        {
            bool standalone = audio ?? (name == "full" || name.StartsWith("audio-", StringComparison.Ordinal));
            var config = new Settings(null, "example-astra", null, limit, standalone);
            var run = new Detection(config, true, token, progress);
            return run.Execute(sample => new Fixture(sample, name).Reply, result => {
                if (name == "receipt" || (name == "mixed" && Json.Str(result, "call_id") == "read_2"))
                    result["output"] = "Acknowledged; media not available.";
                if (name == "bad-pair") result["call_id"] = "other";
                if (name == "silent" && Json.Get(result, "output") is Obj data) data.Remove("audio");
            });
        }

        sealed class Fixture
        {
            readonly Sample sample;
            readonly string name;
            int videoRound;

            internal Fixture(Sample sample, string name) { this.sample = sample; this.name = name; }

            static Obj Sse(params object[] events)
            {
                var sse = ": simulated\r\n\r\n" + string.Concat(events.Select(e => "data: " + Json.Stringify(e) + "\r\n\r\n")) + "data: [DONE]\n\n";
                using (var stream = new MemoryStream(Encoding.UTF8.GetBytes(sse)))
                    return Wire.Parse(stream, CancellationToken.None);
            }

            Obj Complete(params object[] output)
            {
                var events = new List<object>();
                for (int i = 0; i < output.Length; i++)
                    events.Add(new { type = "response.output_item.done", output_index = i, item = output[i] });
                events.Add(new { type = "response.completed", response = new {
                    status = "completed", output,
                    usage = name == "no-usage" ? null : new { input_tokens = 25, output_tokens = 7 }
                } });
                return Sse(events.ToArray());
            }

            Obj Answer(object value) => Complete(new {
                type = "message", role = "assistant", status = "completed",
                content = new[] { new { type = "output_text", text = Json.Stringify(value) } }
            });

            static void Require(bool valid) { if (!valid) throw new ProbeException("self_test"); }
            static string[] Wrong(string[] digits) => digits.Select(x => x == "000" ? "001" : "000").ToArray();

            internal Obj Reply(Obj body, Action dispatched, Action written)
            {
                // Exercise the actual serialized request. Catch violations of the
                // fresh-context contract even when running entirely offline.
                var request = Json.Parse(Json.Stringify(body));
                var history = Json.Array(request, "input");
                var parts = Json.Array(history[0] as Obj, "content");
                var media = (Obj)parts[1];
                Require(Equals(request["store"], false) && Equals(request["stream"], true) &&
                    !request.ContainsKey("previous_response_id") && !request.ContainsKey("conversation"));
                dispatched();
                if (name == "audio-network" && Json.Str(media, "type") == "input_audio") throw new ProbeException("network");
                written();
                if (Json.Str(media, "type") == "input_audio")
                {
                    Require(history.Length == 1 && parts.Length == 2 && !request.ContainsKey("tools") && media.Count == 2);
                    const string prefix = "data:audio/wav;base64,";
                    string url = Json.Str(media, "audio_url");
                    Require(url.StartsWith(prefix, StringComparison.Ordinal) && Sample.ValidWav(Convert.FromBase64String(url.Substring(prefix.Length))));
                    if (name == "audio-refusal") return Sse(new { type = "error", message = "input_audio is not supported" });
                    if (name == "audio-interrupt") return Sse(new { type = "response.incomplete" });
                    return Answer(new { audio = name == "audio-wrong" ? Wrong(sample.Standalone) : sample.Standalone });
                }
                var tools = Json.Array(request, "tools");
                Require(tools.Length == 1 && Json.Str(tools[0] as Obj, "type") == "video_read" &&
                    Json.Str(tools[0] as Obj, "execution") == "client" && Json.Str(media, "type") == "input_video_reference");
                string id = Json.Str(media, "video_id");
                videoRound++;
                if (videoRound == 1)
                {
                    Require(history.Length == 1);
                    switch (name)
                    {
                        case "refusal": return Sse(new { type = "error", message = "video_read is not supported" });
                        case "declaration": return Answer(new { note = "No call" });
                        case "missing": return Sse(new { type = "response.created" });
                        case "timeout": throw new ProbeException("timeout");
                        case "auth": throw new ProbeException("auth");
                        case "quota": throw new ProbeException("quota");
                        case "rate_limit": throw new ProbeException("rate_limit");
                        case "server": throw new ProbeException("server");
                        case "metadata": case "full":
                            return Complete(new { type = "video_metadata_call", call_id = "meta", execution = "client", video_id = id });
                    }
                }
                if (videoRound == 1 || (videoRound == 2 && (name == "full" || name == "duplicate" || name == "mixed")))
                {
                    bool extra = videoRound == 2 && name == "mixed";
                    return Complete(new { type = "reasoning", id = "rs_fixture_" + videoRound, encrypted_content = "opaque", summary = new object[0] },
                        new { type = "video_read_call", execution = "client", id = "item_" + videoRound, call_id = extra ? "read_2" : "read_1",
                            status = "completed", video_id = id, start_seconds = 0,
                            end_seconds = name == "partial" ? sample.Duration / 2 : sample.Duration,
                            modalities = new[] { "frames", "audio" }, frames = new { fps = 1 }, compression = 0.5 });
                }
                if (name == "interrupted") throw new ProbeException("interrupted");
                if (name == "commentary") return Complete(new { type = "message", role = "assistant", phase = "commentary",
                    content = new[] { new { type = "output_text", text = Json.Stringify(new { visual = sample.Visual, spoken = sample.Spoken }) } } });
                if (name == "no-answer") return Answer(new { visual = "missing" });
                if (name != "metadata")
                {
                    var read = (Obj)history[history.Length - 2];
                    var result = (Obj)history.Last();
                    string expected = name == "mixed" ? "read_2" : "read_1";
                    Require(Json.Str(read, "video_id") == id && Json.Str(read, "call_id") == expected &&
                        read.ContainsKey("compression") && Json.Str(result, "type") == "video_read_call_output" &&
                        Json.Str(result, "call_id") == expected && Json.Str((Obj)history[history.Length - 3], "encrypted_content") == "opaque");
                }
                return Answer(new { visual = sample.Visual, spoken = name == "wrong" ? Wrong(sample.Spoken) : sample.Spoken });
            }
        }
    }
}
