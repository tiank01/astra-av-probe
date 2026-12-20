using System;
using System.Text;
using System.Threading;

namespace AstraProbe
{
    public static class Cli
    {
        static string Prompt(string label)
        {
            Console.Write(label);
            return Console.ReadLine() ?? throw new OperationCanceledException();
        }

        static string Secret()
        {
            Console.Write("临时 API Key（不回显，Esc 取消）：");
            var value = new StringBuilder();
            try
            {
                while (true)
                {
                    var key = Console.ReadKey(true);
                    if (key.Key == ConsoleKey.Escape) throw new OperationCanceledException();
                    if (key.Key == ConsoleKey.Enter) { Console.WriteLine(); return value.ToString(); }
                    if (key.Key == ConsoleKey.Backspace) { if (value.Length > 0) value.Length--; continue; }
                    if (key.KeyChar == 0) continue;
                    if (value.Length >= 4096 || key.KeyChar < 33 || key.KeyChar > 126) throw new ProbeException("key");
                    value.Append(key.KeyChar);
                }
            }
            finally { for (int i = 0; i < value.Length; i++) value[i] = '\0'; }
        }

        internal static string FormatReport(Report report) => "API 线路检测结果\n" + report.Summary +
            $"\n视频画面：{report.Visual}　视频内声音：{report.Spoken}　独立音频：{report.Standalone}\n" + report.Details;

        public static int Main(string[] args)
        {
            Console.OutputEncoding = new UTF8Encoding(false);
            try
            {
                if (args.Length != 1 || (args[0] != "self-test" && args[0] != "detect"))
                {
                    Console.WriteLine("Astra Probe " + Probe.Version + "\n  AstraProbe.Cli.exe self-test  离线自检\n  AstraProbe.Cli.exe detect     交互检测（请勿把密钥写入命令）");
                    return 2;
                }
                Console.WriteLine("离线自检通过：" + Probe.SelfTest());
                if (args[0] == "self-test") return 0;
                if (Console.IsInputRedirected || Console.IsOutputRedirected)
                {
                    Console.WriteLine("联网检测只支持交互式终端，不接受管道输入或输出重定向。");
                    return 2;
                }
                Console.WriteLine("本次验证 API 线路能否使用 Astra 的原生音视频功能，不评测模型本身。");
                string url = Prompt("HTTPS Base URL：");
                var endpoint = Wire.Endpoint(url);
                string model = Prompt($"Astra 模型 ID 或线路别名 [{Probe.DefaultModel}]：").Trim();
                if (model == "") model = Probe.DefaultModel;
                Console.WriteLine(Probe.ModelHint(model));
                string choice = Prompt("同时检测独立音频？[Y/n]：").Trim().ToLowerInvariant();
                if (choice != "" && choice != "y" && choice != "n") return 2;
                string rawLimit = Prompt("总请求上限 1–12 [6]：").Trim();
                int limit = 6;
                if (rawLimit != "" && !int.TryParse(rawLimit, out limit)) throw new ProbeException("limit");
                var settings = Probe.Configure(endpoint.AbsoluteUri, model, Secret(), limit, choice != "n");
                Console.WriteLine($"\n最终地址：{settings.Endpoint.AbsoluteUri}\n模型：{settings.Model} · 最多 {settings.Limit} 次请求");
                Console.WriteLine("发送合成视频的抽样画面和英文口播" + (settings.Audio ? "，并另发一条合成 WAV。" : "，不检测独立音频。"));
                Console.WriteLine("以上地址将收到 Bearer 密钥，API 可能计费。请求上限不是金额上限。Ctrl+C 可停止后续请求。");
                if (Prompt("输入 YES 确认联网，其余输入取消：") != "YES") throw new OperationCanceledException();
                using (var cancel = new CancellationTokenSource())
                {
                    ConsoleCancelEventHandler handler = (s, e) => { e.Cancel = true; cancel.Cancel(); };
                    Console.CancelKeyPress += handler;
                    Report report;
                    try { report = Probe.Run(settings, cancel.Token, Console.WriteLine); }
                    finally { Console.CancelKeyPress -= handler; }
                    Console.WriteLine("\n" + FormatReport(report));
                    if (Prompt("输入 JSON 查看脱敏报告，回车退出：") == "JSON") Console.WriteLine(report.Json);
                    return Json.Str(Json.Parse(report.Json), "stopReason") == "complete" ? 0 : 1;
                }
            }
            catch (ProbeException e) { Console.Error.WriteLine(e.Message); return 1; }
            catch (OperationCanceledException) { Console.WriteLine("已取消。"); return 2; }
            catch (Exception) { Console.Error.WriteLine("操作未完成，请确认本机环境和便携包完整性。"); return 1; }
        }
    }
}
