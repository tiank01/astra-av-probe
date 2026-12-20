using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Obj = System.Collections.Generic.Dictionary<string, object>;

namespace AstraProbe
{
    // Two held JPEG frames and a synchronized PCM track. No file picker, temporary
    // recording, OS speech engine or external codec. All times use [start, end).
    public sealed class Sample : IDisposable
    {
        const int Width = 640, Height = 360, Rate = 24000, Half = 4, Seconds = Half * 2;
        const string WavPrefix = "data:audio/wav;base64,";
        static readonly Rectangle Canvas = new Rectangle(0, 0, Width, Height);
        static readonly Rectangle Card = new Rectangle(160, 96, 320, 168);

        // Pin the ten unmodified CC BY-SA 4.0 recordings (see assets/NOTICE.md).
        // Replacing a bundled WAV with another recording must never transmit it.
        static readonly string[] Digests = {
            "eea86018ce1730baaf7f5dd6ec88c1f727dd90203521a9115b489310a248ea05",
            "b3739400f793620875bb7849bfd8629dc6b2966ed6bda8276aa14178a612f13a",
            "214bac0c813b584410e3cb8cace2673d256b3fd735810bd516b2bfd0c2298620",
            "5152a17feb7dba43cfabdb4284262004da3038d5c02a6a5282e851b7ad2bb2e2",
            "e0febd48e7cf7cfdca949d0d07769e0fc708fb2e8e7648691fa7e6ed7a5b1ded",
            "070af5213084191c4de1156125bb792c28cea2728798043283e3def0dadd55b4",
            "fe7705fdfaddc378d72c479664ab8aacd53fa78a99c3d130ad74b1ff40212595",
            "bd4f5fa8db9a8a8d14a88236da314cd38fce2370cc406181b2485e03437d55d3",
            "25172d71c574ee504094d4b704efa478a253d29ee7da562ce6ec4800ffdb6eaf",
            "6b25bbf21f65cf5a6c9713ecf05b5d34641bbcfaac56b9d4d694f65758e12ff0"
        };

        public string[] Visual { get; } = new string[2];
        public string[] Spoken { get; } = new string[2];
        public string[] Standalone { get; } = new string[2];
        public double Duration => Seconds;
        readonly byte[][] images = new byte[2][];
        readonly byte[] videoPcm = new byte[Seconds * Rate * 2], standalonePcm = new byte[Seconds * Rate * 2];
        readonly int[] voiceEnds = new int[6];
        bool disposed;

        Sample() { }

        public static Sample Create()
        {
            var sample = new Sample();
            try
            {
                var clips = Enumerable.Range(0, 10).Select(LoadDigit).ToArray();
                var used = new HashSet<string>();
                using (var random = RandomNumberGenerator.Create())
                {
                    foreach (var pair in new[] { sample.Visual, sample.Spoken, sample.Standalone })
                        for (int i = 0; i < 2; i++)
                            do { pair[i] = Code(random); } while (!used.Add(pair[i]));
                }
                for (int i = 0; i < 2; i++) sample.images[i] = Draw(sample.Visual[i]);
                Compose(clips, sample.Spoken, sample.videoPcm, sample.voiceEnds);
                Compose(clips, sample.Standalone, sample.standalonePcm, null);
                return sample;
            }
            catch (Exception)
            {
                sample.Dispose();
                throw new ProbeException("media");
            }
        }

        static string Code(RandomNumberGenerator random)
        {
            var bytes = new byte[3];
            do { random.GetBytes(bytes); } while (bytes.Any(n => n >= 250));
            return new string(bytes.Select(n => (char)('0' + n % 10)).ToArray());
        }

        static byte[] LoadDigit(int digit)
        {
            string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "assets", digit + "_jackson_0.wav");
            byte[] wav;
            using (var stream = File.OpenRead(path))
            using (var reader = new BinaryReader(stream))
            {
                if (stream.Length > 16044) throw new ProbeException("media");
                wav = reader.ReadBytes((int)stream.Length);
            }
            using (var hash = SHA256.Create())
            {
                string digest = BitConverter.ToString(hash.ComputeHash(wav)).Replace("-", "");
                if (!digest.Equals(Digests[digit], StringComparison.OrdinalIgnoreCase) || !PcmHeader(wav, 8000))
                    throw new ProbeException("media");
            }

