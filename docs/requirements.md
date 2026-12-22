# ModelHost 需求与里程碑

> 跨产品方案见 [../../docs/model-host-design.md](../../docs/model-host-design.md)，线协议见 [../../docs/contracts/model-host-protocol.md](../../docs/contracts/model-host-protocol.md)。

## M0 · 契约 + 骨架（进行中）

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
| MH-11 | 管理 UI / 权重下载 sha256 校验 / 模型仓 | ⬜ M1+ |
| MH-12 | `/v1/audio/transcriptions`（whisper.cpp / Qwen3 接入） | ⬜ M1 |
| MH-13 | `/v1/ext/rerank`、`/v1/ext/jobs`、TTS、非 OpenAI 云形状适配 | ⬜ M2 |
| MH-14 | 应用侧客户端 `SDemo.ModelHost.Client` 与 Planner/KB/Meeting/Agent 接入 | ⬜ M1 |

## 当前约束

- 本机无 GitHub 远端 `SDemo.ModelHost` 仓；当前为本地独立 git 仓。远端创建后由主仓登记 submodule 并 bump 指针。
- 本地 llama.cpp 混合运行时由官方 `llama-b13435-bin-win-openvino-2026.5.1-x64` + Vulkan `ggml-vulkan.dll` 组成；同一 build 的 Vulkan 官方包下载受限时脚本兼容单独的 Vulkan 后端 DLL。
- OpenVINO 后端实际设备由 `GGML_OPENVINO_DEVICE` 环境变量决定（`--device OPENVINO*` 需匹配），已做进别名配置 `--openvino-device`。
