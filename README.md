# Astra 原生音视频 API 线路检测器

**这是一款从客户端检测 GPT-6.3 Astra 视频理解能力的工具。** 它用一段 8 秒的随机短片，分别验证通过你填写的 API 线路，Astra 能否读出画面上的数字、听清视频里说的另一组数字。独立音频可另测。

Windows x64 · 中文界面和命令行 · 解压即用 · 无需聊天客户端、插件、FFmpeg 或语音包

[下载 v0.2.2 便携包](https://github.com/tiank01/astra-av-probe/releases/download/v0.2.2/AstraProbe-v0.2.2-win-x64.zip) · [发布说明与校验值](https://github.com/tiank01/astra-av-probe/releases/tag/v0.2.2) · [验收与排障](docs/verification.md) · [示例报告](docs/samples)

> **本项目由 AI 制作。** 项目发起人提出需求、确定版本范围并授权发布。AI 智能体负责架构设计、代码实现、界面设计、测试和文档编写。检测用的英文数字口播来自 [FSDD 真人录音](assets/NOTICE.md)，不是 AI 合成语音。

> **v0.2.2 公开预览版。** 双栏下展开「技术证据与用量」时，明细在右栏内滚动，左侧的「开始检测」留在原位。新版简化了中文提示，两个程序都换上了四眼铁包金田园犬的微侧脸图标，带 `>_` 的是命令行版。判定规则和 JSON 1.1 格式不变。随包报告均为模拟示例。

![启动后的中文界面：本机自检通过，三个远端项目仍未测试](docs/desktop.png)

## 检测的是哪种视频理解方式？

OpenAI 的 [Responses 视频理解指南](https://developers.openai.com/api/docs/guides/tools-video-understanding.md#read-video-in-your-app)介绍了两种方式：先上传视频，由服务端读取（`execution: "server"`）；或由客户端保留原片，按模型要求回传数据（`execution: "client"`）。**本工具只检测后者，检测器本身就是客户端。**

短片在本机生成。Astra 通过 `video_read` 请求某个时段的画面或声音，检测器按需回传视频帧或音频片段，再对照实际回传范围和随机答案判定结果。**客户端读取不等于离线推理**：实测时，所选 API 服务会收到这些数据。

结果只说明这条线路在本次样片上的表现。客户端检测未通过，不代表 Astra 本身不支持视频理解，也不能据此判断服务端上传方式是否可用。[独立音频](https://developers.openai.com/api/docs/guides/audio-understanding.md)走单独的请求，不能替代视频内声音的验证。

截至 2026-12-20，OpenAI 的视频和音频指南都注明目前只有 GPT-6.3 Astra 支持各自所述能力。[GPT-6.2 Sol](https://developers.openai.com/api/docs/models/gpt-6.2-sol.md) 不支持音视频输入；[GPT Live 1.2](https://developers.openai.com/api/docs/models/gpt-live-1.2.md) 的摄像头视频走另一个 Live API，不在检测范围内。

## 三分钟上手

1. 在 Windows 10 22H2 或 Windows 11 x64 上，将便携包完整解压并保留 `assets` 目录。使用公开版本时，对照发布页核对 ZIP 的 SHA-256，不要选 GitHub 自动生成的源码包。需要系统 .NET Framework 4.8 或更高的 4.x 版本和 WPF。
2. 双击 `AstraProbe.exe`。启动只在本机合成、解码和模拟判分，不需要密钥。**右上角“离线自检通过”不代表线路通过。**
3. 如需实测，填写可信的 HTTPS Base URL、模型 ID 和临时 API Key。默认 ID 为 `gpt-6.3-astra`；如果线路用别名映射到 Astra，可填写该线路公布的别名。裸域名补 `/v1/responses`，有路径的根地址补 `/responses`，完整地址不会重复追加。不接受地址中的账户、查询参数、片段或重定向。
4. 按需取消“另测独立音频”，展开请求上限可选 1–12 次（默认 6）。点击“开始检测”，仔细核对最终地址与发送范围，**确认后才联网，可能计费**。运行中可取消或按 Esc。
5. 看本次请求结果和三项线路验证结果，展开技术证据核对阶段、调用、回传区间和分数。反馈问题可主动点“复制脱敏诊断”，其中不含接口地址、模型 ID 或上游原文。需要留档时点击“预览并导出报告”，复查模型 ID 和时间是否适合分享，再另存为 JSON。

一次测试可能有多个请求。视频和独立音频共用上限；上限不是费用上限，回放历史也可能计费。工具调用次数和请求次数不同。超时或中断不会自动重试，取消不能撤销已发请求。重新检测需要重新输入密钥、重新确认。

## 请求被拒后怎么看？

先看停止阶段、实际收到的 HTTP 状态，以及是否为事件流内的错误，再看分项结论。若首个视频请求的诊断指向 `tools[0].type`，表示这条线路的本次 `video_read` 工具声明阶段未通过；该字段不能说明线路内部为何拒绝，也不代表 Astra 本身不支持视频。一般 400、404 或 422 不能单独确定原因，404 本身也不能证明模型不存在。

普通视频请求失败后，即使勾选了独立音频，也不会追加请求。只有视频正常结束或服务方明确拒绝本次视频组合，才会在已勾选、未取消且预算足够时继续独立音频。音频结果不会覆盖视频诊断。诊断不增加请求，不自动换线路或重试。

## 为什么答对也可能是“证据不足”？

程序在内存中生成 8 秒的双段短片，每 4 秒一段。每段有一组三位画面数字和另一组英文数字口播。独立音频使用另外两组数字。除待测画面、声音本身外，题目和协议元数据不提供答案。没有私人文件入口，也不借用已有聊天历史。

| 分项 | 通过条件 |
| --- | --- |
| 视频画面 | 客户端原生读取与结果配对，回传的帧覆盖两段数字卡片，正常结束并答对 2/2。 |
| 视频内声音 | 同一视频流程中，实际回传音轨覆盖两段全部口播，配对与终态完整，答对 2/2。 |
| 独立音频 | 在新上下文中单独写入非空 WAV，响应完整且答对 2/2。未勾选或未轮到时为“未测试”。 |

**仅有文字、元数据或成功回执，即使画面和声音共答对 4/4 也不能证明原生路径。** 证据充分但答错记为“测试未通过”；没有可评分答案记为 `null`，不是 0 分。仅在明确拒绝本次协议组合时才标记“明确不支持”。鉴权、限流、超时和一般请求错误都不能推出不支持。

随机数字盲测用于端到端验证：确认收到的回答来自这次实际传递的声画，而不是只凭工具声明、回执或文字判通过。分数只表示本次样片的核对结果，不是给模型打分；测试也不鉴定模型身份，不评估长视频理解、普通工具混用、插件兼容性或其他音频格式。

## 传输与隐私

- 只使用 HTTPS Responses、Bearer 认证、HTTP SSE，单次请求最多等待 90 秒。没有后台轮询、遥测、本地历史库或自动重试。请只用可信服务和可撤销的临时密钥。
- 按[客户端视频协议](https://developers.openai.com/api/docs/guides/tools-video-understanding.md)仅声明 `video_read`，引用 `input_video_reference`，不调用 `/files`。`store:false`，按顺序回放本次检测的历史，保留 `call_id`、`video_id` 和读取参数；不使用 `previous_response_id`。只有后续响应正常结束才计入本轮回传证据。
- [独立音频](https://developers.openai.com/api/docs/guides/audio-understanding.md)使用 `input_audio` 和内联 `audio_url`，不是视频工具输出、转录接口或音频转视频。
- 服务会收到临时授权头和请求内容，可能包括全部合成音轨、抽样帧与独立 WAV。`store:false` 不构成对服务商留存政策的保证。程序不保存密钥、原始响应、题目真值或临时媒体文件。
- 导出 JSON 采用白名单。`requests` 记录消耗预算的请求尝试，`evidence.bodiesWritten` 记录完整写入的正文数，`evidence.completedResponses` 记录正常终态数。上游用量缺失时相应总数为 `null`，不估算账单。v0.2.1 的 JSON `1.1` 保留这些字段，并新增 `scope: "api-route"`、`diagnostics` 和 `standaloneSkipReason`；`model` 只记录用户填写的路由 ID，不证明实际模型身份。`mode: offline-simulation` 的示例只为展示格式，不是授权或真实验证结果。

## 命令行

```powershell
.\AstraProbe.Cli.exe self-test   # 完全离线，无需密钥
.\AstraProbe.Cli.exe detect      # 交互输入，不接受密钥参数或重定向
```

`detect` 在终端中隐藏密钥输入，核对后输入 `YES` 才会联网。按 Ctrl+C 取消；最后可输入 `JSON` 查看脱敏结果。退出码 0 表示流程完成，不代表每一项都通过。请按分项结论判断。

## 从源码构建

使用 Windows x64、Windows PowerShell 5.1、.NET Framework 4.8 和 .NET SDK 8 或更高版本（仅用于 Roslyn 编译）。无需安装 NuGet 包。审阅脚本后在仓库根目录执行：

```powershell
powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File .\build.ps1 -Test -Package
```

`dist` 包含两个程序、测试程序和按白名单生成的便携包。测试使用内存 SSE 流，不启动模拟服务器，不访问模型 API。源码中 `src/Probe.cs` 驱动循环，`Wire.cs` 负责传输与校验，`Media.cs` 生成与核验声画，`Report.cs` 统一判定，`Offline.cs` 提供模拟流。

开发者可额外传入 `-DesktopFixture` 构建独立的 `dist/DesktopFixture.exe`。该窗口仅做离线交互验收，不使用密钥，不联网。确认后有 5 秒可以取消。默认模拟首个视频请求被拒，勾选「模拟正常回传」可检查长明细。模拟程序不会放入便携包。

图标以矢量路径绘制，已内嵌在程序中。仅在修改图案后，才需要用 `powershell.exe -NoProfile -STA -File .\gui\MakeIcons.ps1` 重新生成两份 ICO；正常构建不依赖图形工具。

## 许可

源码和项目文档使用 [MIT](LICENSE)。十条英文数字录音来自 [Free Spoken Digit Dataset](https://github.com/Jakobovski/free-spoken-digit-dataset/tree/26eb9aaf76e81b692f806f9140c2d2777410d7a1)，录音及其改编、同步合成的样片另按 [CC BY-SA 4.0](assets/CC-BY-SA-4.0.txt) 授权。请保留[录音署名与改动说明](assets/NOTICE.md)。解码使用 Windows 自带组件，不捆绑第三方解码器。
