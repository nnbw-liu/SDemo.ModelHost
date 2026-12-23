# ModelHost 需求与里程碑

> 跨产品方案见 [../../docs/model-host-design.md](../../docs/model-host-design.md)，线协议见 [../../docs/contracts/model-host-protocol.md](../../docs/contracts/model-host-protocol.md)。

## M0 · 契约 + 骨架（✅ 完成）

| 编号 | 项 | 状态 |
| --- | --- | --- |
| MH-00 | 根级 `ModelHost/` 仓 + `Contracts/Storage/Core/LocalRuntimes/CloudProviders/Host/Tests` 结构 + `.slnf` | ✅ |
| MH-01 | 回环 HTTP + per-app Bearer token + token 文件签发/轮换 + ACL 白名单 | ✅ |
| MH-02 | 运行期文件 `sdemo.modelhost.json`（hub-app schema + `apiBase/tokenDirectory/modelHostProtocolVersion`） | ✅ |
| MH-03 | SQLite 配置/别名/Provider/审计；密钥 DPAPI `secrets.dat`；审计绝不记正文 | ✅ |
| MH-04 | `GET /v1/models` 按 appId 过滤 + `sdemo.capabilities/backend` | ✅ |
| MH-05 | `POST /v1/chat/completions`（本地 llama.cpp 子进程 + 云端 OpenAI 兼容转发 + SSE 透传） | ✅ |
| MH-06 | `POST /v1/embeddings`（本地/云端同一通路） | ✅ |
| MH-07 | 本地运行时：同一 llama.cpp 二进制同时支持 OpenVINO（CPU/GPU/NPU）与 Vulkan；按别名选择设备 | ✅ |
| MH-08 | 云端显式确认头 `X-SDemo-Cloud-Consent: confirmed`；缺头 403；失败不静默回退 | ✅ |
| MH-09 | 统一错误信封 + `X-SDemo-Request-Id` + 错误码映射 | ✅ |
| MH-10 | 本地运行时管理脚本 `tools/setup-llama-runtime.ps1`（合并 OpenVINO + Vulkan） | ✅ |

## M1 · 本地能力补齐（ModelHost 侧 ✅，应用接入进行中）

| 编号 | 项 | 状态 |
| --- | --- | --- |
| MH-12 | `/v1/audio/transcriptions`（Qwen3-ASR via llama.cpp + `--mmproj`，multipart，`verbose_json` 带 segments） | ✅ |
| MH-12b | `POST /v1/ext/asr/stream`（NDJSON 实时转写流：PCM 分片进，同句 `partial` 上下文重转修订 + `stableText`，静音/15s 定稿 `final`） | ✅ |
| MH-13 | `/v1/ext/rerank`（Cohere/vLLM 形状；本地 `--reranking` / 云端转发；分数降序、`top_n`、`return_documents`） | ✅ |
| MH-15 | 本地别名模式：`chat / embedding / rerank / asr`；`--pooling` 可选；schema v3 迁移（v1/v2 就地补列） | ✅ |
| MH-16 | 本地请求调度：按别名并发上限、优先级（chat > embedding/rerank > asr）、单应用/全局排队上限、429 `MODELHOST_BUSY`、取消排队项 | ✅ |
| MH-17 | 审计补充 `audio_seconds`；ASR/rerank/embedding 均记 token/音频秒数与字节数，不记正文/音频 | ✅ |
| MH-14 | 应用侧客户端 `SDemo.ModelHost.Client` 与 Planner/KB/Meeting/Agent 接入 | ⬜ 进行中 |
| MH-18 | 本地 ASR 支持 whisper.cpp 后端（当前仅 Qwen3-ASR via llama.cpp） | ⬜ |
| MH-19 | 云端 ASR 转发：OpenAI 兼容 multipart 转发 + `deepseek-asr` 形状归一化 | ✅ |
| MH-19b | `volc-asr` WebSocket v3 形状适配（系统二进制帧 + gzip + 分片 + utterances） | ✅ |
| MH-20 | `/v1/ext/jobs` 异步长任务（audio.transcription / chat.completions；取消、幂等键、24h 保留、进度、appId 隔离） | ✅ |
| MH-21 | TTS `/v1/audio/speech`：云端 OpenAI 兼容转发 + 本地 `mode=tts`（`llama-tts.exe` 生成 WAV，`--tts-lang`/`--tts-voice`） | ✅ |
| MH-22 | 管理面：CLI 审计/用量/任务/模型校验 + 管理 Web UI（`/admin` + `/v1/admin/*`）+ 原生 WPF 管理台 `SDemo.ModelHost.Manager`（进程内拉起服务） | ✅ |
| MH-23 | 本地模型仓：`models/models.json` sha256 清单、`--import-model` 校验导入、`--download-model` 下载校验 | ✅ |

## 当前约束

- 本机无 GitHub 远端 `SDemo.ModelHost` 仓；当前为本地独立 git 仓。远端创建后由主仓登记 submodule 并 bump 指针。
- 本地 llama.cpp 混合运行时由官方 `llama-b13435-bin-win-openvino-2026.5.1-x64` + Vulkan `ggml-vulkan.dll` 组成；运行时随软件放在仓内 `runtimes/` 并由构建复制到 Host/Manager 输出 `runtimes/`，不再使用 `%LOCALAPPDATA%\SDemo\ModelHost\runtimes`；每个本地 llama-server 启动带随机 `--api-key`，只允许 ModelHost 自身转发。
- OpenVINO 后端实际设备由 `GGML_OPENVINO_DEVICE` 环境变量决定（`--device OPENVINO*` 需匹配），已做进别名配置 `--openvino-device`。
- 同步 ASR 当前只接受 WAV（`RIFF/WAVE`）；长音频请等 M2 的 `/v1/ext/jobs` 或由调用方切片。
