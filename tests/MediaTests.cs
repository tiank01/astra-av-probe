using System;
using System.Linq;
using Obj = System.Collections.Generic.Dictionary<string, object>;

namespace AstraProbe
{
    public static class MediaTests
    {
        static Obj Read(double a, double b, params string[] modes) => new Obj {
            ["type"] = "video_read_call", ["execution"] = "client", ["status"] = "completed",
            ["call_id"] = "call_test", ["id"] = "item_test", ["video_id"] = "clip_test",
            ["start_seconds"] = a, ["end_seconds"] = b, ["modalities"] = modes,
            ["frames"] = new Obj { ["fps"] = 1 }
        };

        static void Audio(Sample sample, MediaProof proof, double a, double b)
        {
            var call = Read(a, b, "audio");
            sample.Inspect(call, sample.Respond(call), proof);
        }

        public static void Run()
        {
            var sample = Sample.Create();
            using (sample)
            {
                sample.Verify();
                var codes = sample.Visual.Concat(sample.Spoken).Concat(sample.Standalone).ToArray();
                Check.That(codes.Length == 6 && codes.Distinct().Count() == 6 &&
                    codes.All(s => s.Length == 3 && s.All(char.IsDigit)), "six separate blind groups");

                var wav = sample.AudioWav();
                Check.That(Sample.ValidWav(wav) && wav.Length == 44 + sample.Duration * 24000 * 2, "standalone audio format");
                Array.Clear(wav, 44, 4 * 24000 * 2);
                Check.That(!Sample.ValidWav(wav) && Sample.ValidWav(sample.AudioWav()), "silence is not a voice; no shared output buffer");
                wav[0] = 0;
                Check.That(!Sample.ValidWav(wav) && !Sample.ValidWav(null), "damaged or missing audio");

                var meta = new Obj { ["type"] = "video_metadata_call", ["execution"] = "client", ["video_id"] = "clip_test", ["call_id"] = "meta" };
                var proof = new MediaProof();
                var details = sample.Respond(meta);
                sample.Inspect(meta, details, proof);
                Check.That(proof.Metadata && proof.FrameCount == 0 && proof.AudioRanges.Count == 0, "metadata alone is not a read");
                ((Obj)details["output"])["duration_seconds"] = sample.Duration + 1;
                Check.Throws("pairing", () => sample.Inspect(meta, details, new MediaProof()));

                var full = Read(0, sample.Duration, "frames", "audio");
                var result = Json.Parse(Json.Stringify(sample.Respond(full)));
                sample.Inspect(full, result, proof);
                Check.That(proof.Frames.All(x => x) && proof.Sound.All(x => x) && proof.FrameCount == 8 &&
                    proof.AudioRanges.Single().SequenceEqual(new[] { 0.0, sample.Duration }), "two decoded halves and actual sound");
                var media = (Obj)result["output"];
                var rows = Json.Array(media, "frames");
                Check.That(Json.Str((Obj)rows[0], "image_url") != Json.Str((Obj)rows[4], "image_url"), "different digits in each half");
                Check.That(Json.Str((Obj)media["audio"], "audio_url") != "data:audio/wav;base64," + Convert.ToBase64String(sample.AudioWav()), "independent stream");

                // A matching receipt, empty audio or a wrong pairing cannot create evidence.
                proof = new MediaProof();
                var receipt = new Obj(result) { ["output"] = "nv-ok" };
                sample.Inspect(full, receipt, proof);
                Check.That(proof.FrameCount == 0 && proof.AudioRanges.Count == 0, "receipt only");
                foreach (string field in new[] { "call_id", "type", "execution", "status", "video_id" })
                    Check.Throws("pairing", () => sample.Inspect(full, new Obj(result) { [field] = "wrong" }, proof));
                var audio = (Obj)media["audio"];
                audio["audio_url"] = "data:audio/wav;base64,";
                Check.Throws("pairing", () => sample.Inspect(full, result, proof));
                Check.That(proof.FrameCount == 0 && proof.AudioRanges.Count == 0, "bad audio cannot partially commit");
                media.Remove("audio");
                sample.Inspect(full, result, proof);
                Check.That(proof.Frames.All(x => x) && proof.Sound.All(x => !x), "a silent control cannot pass audio");
                ((Obj)rows[0])["timestamp_seconds"] = sample.Duration;
                Check.Throws("pairing", () => sample.Inspect(full, result, new MediaProof()));
                ((Obj)rows[0])["timestamp_seconds"] = 0;
                ((Obj)rows[0])["image_url"] = Json.Str((Obj)rows[4], "image_url");
                Check.Throws("pairing", () => sample.Inspect(full, result, new MediaProof()));

                proof = new MediaProof();
                Audio(sample, proof, 4, 8);
                Audio(sample, proof, 4, 8);
                Audio(sample, proof, 0, 1);
                Audio(sample, proof, 2, 4);
                Check.That(!proof.Sound[0] && proof.Sound[1] && proof.AudioRanges.Count == 2, "missing middle word and repeated range");
                Audio(sample, proof, 1, 2);
                Check.That(proof.Sound.All(x => x) && proof.AudioRanges.Count == 1, "out-of-order contiguous sound union");
                proof = new MediaProof();
                Audio(sample, proof, 0, 0.53519);
                Audio(sample, proof, 0.53519, 4);
                Check.That(proof.Sound[0] && !proof.Sound[1] && proof.AudioRanges.Count == 1, "fractional split does not lose a PCM sample");
                proof = new MediaProof();
                Audio(sample, proof, 0.1, 0.2);
                Audio(sample, proof, 3.9, 4.1);
                Check.That(proof.Sound.All(x => !x), "silence crossing the boundary is not two spoken groups");
                Audio(sample, proof, 0, 9);
                Check.That(proof.AudioRanges.Single().SequenceEqual(new[] { 0.0, sample.Duration }), "clip overshoot and merge nested ranges");

                var cut = Read(0, 8, "frames");
                var options = (Obj)cut["frames"];
                options["crop"] = new Obj { ["x"] = 0, ["y"] = 0, ["width"] = 80, ["height"] = 80 };
                options["size"] = new Obj { ["width"] = 160, ["height"] = 160 };
                proof = new MediaProof();
                sample.Inspect(cut, sample.Respond(cut), proof);
                Check.That(proof.FrameCount == 8 && proof.Frames.All(x => !x), "off-card crop is not evidence of the digits");
                ((Obj)options["crop"])["x"] = int.MaxValue;
                Check.Throws("invalid_call", () => sample.Respond(cut));
                options.Remove("crop");
                ((Obj)options["size"])["height"] = int.MaxValue;
                Check.Throws("oversized", () => sample.Respond(cut));
                options.Remove("size");
                options["fps"] = 1e10;
                Check.Throws("oversized", () => sample.Respond(cut));
                Check.Throws("invalid_call", () => sample.Respond(Read(0, 0.001, "audio")));
                Check.Throws("invalid_call", () => sample.Respond(Read(8, 9, "frames")));
            }
            Check.That(sample.Visual.Concat(sample.Spoken).Concat(sample.Standalone).All(x => x == null), "release answers");
            Check.Throws("media", () => sample.AudioWav());
            Check.Throws("media", () => sample.Respond(Read(0, 8, "audio")));
        }
    }
}