            // 8 kHz mono PCM16 -> 24 kHz mono PCM16, with conservative peak normalization.
            int count = (wav.Length - 44) / 2;
            var samples = new short[count];
            Buffer.BlockCopy(wav, 44, samples, 0, count * 2);
            int peak = samples.Max(n => Math.Abs((int)n));
            if (peak < 1000) throw new ProbeException("media");
            var result = new short[count * 3];
            for (int i = 0; i < result.Length; i++)
            {
                int a = samples[i / 3], b = samples[Math.Min(count - 1, i / 3 + 1)];
                result[i] = (short)((a + (b - a) * (i % 3) / 3.0) * 24000 / peak);
            }
            var pcm = new byte[result.Length * 2];
            Buffer.BlockCopy(result, 0, pcm, 0, pcm.Length);
            return pcm;
        }

        // Each word gets a one-second slot; a longer pause separates the groups.
        static int Onset(int index) => (index / 3 * Half + index % 3) * Rate + Rate * 2 / 5;

        static void Compose(byte[][] clips, string[] codes, byte[] pcm, int[] ends)
        {
            for (int i = 0; i < 6; i++)
            {
                byte[] clip = clips[codes[i / 3][i % 3] - '0'];
                Buffer.BlockCopy(clip, 0, pcm, Onset(i) * 2, clip.Length);
                if (ends != null) ends[i] = Onset(i) + clip.Length / 2;
            }
        }

        static byte[] Pack(byte[] pcm, int begin, int end)
        {
            int length = 2 * (end - begin);
            using (var stream = new MemoryStream(length + 44))
            using (var writer = new BinaryWriter(stream))
            {
                writer.Write(Encoding.ASCII.GetBytes("RIFF")); writer.Write(36 + length);
                writer.Write(Encoding.ASCII.GetBytes("WAVEfmt ")); writer.Write(16);
                writer.Write((short)1); writer.Write((short)1);
                writer.Write(Rate); writer.Write(Rate * 2); writer.Write((short)2); writer.Write((short)16);
                writer.Write(Encoding.ASCII.GetBytes("data")); writer.Write(length);
                writer.Write(pcm, begin * 2, length);
                return stream.ToArray();
            }
        }

        static bool PcmHeader(byte[] wav, int rate) => wav != null && wav.Length > 44 && wav.Length % 2 == 0 &&
            Encoding.ASCII.GetString(wav, 0, 4) == "RIFF" && BitConverter.ToInt32(wav, 4) == wav.Length - 8 &&
            Encoding.ASCII.GetString(wav, 8, 8) == "WAVEfmt " && BitConverter.ToInt32(wav, 16) == 16 &&
            BitConverter.ToInt16(wav, 20) == 1 && BitConverter.ToInt16(wav, 22) == 1 &&
            BitConverter.ToInt32(wav, 24) == rate && BitConverter.ToInt32(wav, 28) == rate * 2 &&
            BitConverter.ToInt16(wav, 32) == 2 && BitConverter.ToInt16(wav, 34) == 16 &&
            Encoding.ASCII.GetString(wav, 36, 4) == "data" && BitConverter.ToInt32(wav, 40) == wav.Length - 44;

        // Full independent test audio must contain signal in all six word slots.
        public static bool ValidWav(byte[] wav)
        {
            if (!PcmHeader(wav, Rate) || wav.Length != 44 + Seconds * Rate * 2) return false;
            for (int i = 0; i < 6; i++)
            {
                int voiced = 0;
                for (int j = Onset(i); j < Onset(i) + Rate; j++)
                    if (Math.Abs((int)BitConverter.ToInt16(wav, 44 + j * 2)) > 500) voiced++;
                if (voiced < Rate / 20) return false;
            }
            return true;
        }

        public byte[] AudioWav()
        {
            EnsureOpen();
            return Pack(standalonePcm, 0, Seconds * Rate);
        }

        static byte[] Jpeg(Bitmap image)
        {
            using (var stream = new MemoryStream())
            {
                image.Save(stream, ImageFormat.Jpeg);
                return stream.ToArray();
            }
        }

