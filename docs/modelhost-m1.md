# ModelHost M1 验证记录（2026-12-23）

> 前置：[M0 验证](modelhost-m0.md) · 需求：[requirements.md](requirements.md)

## 本轮落地

1. **本地 embedding / rerank / ASR 三种新运行模式**
   - SQLite schema v3：`alias.local_mode`、`alias.local_mmproj_path`、`alias.local_pooling`、`audit.audio_seconds`；旧 v1/v2 库就地 `ALTER TABLE` 迁移。
   - `LlamaBackendInvoker` 按模式追加 llama-server 参数：`embedding -> --embedding`、`rerank -> --reranking`、`asr -> --mmproj <path> --jinja`（ASR 默认 ctx 8192）；`--pooling` 可选。
   - CLI：`--mode chat|embedding|rerank|asr`、`--mmproj`、`--pooling`。
2. **`POST /v1/ext/rerank`**
   - 校验 `model/query/documents/top_n/return_documents`，`documents` 字符串数组上限 512。
   - 后端按 Cohere/vLLM 形状调用；返回结果按 `relevance_score` 降序稳定排序，按 `top_n` 截断，`return_documents=true` 时补 `document.text`，透出 `usage.total_tokens`。
3. **`POST /v1/audio/transcriptions`**
   - 自实现 multipart/form-data 解析（`file`/`model`/`language`/`prompt`/`response_format`），WAV 头解析并计算时长。
   - 本地 ASR：把 WAV 打包成 OpenAI `input_audio` chat 请求发 llama-server，解析 `<asr_text>`/`language`（含 `reasoning_content`）并剥控制符/围栏。
   - 支持默认 `{text}`、`text/plain`、`verbose_json`（`task/language/duration/segments`）；非法 WAV 返回 400。
4. **本地调度器 `LocalRequestScheduler`**
   - 按别名并发上限（默认 1）、优先级（chat 0 < embedding/rerank 1 < asr 2）与 FIFO 稳定排序。
   - 全局排队上限 64、单应用排队上限 8，满时 429 `MODELHOST_BUSY`；排队期间取消会移除 waiter 并释放配额。
   - Host 在本地 chat/embeddings/rerank/asr 调用前统一经调度器；流式写入中断时取消上游请求。

## 构建与单测

- `dotnet build SDemo.ModelHost.slnf -c Release --no-restore`：0 warning / 0 error。
- `dotnet test tests/SDemo.ModelHost.Tests/SDemo.ModelHost.Tests.csproj -c Release`：**20/20 通过**。
  新增：embeddings 转发与审计、rerank 归一化/排序/`top_n`/`return_documents`、ASR multipart → `input_audio` → `verbose_json` 与审计无音频、非法 WAV 400、v1 库迁移到 v3、调度器优先级/队满 429/取消释放。

## 实机冒烟（ModelHost → 混合 llama.cpp 运行时，Vulkan0）

- **rerank**：`Qwen3-Reranker-0.6B Q4_K_M`；`POST /v1/ext/rerank`（`top_n=2, return_documents=true`）返回排序后的 `index=2/0`、`document.text`、`usage.total_tokens=26`。
- **embedding**：同类模型加 `--pooling mean`；`POST /v1/embeddings` 对 `["你好","world"]` 返回 2 条向量、`usage.total_tokens=2`。
  - 注意：Qwen3-Reranker 的 GGUF 默认 pooling 为 `rank`，llama.cpp 对 `/v1/embeddings` 会报 “Pooling type 'rank' does not produce embeddings”；真实 embedding 模型按其默认 pooling，特殊模型才需 `--pooling mean`。
- **ASR**：`Qwen3-ASR-0.6B Q8_0 + mmproj BF16`，输入 `Apps/Meeting/.artifacts/audio/meeting-zh.wav`（约 90 秒），`POST /v1/audio/transcriptions`（`response_format=verbose_json`）返回完整中文转写文本；首次含模型加载约数秒，转写单次约 4 秒。

## 实时转写流（2026-12-23 追加）

- 新增 `POST /v1/ext/asr/stream`（NDJSON；契约见主仓 `docs/contracts/model-host-protocol.md` §5.3）。
- 请求：`start`（model/language/prompt/sampleRate=16000/channels=1/bits=16）→ 多个 `audio`（base64 PCM s16le）→ `end`；响应逐行 flush：`ready` / `partial` / `final` / `error` / `done`。
- 算法：按句累积 PCM；首次 2 秒出字、之后每约 1.5 秒用整句重跑 ASR（上下文随整句增长），文本变化即发 `partial`（整句替换 + `stableText` 公共前缀）；静音 ≥1.1 秒或 15 秒上限时做定稿 `final` 并进入下一句；`end` 强制定稿。
- 实机（Vulkan0 + Qwen3-ASR 0.6B，输入 `meeting-zh.wav` 前 7 秒分片）：输出同一 `u1` 的 revision 1→4 逐步修订，例如
  `我们先过一下本周的。` → `我们先过一下本周的三件事。` → `…第一件是发布窗口。` → `我们先过一下本周的三件事：第一件是发布窗口，运维。`，最后 `final` 定稿含“运维提出”，`done` 结束。
- Meeting 已接入：`ModelHostAsrProvider`（同步整文件 + 实时流）、`DualTrackRecorder` 麦克风轨实时 PCM tap、`RecordingCoordinator` 同句修订快照、`RecordPanel` 边说边显示；停录后仍走 ModelHost `/v1/audio/transcriptions` 整场落库。

## 已知限制

- 同步音频转写仅支持 WAV；`/v1/ext/jobs` 长任务见 [modelhost-m2.md](modelhost-m2.md)。
- 云端 ASR 转发与非 OpenAI 形状（`deepseek-asr`/`volc-asr`）未接。
- 流式请求的调度槽位在收到上游响应头后释放（llama-server 自身有 slot 队列兜底），非流式请求覆盖完整推理耗时。
- 本机无 GitHub 远端 `SDemo.ModelHost` 仓，仍为本地 git 仓。
