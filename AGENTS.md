# AGENTS · sdemo.modelhost 子仓

> 路由文件。跨产品文档在 `../docs/`（相对本仓根）。

## 职责

统一模型能力网关（根级共享服务，与 `Kb/` 平级）：本地模型由它加载/推理，云端 Provider/Key 由它保存并转发；对外统一 OpenAI 兼容接口 + `/v1/ext/*`。应用只持 per-app token，不持模型凭证。

- 设计：[../docs/model-host-design.md](../docs/model-host-design.md)
- 线协议：[../docs/contracts/model-host-protocol.md](../docs/contracts/model-host-protocol.md)

## 现状（2026-12-23）

✅ **M0 完成 + M1 本地能力落地（构建 0 warning + 20 单测通过）**：
- 回环 HTTP（仅 `127.0.0.1`，拒绝非回环 Host）；`/v1/health` 免鉴权，其余 `/v1/*` 校验 Bearer per-app token。
- token 文件落 `%LOCALAPPDATA%\SDemo\Hub\apps\sdemo.modelhost\tokens\<appId>.token`，DB 只存 SHA-256；`--issue-token` 轮换后旧 token 立即失效。
- SQLite schema v3 存别名/ACL/Provider/审计；审计只记元数据，不记正文/Key；密钥 DPAPI 落 `secrets.dat`。
- 端点：`GET /v1/models`、`POST /v1/chat/completions`、`POST /v1/embeddings`、`POST /v1/ext/rerank`、`POST /v1/audio/transcriptions`（`json`/`text`/`verbose_json`）、`POST /v1/ext/asr/stream`（NDJSON 实时转写，整句 revision 覆盖）、`/v1/ext/jobs`（异步长音频/chat，取消/幂等/24h 保留）、`/v1/audio/speech`（云端 OpenAI 兼容 TTS / 本地 `mode=tts` 走 `llama-tts.exe`），云端 ASR 支持 `openai-compatible/deepseek-asr/volc-asr`（Volc v3 WebSocket 二进制帧）；管理 CLI：`--list-audit/--usage/--list-jobs/--verify-models/--admin-token/--models/--import-model/--download-model`；管理 Web UI：`/admin`（独立 `X-SDemo-Admin-Token`，`/v1/admin/*`）；本地模型仓 `models/models.json`（sha256 校验）。
- 本地 llama.cpp：子进程隔离 + 指定设备 + 启动就绪 + 崩溃重启 + 退出清理；模式 `chat/embedding/rerank/asr`（`--mmproj`/`--pooling`）；**同一二进制支持 OpenVINO（CPU/GPU/NPU，经 `GGML_OPENVINO_DEVICE` 选择）与 Vulkan（`--device Vulkan0`）**。
- 本地调度：按别名串行并发、优先级（chat > embedding/rerank > asr）、全局/单应用排队上限（429 `MODELHOST_BUSY`）、排队取消。
- 云端：OpenAI 兼容转发，强制 `X-SDemo-Cloud-Consent: confirmed`，失败不静默回退。
- 运行期文件 `%LOCALAPPDATA%\SDemo\Hub\apps\sdemo.modelhost.json`（hub-app schema + `apiBase/tokenDirectory/modelHostProtocolVersion`）。
- 未做：应用侧客户端与 Planner/KB/Meeting/Agent 接入、whisper.cpp ASR、云端 ASR 适配、`/v1/ext/jobs`、TTS、管理 UI；详见 [docs/requirements.md](docs/requirements.md) 与 [docs/modelhost-m1.md](docs/modelhost-m1.md)。

## 工程结构

| 工程 | 职责 | 依赖 |
| --- | --- | --- |
| `src/SDemo.ModelHost.Contracts` | 协议常量/错误码/DTO/路径/后端接口 | — |
| `src/SDemo.ModelHost.Storage` | SQLite schema 与仓储（token/provider/alias/ACL/audit） | Contracts + `Microsoft.Data.Sqlite` |
| `src/SDemo.ModelHost.Core` | 鉴权、别名解析、ACL、模型发现、DPAPI 密钥、token 文件签发 | Contracts + Storage |
| `src/SDemo.ModelHost.LocalRuntimes` | llama.cpp 子进程管理与转发 | Contracts |
| `src/SDemo.ModelHost.CloudProviders` | OpenAI 兼容云端转发 | Contracts + Core |
| `src/SDemo.ModelHost.Host` | 回环 HTTP、运行期文件、CLI、组合根、`ModelHostRuntimeLauncher` | 全部 |
| `src/SDemo.ModelHost.Manager` | 原生 WPF 管理台（进程内拉起服务，概览/别名/模型仓/任务/审计/用量） | 全部 |
| `tests/SDemo.ModelHost.Tests` | 网关/token/ACL/审计/密钥测试 | 全部 |

依赖方向单向：`Contracts ← Storage ← Core ← CloudProviders / Host`；`LocalRuntimes` 只依赖 `Contracts`。

## 运行时边界

- llama.cpp 运行时（OpenVINO + Vulkan）放在仓内 `runtimes\llama.cpp\win-x64-openvino-vulkan\`（gitignore），构建自动复制到 Host/Manager 输出目录；默认路径取 `AppContext.BaseDirectory\runtimes\...`，不再落 `%LOCALAPPDATA%`。
- 每个 `llama-server.exe` 启动随机 `--api-key`，ModelHost 内部带 Bearer 调用；其他软件不得直接调用本地模型（Meeting 已移除本地 whisper/qwen 直调回落，全部经 ModelHost）。

## 命令

```powershell
dotnet build SDemo.ModelHost.slnf -c Release
dotnet test  tests\SDemo.ModelHost.Tests\SDemo.ModelHost.Tests.csproj -c Release

pwsh tools\setup-llama-runtime.ps1   # 合并 OpenVINO + Vulkan 运行时到默认目录
```

## 铁律

1. **只监听回环**；任何 `/v1/*` 不得绕过 per-app token，appId 只从 token 来，不接受自报。
2. **不记正文/Key**：审计、日志、错误消息、`/v1/models` 不得出现 prompt/消息/音频/Key/敏感路径。
3. **本地/云端不静默切换**；云端别名没有 `X-SDemo-Cloud-Consent: confirmed` 必须 403。
4. **Key 只进 DPAPI `secrets.dat`**；SQLite 只存 secret 名。
5. **契约改动先改主仓 `docs/contracts/model-host-protocol.md`**，再同步所有调用方。
6. **本地引擎子进程隔离**：不把 llama.cpp 进程内嵌进 ModelHost 主进程。

## 必读

| 改什么 | 读 |
| --- | --- |
| 协议面 / 错误码 / 验收 | [../docs/contracts/model-host-protocol.md](../docs/contracts/model-host-protocol.md) |
| 边界与目录 / 分期 | [../docs/model-host-design.md](../docs/model-host-design.md) |
| 需求与待办 | [docs/requirements.md](docs/requirements.md) |
| M0 验证 | [docs/modelhost-m0.md](docs/modelhost-m0.md) |
| M1 验证 | [docs/modelhost-m1.md](docs/modelhost-m1.md) |
| 使用说明 / 运行时合并 | [README.md](README.md) |
