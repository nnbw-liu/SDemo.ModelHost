# ModelHost M2 验证记录（2026-12-23）

## `/v1/ext/jobs` 异步任务（已落地）

- 存储：SQLite schema v4 新增 `job` 表（状态/进度/错误/输入与结果文件路径/幂等键/token/audio_seconds/时间/过期）；输入与结果 JSON 文件落 `%LOCALAPPDATA%\SDemo\ModelHost\jobs\`。
- 创建 `POST /v1/ext/jobs`：
  - multipart `kind=audio.transcription`：`model`、`file`（16 kHz/单声道/16-bit WAV）、`language`/`prompt`；返回 `202` 任务对象；`Idempotency-Key` 同 app 幂等重放返回 `200` 旧任务。
  - JSON `kind=chat.completions`：`{model, request}`，`request.stream=true` 拒绝（400 `MODELHOST_UNSUPPORTED_FEATURE`）；云端别名要求 `X-SDemo-Cloud-Consent: confirmed`。
- 查询 `GET /v1/ext/jobs/{id}`、取消 `POST /v1/ext/jobs/{id}/cancel`：按创建 appId 隔离，他人/不存在返回 404 `MODELHOST_JOB_NOT_FOUND`；终态保留 24h 后清理输入/结果/元数据文件。
- 执行：
  - 长音频按静音切口切成 8–30 秒窗口（无静音 30 秒硬切），逐窗口调 Qwen3-ASR（`input_audio`），进度 `0.05..0.95` 持续更新，窗口间可取消；结果 `{text,language,duration,segments[{id,start,end,text}]}`。
  - chat 任务复用本地/云端转发；结果保存标准 OpenAI 响应；任务完成/失败/取消均写审计（不记正文/音频）。
  - 启动时把上次未完成 queued/running 任务标记 failed（`MODELHOST_BACKEND_UNAVAILABLE`）。
- 单测：22/22 通过（新增异步 chat 幂等重放 + app 隔离；异步音频转写分段结果）。
- 实机：`meeting-zh.wav`（约 90 秒）提交 `audio.transcription`，Vulkan0 + Qwen3-ASR 0.6B 跑至 `succeeded`，progress=1，13 个 segments，text 约 346 字。

## TTS 与管理面 CLI（2026-12-23 追加）

- `POST /v1/audio/speech`：支持云端 `capability=speech` 的 OpenAI 兼容别名转发（标准 JSON 字段直通、强制 `X-SDemo-Cloud-Consent: confirmed`、二进制音频响应回传原 Content-Type、审计记录字节数）；本地别名返回 501 `MODELHOST_NOT_IMPLEMENTED`。
- 管理 CLI：
  - `--list-audit [N]` 最近审计元数据（不含正文/音频）
  - `--usage [days]` 按 app/别名汇总调用数、tokens、audio 秒、字节数、费用（null）
  - `--list-jobs` 异步任务列表与状态/过期时间
  - `--verify-models` 校验本地模型/mmproj 存在性并输出 sha256
- 单测：24/24 通过（新增云端 TTS 确认头/转发/审计、本地 TTS 501）。

## 云端 ASR 转发与形状适配（2026-12-23 追加）

- Provider 增加 `kind`：`openai-compatible`（默认）/`deepseek-asr`/`volc-asr`；CLI `--add-cloud-alias --provider-kind ...`。
- `/v1/audio/transcriptions` 云端别名（`capability=asr`）：
  - 必须带 `X-SDemo-Cloud-Consent: confirmed`；缺头 403。
  - `openai-compatible`：ModelHost 重组 multipart（`file` + 上游 `model` + `response_format=verbose_json` + language/prompt）POST 到 `{baseUrl}/audio/transcriptions`，把响应归一化为请求的 `json`/`text`/`verbose_json`。
  - `deepseek-asr`：只发 `file` 到 `{baseUrl}/v1/tools/asr`（baseUrl 已含 `/v1` 则 `/tools/asr`），解析 `{request_id,text,duration_ms}` 归一化为单一 segment + duration；language 取请求 hint/unknown。
  - `volc-asr` 返回 501（WebSocket 形状待接）。
- 单测：**26/26 通过**（新增 OpenAI 兼容云端 ASR 确认头/转发/归一化/审计；DeepSeek ASR 形状归一化）。

## 管理 Web UI 与本地模型仓（2026-12-23 追加）

- 管理 token：`%LOCALAPPDATA%\SDemo\ModelHost\admin.token`（首次启动生成，ACL 仅当前用户；`--admin-token` 打印）；与 per-app token 完全分离。
- Web UI：`GET /admin`（仅回环、内联 HTML/JS，无外部资源）；`X-SDemo-Admin-Token` 鉴权调用 `/v1/admin/overview`（别名/ACL/provider/30 天用量/任务）、`/v1/admin/audit`、`/v1/admin/jobs`、`/v1/admin/models`。
- 模型仓：`%LOCALAPPDATA%\SDemo\ModelHost\models\models.json`；`--import-model <id> --file <path> [--sha256 <hex>] [--url <url>] [--mmproj-file <path>] [--mmproj-sha256 <hex>]` 复制到模型目录并校验/写清单；`--download-model <id>` 按清单 url 下载到临时文件、校验 sha256 后落地；`--verify-models` 同时校验清单与本地别名文件。
- 单测：**28/28 通过**（新增管理页/管理 API 独立 token 鉴权；模型仓导入/校验/篡改检测）。

## 运行时内置与本地模型独占（2026-12-23 追加）

- llama.cpp 混合运行时从 `%LOCALAPPDATA%\SDemo\ModelHost\runtimes\...` 迁入 ModelHost 仓内 `runtimes\llama.cpp\win-x64-openvino-vulkan\`，由 `Directory.Build.targets` 自动复制到 Host / Manager 构建输出 `runtimes\...`；`ModelHostPaths.DefaultLlamaRuntimeDirectory` 改为 `AppContext.BaseDirectory\runtimes\...`，旧别名记录若指向不存在的旧目录会自动回落到随包运行时。
- 本地 `llama-server.exe` 启动追加随机 `--api-key`，健康检查与推理请求统一带 Bearer；其他软件无法直接调用本地模型端口。
- Meeting 移除本地模型直调路径：`MeetingHost.CreateRecordingProvider` 只返回 `ModelHostAsrProvider`（ModelHost 不可用时明确报错，不再回落 Qwen3-ASR/whisper）；CLI 的本地引擎（whisper/qwen3/chat-audio）也拒绝并提示 `--engine modelhost`。
- 冒烟：使用构建输出内的随包运行时（Vulkan0 + chat.default）完成 `/v1/chat/completions`，返回 `ok`，冷启动总耗时约 24.6s。

## 原生 WPF 管理台（2026-12-23 追加）

- 新增 `src/SDemo.ModelHost.Manager`（`net10.0-windows10.0.19041.0` / `UseWPF`），输出 `SDemo.ModelHost.Manager.exe`。
- 进程内通过 `ModelHostRuntimeLauncher` 拉起完整服务（SQLite/token/运行时/回环 HTTP/运行期文件），无需先开 CLI；关闭窗口停服务、删运行期文件、回收 llama.cpp 子进程。
- 界面：左侧导航「概览 / 别名与 ACL / 模型仓 / 异步任务 / 最近审计 / 用量汇总」；数据来自 Store/模型仓实时读取；支持刷新、复制管理员 token、打开浏览器管理台、模型仓一键 sha256 校验。
- `deploy/app.json` 入口改为 `payload\SDemo.ModelHost.Manager.exe`（CLI 可执行 `SDemo.ModelHost.exe` 仍保留）。
- 构建 0 warning / 0 error；冒烟启动进程存活验证通过（本机窗口正常拉起）。

## Volc ASR 与本地 TTS（2026-12-23 追加）

- `volc-asr`（Provider `kind=volc-asr`）：
  - WebSocket v3 二进制帧协议（大端 header/sequence/payload size；gzip JSON full client + 音频分片，最后一片负序号），`VolcAsrProtocol` 可独立单测帧编解码。
  - 鉴权头 `X-Api-Key` / `X-Api-Resource-Id`（`alias.upstreamModel` 以 `volc.` 开头则使用，否则默认 `volc.seedasr.sauc.duration`）/ `X-Api-Request-Id` / `X-Api-Sequence: -1`。
  - 音频按 200 ms（6400 bytes）分片发送；解析 full server response 的 `result.text` 与 `utterances` 归一化为 OpenAI verbose_json；错误帧转 `MODELHOST_BACKEND_ERROR`。
  - `/v1/audio/transcriptions` 要求 16k 单声道 16-bit WAV，自动提取 PCM 送火山。
- 本地 TTS：
  - 本地别名 `--mode tts --model <tts gguf> [--mmproj <mmproj>] [--tts-lang zh] [--tts-voice <音色>]`，schema v5 增加 `local_tts_lang/local_tts_voice`。
  - `/v1/audio/speech` 本地分支拉起 `llama-tts.exe -m ... [-mm ...] -p <input> -o <temp.wav> [--device ...] [-ngl ...] [--tts-voice] [--tts-lang]`，返回 `audio/wav`；仅支持 `response_format=wav`（默认），其他返回 400 `MODELHOST_UNSUPPORTED_FEATURE`。
  - 超时/取消会杀掉 llama-tts 子进程并清理临时 WAV；`voice` 请求字段可覆盖别名的 `--tts-voice`。
- 单测：**32/32 通过**（新增 Volc 帧头/负序号/gzip/服务端帧与错误帧解析；宿主 Volc 适配器 PCM 归一化；本地 TTS 非 wav 拒绝与运行时缺失 503）。
- 说明：本机无 TTS 模型权重，本地 TTS 未实测生成音频；Volc ASR 未使用真实 Key 联网实测，已用协议/宿主单测覆盖。