        static byte[] Draw(string digits)
        {
            using (var image = new Bitmap(Width, Height, PixelFormat.Format24bppRgb))
            using (var g = Graphics.FromImage(image))
            using (var font = new Font(FontFamily.GenericSansSerif, 142, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var brush = new SolidBrush(Color.FromArgb(15, 32, 57)))
            using (var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
            {
                g.Clear(Color.White);
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                for (int i = 0; i < 3; i++)
                    g.DrawString(digits[i].ToString(), font, brush, Width / 2 + (i - 1) * 106, Height / 2, format);
                return Jpeg(image);
            }
        }

        public void Verify()
        {
            EnsureOpen();
            try
            {
                foreach (byte[] frame in images)
                using (var stream = new MemoryStream(frame, false))
                using (var image = new Bitmap(stream))
                {
                    if (image.Size != Canvas.Size) throw new ProbeException("media");
                    for (int i = 0; i < 3; i++)
                    {
                        int ink = 0;
                        for (int y = Card.Top; y < Card.Bottom; y += 4)
                            for (int x = Card.Left + i * 106; x < Card.Left + (i + 1) * 106; x += 4)
                                if (image.GetPixel(x, y).R < 100) ink++;
                        if (ink < 40) throw new ProbeException("media");
                    }
                }
                if (!ValidWav(AudioWav()) || !ValidWav(Pack(videoPcm, 0, Seconds * Rate))) throw new ProbeException("media");
            }
            catch (Exception) { throw new ProbeException("media"); }
        }

        static Rectangle Crop(Obj options)
        {
            if (!(Json.Get(options, "crop") is Obj box)) return Canvas;
            int x = (int)box["x"], y = (int)box["y"], w = (int)box["width"], h = (int)box["height"];
            if (x > Width - w || y > Height - h) throw new ProbeException("invalid_call");
            return new Rectangle(x, y, w, h);
        }

        static Size Target(Obj options, Rectangle crop)
        {
            if (!(Json.Get(options, "size") is Obj size)) return crop.Size;
            int w = (int)size["width"], h = (int)size["height"];
            if (w > 2048 || h > 2048 || w * h > 2097152) throw new ProbeException("oversized");
            return new Size(w, h);
        }

        static string ImageUrl(byte[] source, Rectangle crop, Size size)
        {
            if (crop != Canvas || size != Canvas.Size)
            {
                using (var stream = new MemoryStream(source, false))
                using (var image = new Bitmap(stream))
                using (var target = new Bitmap(size.Width, size.Height, PixelFormat.Format24bppRgb))
                using (var g = Graphics.FromImage(target))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    using (var clipped = image.Clone(crop, PixelFormat.Format24bppRgb))
                        g.DrawImage(clipped, new Rectangle(Point.Empty, size));
                    source = Jpeg(target);
                }
            }
            return "data:image/jpeg;base64," + Convert.ToBase64String(source);
        }

        Obj[] Frames(double start, double end, Obj options)
        {
            double fps = Convert.ToDouble(options["fps"]);
            if ((end - start) * fps > 240 || fps > 60) throw new ProbeException("oversized");
            var crop = Crop(options);
            var size = Target(options, crop);
            var urls = new string[2];
            var frames = new List<Obj>();
            int budget = 8 * 1024 * 1024;
            for (int i = 0; i < 240; i++)
            {
                double time = start + i / fps;
                if (time >= end) break;
                int part = time < Half ? 0 : 1;
                string url = urls[part] ??= ImageUrl(images[part], crop, size);
                budget -= url.Length;
                if (budget < 0) throw new ProbeException("oversized");
                frames.Add(new Obj { ["timestamp_seconds"] = time, ["image_url"] = url });
            }
            return frames.ToArray();
        }

        public Obj Respond(Obj call)
        {
            EnsureOpen();
            // The controller binds video_id to this sample; no value in a call is a path.
            call = Wire.CheckCall(call, Json.Str(call, "video_id"));
            string type = Json.Str(call, "type");
            var output = new Obj();
            var item = new Obj {
                ["type"] = type + "_output", ["execution"] = "client", ["call_id"] = call["call_id"], ["output"] = output
            };
            if (type == "video_metadata_call")
            {
                output["duration_seconds"] = Duration;
                output["width"] = Width; output["height"] = Height;
                output["source_fps"] = 1; output["has_audio"] = true;
                return item;
            }
            item["status"] = "completed";
            double a = Convert.ToDouble(call["start_seconds"]), b = Math.Min(Duration, Convert.ToDouble(call["end_seconds"]));
            if (a >= b) throw new ProbeException("invalid_call");
            var modes = Json.Array(call, "modalities");
            if (modes.Contains("frames")) output["frames"] = Frames(a, b, (Obj)call["frames"]);
            if (modes.Contains("audio"))
            {
                // Keep samples whose timestamps are in [a,b). Quantize both
                // boundaries identically so adjacent fractional reads leave no hole.
                int start = (int)Math.Ceiling(a * Rate), end = (int)Math.Ceiling(b * Rate);
                if (end - start < 300) throw new ProbeException("invalid_call");
                output["audio"] = new Obj {
                    ["start_seconds"] = start / (double)Rate,
                    ["audio_url"] = WavPrefix + Convert.ToBase64String(Pack(videoPcm, start, end))
                };
            }
            return item;
        }

        static bool EqualNumber(Obj item, string key, double expected)
        {
            object value = Json.Get(item, key);
            return (value is int || value is long || value is decimal || value is double || value is float)
                && Math.Abs(Convert.ToDouble(value) - expected) < 1e-10;
        }

        // Only inspect items in an accepted replay. Compare actual payloads to the
        // local slice, not just to their MIME type, requested range or call count.
        public void Inspect(Obj call, Obj result, MediaProof proof)
        {
            EnsureOpen();
            string type = Json.Str(call, "type");
            if (Json.Str(result, "call_id") != Json.Str(call, "call_id") || Json.Str(result, "type") != type + "_output" ||
                Json.Str(result, "execution") != "client" ||
                ((type == "video_read_call" || result.ContainsKey("status")) && Json.Str(result, "status") != "completed") ||
                (result.ContainsKey("video_id") && Json.Str(result, "video_id") != Json.Str(call, "video_id")))
                throw new ProbeException("pairing");
            if (!(Json.Get(result, "output") is Obj output) || output.Count == 0) return;
            var expected = (Obj)Respond(call)["output"];
            if (type == "video_metadata_call")
            {
                foreach (var pair in expected)
                    if (pair.Value is bool ? !Equals(Json.Get(output, pair.Key), pair.Value)
                        : !EqualNumber(output, pair.Key, Convert.ToDouble(pair.Value))) throw new ProbeException("pairing");
                proof.Metadata = true;
                return;
            }

            bool[] shown = new bool[2];
            int count = 0;
            if (Json.Get(output, "frames") != null)
            {
                var frames = Json.Array(output, "frames") ?? throw new ProbeException("pairing");
                var reference = Json.Array(expected, "frames") ?? throw new ProbeException("pairing");
                if (frames.Length > reference.Length) throw new ProbeException("pairing");
                Obj options = (Obj)Wire.CheckCall(call, Json.Str(call, "video_id"))["frames"];
                Rectangle crop = Crop(options);
                Size size = Target(options, crop);
                for (int i = 0; i < frames.Length; i++)
                {
                    var row = frames[i] as Obj;
                    var original = (Obj)reference[i];
                    double time = (double)original["timestamp_seconds"];
                    if (!EqualNumber(row, "timestamp_seconds", time) || Json.Str(row, "image_url") != Json.Str(original, "image_url"))
                        throw new ProbeException("pairing");
                    count++;
                    // Cropping away digits or returning a tiny thumbnail is not a visual test.
                    if (crop.Contains(Card) && size.Width >= 64 && size.Height >= 36) shown[time < Half ? 0 : 1] = true;
                }
            }
            if (Json.Get(output, "audio") != null)
            {
                var audio = Json.Get(output, "audio") as Obj ?? throw new ProbeException("pairing");
                var reference = Json.Get(expected, "audio") as Obj ?? throw new ProbeException("pairing");
                string url = Json.Str(audio, "audio_url");
                double start = (double)reference["start_seconds"];
                if (!EqualNumber(audio, "start_seconds", start) || url != Json.Str(reference, "audio_url"))
                    throw new ProbeException("pairing");
                byte[] wav = Convert.FromBase64String(url.Substring(WavPrefix.Length));
                if (!PcmHeader(wav, Rate)) throw new ProbeException("pairing");
                IncludeAudio(proof, start, start + (wav.Length - 44) / (2.0 * Rate));
            }
            proof.FrameCount += count;
            for (int i = 0; i < 2; i++) proof.Frames[i] |= shown[i];
        }

        void IncludeAudio(MediaProof proof, double start, double end)
        {
            var ranges = proof.AudioRanges;
            ranges.Add(new[] { start, end });
            ranges.Sort((a, b) => a[0].CompareTo(b[0]));
            for (int i = 1; i < ranges.Count; )
            {
                if (ranges[i][0] > ranges[i - 1][1] + 1e-10) { i++; continue; }
                ranges[i - 1][1] = Math.Max(ranges[i - 1][1], ranges[i][1]);
                ranges.RemoveAt(i);
            }
            for (int part = 0; part < 2; part++)
                proof.Sound[part] = Enumerable.Range(part * 3, 3).All(i => ranges.Any(r =>
                    r[0] * Rate <= Onset(i) + 1e-6 && r[1] * Rate >= voiceEnds[i] - 1e-6));
        }

        void EnsureOpen()
        {
            if (disposed) throw new ProbeException("media");
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            foreach (var array in new Array[] { Visual, Spoken, Standalone, videoPcm, standalonePcm, voiceEnds, images[0], images[1] })
                if (array != null) Array.Clear(array, 0, array.Length);
        }
    }
}
