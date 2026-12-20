using System;
using System.IO;
using System.Text;
using System.Threading;
using Obj = System.Collections.Generic.Dictionary<string, object>;

namespace AstraProbe
{
    public static class WireTests
    {
        // Small reads split UTF-8 code points, CRLF pairs, field names and JSON values.
        sealed class Fragments : MemoryStream
        {
            readonly bool fail;
            public Fragments(string data, bool fail = false) : base(Encoding.UTF8.GetBytes(data)) { this.fail = fail; }
            public override int Read(byte[] buffer, int offset, int count)
            {
                if (fail && Position == Length) throw new IOException();
                return base.Read(buffer, offset, Math.Min(count, 3));
            }
        }

        static Obj Read(string events) => Wire.Parse(new Fragments(events), CancellationToken.None);
        static string Packet(object evt) => "data: " + Json.Stringify(evt) + "\r\n\r\n";
        static string Completed(params object[] items) => Packet(new
        {
            type = "response.completed",
            response = new { id = "resp_test", status = "completed", output = items, usage = new { input_tokens = 44, output_tokens = 2 } }
        });

        static Obj ReadItem() => new Obj
        {
            ["type"] = "video_read_call", ["execution"] = "client", ["video_id"] = "clip_a", ["id"] = "item_id",
            ["call_id"] = "call_1", ["status"] = "completed", ["start_seconds"] = 0, ["end_seconds"] = 8,
            ["modalities"] = new object[] { "frames", "audio" }, ["compression"] = 0.05m,
            ["frames"] = new Obj { ["fps"] = 1, ["size"] = new Obj { ["width"] = 300, ["height"] = 160 },
                ["crop"] = new Obj { ["x"] = 0, ["y"] = 0, ["width"] = 160, ["height"] = 100 }, ["extra"] = "discard" },
            ["extra"] = "discard"
        };

