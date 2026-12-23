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

## 仍待做

- TTS `/v1/audio/speech`（当前 501）。
- 管理 UI / 模型仓 / 权重下载 sha256 校验。
- 云端 ASR 转发与非 OpenAI 形状适配（`deepseek-asr`/`volc-asr`）。