        public static void Run()
        {
            const string host = "https://probe.invalid";
            foreach (string root in new[] { "", "/", "/v1/", "/v1/responses", "/v1/responses/" })
                Check.That(Wire.Endpoint(host + root).AbsoluteUri == host + "/v1/responses", "endpoint normalization");
            Check.That(Wire.Endpoint(host + ":9443/gateway/api/v1").AbsoluteUri == host + ":9443/gateway/api/v1/responses", "proxy prefix and port");
            foreach (string url in new[] { null, "", "file:///local", "http://probe.invalid", "https://user:pass@probe.invalid/v1",
                host + "?api_key=fixture", host + "/v1#fragment", host + "/sk-fixture/v1", host + "/%73k-fixture",
                host + "/../v1", host + "/\\foreign.invalid", host + "/v1\r\nBad: header", host + "/api_key/demo" })
                Check.Throws("invalid_url", () => Wire.Endpoint(url));

            // Veto before GetRequestStream: no DNS lookup or socket needed.
            int attempts = 0;
            var endpoint = Wire.Endpoint(host);
            Action veto = () => { attempts++; throw new ProbeException("budget"); };
            Check.Throws("budget", () => Wire.Send(endpoint, "fixture", new Obj(), CancellationToken.None, veto));
            Check.That(attempts == 1, "a request is charged only once");
            Check.Throws("auth", () => Wire.Send(endpoint, "bad\r\nkey", new Obj(), CancellationToken.None, veto));
            Check.Throws("invalid_url", () => Wire.Send(Wire.Endpoint(host + "/fixture"), "fixture", new Obj(), CancellationToken.None, veto));
            Check.Throws("invalid_url", () => Wire.Send(Wire.Endpoint(host + "/fixture"), "FIXTURE", new Obj(), CancellationToken.None, veto));
            bool cancelled = false;
            try { Wire.Send(endpoint, "fixture", new Obj(), new CancellationToken(true), veto); }
            catch (OperationCanceledException) { cancelled = true; }
            Check.That(cancelled && attempts == 1, "cancelled and invalid requests are not dispatched");
            cancelled = false;
            try { Wire.Send(endpoint, "fixture", new Obj(), CancellationToken.None, () => { throw new OperationCanceledException(); }); }
            catch (OperationCanceledException) { cancelled = true; }
            Check.That(cancelled, "a cancellation veto remains cancellation");

            var call = ReadItem();
            string done = Packet(new { type = "response.output_item.done", output_index = 0, item = call });
            string created = ": keepalive\r\n\r\nevent: response.created\r\ndata: {\"type\":\"response.created\",\r\ndata: \"response\":{\"id\":\"resp_test\"}}\r\n\r\n";
            string delta = Packet(new { type = "response.output_text.delta", delta = "中文片段" });
            var response = Read(created + delta + done + Completed(call) + "data: [DONE]\n\n");
            Check.That((int)((Obj)response["usage"])["input_tokens"] == 44, "usage from completed response");
            var output = Json.Array(response, "output");
            var clean = Wire.CheckCall((Obj)output[0], "clip_a");
            Check.That((string)clean["call_id"] == "call_1" && (string)clean["id"] == "item_id", "do not substitute item id for call_id");
            Check.That(Convert.ToDecimal(clean["compression"]) == 0.05m && !Json.Stringify(clean).Contains("discard"), "replay allowlist");
            Check.That(Json.Array(Read(Completed(call).TrimEnd()), "output").Length == 1, "terminal-only response and EOF");
            var reasoning = new Obj { ["type"] = "reasoning", ["id"] = "rs_test", ["summary"] = new object[0] };
            string reasoningDone = Packet(new { type = "response.output_item.done", output_index = 0, item = reasoning });
            reasoning["status"] = null;
            Check.That(Json.Array(Read("\ufeff" + reasoningDone + Completed(reasoning)), "output").Length == 1, "BOM and optional reasoning status");
            Check.Throws("malformed", () => Read(done + done + Completed(call)));
            Check.Throws("malformed", () => Read(done + Completed()));
            Check.Throws("malformed", () => Read(done + Completed(call).Replace("call_1", "call_2")));
            Check.Throws("malformed", () => Read(created + Completed().Replace("resp_test", "other")));
            Check.Throws("malformed", () => Read("event: response.failed\n" + Completed()));
            Check.Throws("malformed", () => Read("data: {broken\n\n"));
            Check.Throws("invalid_call", () => Read(Completed(call, call)));
            Check.Throws("incomplete", () => Read(Packet(new { type = "response.incomplete" })));
            Check.Throws("incomplete", () => Read(Completed().Replace("\"status\":\"completed\"", "\"status\":\"incomplete\"")));
            Check.Throws("incomplete", () => Read(Completed().Replace("\"status\":\"completed\"", "\"incomplete_details\":{}")));
            Check.Throws("incomplete", () => Read(Completed().Replace("\"status\":", "\"incomplete_details\":{},\"status\":")));
            Check.Throws("missing_terminal", () => Read(done + "data: [DONE]\n\n"));
            Check.Throws("missing_terminal", () => Read(delta));
            Check.Throws("interrupted", () => Wire.Parse(new Fragments(delta, true), CancellationToken.None));
            Check.Throws("unsupported_video", () => Read(Packet(new { type = "error", error = new { message = "video_read is not supported" } })));
            Check.Throws("unsupported_audio", () => Read(Packet(new { type = "response.failed", response = new { error = new { code = "unsupported_value", param = "input_audio" } } })));

            var refusal = new Obj { ["message"] = "video_read is not supported" };
            foreach (int status in new[] { 401, 403 }) Check.That(Wire.Failure(status, refusal) == "auth", "authentication precedence");
            Check.That(Wire.Failure(429, refusal) == "rate_limit", "rate limiting is not rejection");
            Check.That(Wire.Failure(429, new Obj { ["code"] = "insufficient_quota" }) == "quota", "quota distinguished from rate limit");
            Check.That(Wire.Failure(503, refusal) == "server" && Wire.Failure(408, refusal) == "timeout", "availability is not rejection");
            Check.That(Wire.Failure(307, refusal) == "redirect", "reject redirects");
            Check.That(Wire.Failure(400, new Obj { ["message"] = "video_read malformed" }) == "http_error", "400 does not prove unsupported");
            foreach (var error in new[] { "video_read: unsupported compression value", "input_audio.audio_url is not supported", "unsupported input_audio.format", "video_read requires fps, unsupported size" })
                Check.That(Wire.Failure(400, new Obj { ["message"] = error }) == "http_error", "bad parameters do not rule out media");
            Check.That(Wire.Failure(400, new Obj { ["message"] = "Invalid value: input_audio. Supported values are input_text and input_image." }) == "unsupported_audio", "explicit rejection by enum");
            Check.That(Wire.Failure(400, new Obj { ["message"] = "Unsupported type: input_text. Supported values are input_audio." }) == "http_error", "allowed values are not rejected");

            Check.Throws("invalid_call", () => Wire.CheckCall(call, "clip_b"));
            Check.Throws("invalid_call", () => Wire.CheckCall(new Obj(call) { ["call_id"] = new string('x', 65) }, "clip_a"));
            Check.Throws("invalid_call", () => Wire.CheckCall(new Obj(call) { ["compression"] = 1.01 }, "clip_a"));
            foreach (var pair in new Obj { ["execution"] = "server", ["file_id"] = "file_x", ["status"] = "in_progress",
                ["call_id"] = null, ["start_seconds"] = -1, ["end_seconds"] = 0, ["compression"] = double.NaN,
                ["frames"] = new Obj { ["fps"] = 0 }, ["modalities"] = new object[] { "frames", "frames" } })
            {
                var invalid = ReadItem();
                invalid[pair.Key] = pair.Value;
                Check.Throws("invalid_call", () => Wire.CheckCall(invalid, "clip_a"));
            }
        }
    }
}
