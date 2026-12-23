# SDemo ModelHost

统一模型能力网关：本地模型由 ModelHost 加载/推理，云端 Provider/Key 由 ModelHost 保存并转发；对外统一提供 OpenAI 兼容接口 + `/v1/ext/*`。

- 设计：[../docs/model-host-design.md](../docs/model-host-design.md)
- 线协议：[../docs/contracts/model-host-protocol.md](../docs/contracts/model-host-protocol.md)
- 工作区入口：[AGENTS.md](AGENTS.md)

## 当前状态（M0 + M1 本地能力）

- 回环 HTTP（仅 `127.0.0.1`，拒绝非回环 Host）
- per-app Bearer token（SHA-256 存库、文件落 `%LOCALAPPDATA%\SDemo\Hub\apps\sdemo.modelhost\tokens\`，支持轮换）
- SQLite 别名 / ACL / Provider / 审计（`%APPDATA%\SDemo\ModelHost\modelhost.db`，不存正文与 Key）
- `GET /v1/models`（按 appId 过滤，带 `sdemo.capabilities/backend`）
- `POST /v1/chat/completions`（本地 llama.cpp + 云端 OpenAI 兼容转发；支持 SSE 透传）
- `POST /v1/embeddings`（本地 embedding 模式 / 云端 OpenAI 兼容转发）
- `POST /v1/ext/rerank`（Cohere/vLLM 形状；本地 llama.cpp `--reranking` / 云端转发；按分数降序、`top_n`、`return_documents`）
- `POST /v1/audio/transcriptions`（multipart；本地 Qwen3-ASR：llama.cpp + `--mmproj` / `input_audio`；云端：OpenAI 兼容转发 / `deepseek-asr` 形状归一化；支持 `json` / `text` / `verbose_json`）
- `POST /v1/ext/asr/stream`（NDJSON 实时转写：16k 单声道 s16le PCM 分片进、`partial` 整句修订 + `stableText` + `final` 出；同句随上下文不断重转覆盖）
- `/v1/ext/jobs` 异步任务（长音频按静音切 8–30s 窗口逐段转写带进度/取消；chat.completions 异步生成；幂等键、appId 隔离、终态保留 24h）
- `POST /v1/audio/speech`（TTS：云端 OpenAI 兼容 speech 别名转发，强制确认头；本地 `--mode tts` 拉起 `llama-tts.exe` 输出 WAV，当前仅 `response_format=wav`）
- 本地 llama.cpp 子进程隔离、启动就绪探测、崩溃后重启、退出清理；本地别名支持 `chat / embedding / rerank / asr` 模式
- 本地请求调度：按别名串行并发、优先级（chat > embedding/rerank > asr）、单应用/全局排队上限（429 `MODELHOST_BUSY`）、排队取消
- 云端别名强制 `X-SDemo-Cloud-Consent: confirmed`，失败不静默回退
- 密钥 DPAPI（CurrentUser）加密到 `%LOCALAPPDATA%\SDemo\ModelHost\secrets.dat`
- 运行期文件 `%LOCALAPPDATA%\SDemo\Hub\apps\sdemo.modelhost.json`（hub-app schema + `apiBase`/`tokenDirectory`/`modelHostProtocolVersion`）
- `volc-asr` 已支持 v3 WebSocket 二进制帧（`--provider-kind volc-asr`，`--base-url` 可填 `wss://openspeech.bytedance.com/api/v3/sauc/bigmodel_async` 或根域名）
- 管理 CLI：`--list-audit [N]`、`--usage [days]`、`--list-jobs`、`--verify-models`（本地模型/mmproj/模型仓清单 sha256）、`--admin-token`、`--models`、`--import-model`、`--download-model`
- 管理 Web UI：启动后打开 `http://127.0.0.1:<port>/admin`（或 `SDemo.ModelHost --open-admin` 自动打开浏览器），粘贴管理员 token（`--admin-token` 打印，落 `%LOCALAPPDATA%\SDemo\ModelHost\admin.token`）；启动日志会同时输出管理台地址与 token 文件路径；展示别名/ACL、模型仓清单、30 天用量、异步任务、最近审计
- **原生 WPF 管理台**：`SDemo.ModelHost.Manager.exe`（`src\SDemo.ModelHost.Manager\bin\Release\net10.0-windows10.0.19041.0\`）；启动即拉起 ModelHost 服务并显示窗口：概览（地址/token/目录/计数）、别名与 ACL、模型仓（可一键校验 sha256）、异步任务、最近审计、30 天用量；支持刷新、复制管理员 token、打开浏览器管理台；关闭窗口即停服务并回收 llama.cpp 子进程
- 本地模型仓：`%LOCALAPPDATA%\SDemo\ModelHost\models\models.json`（sha256/size/可选 url/mmproj）；`--import-model <id> --file <文件> [--sha256 ...] [--url ...] [--mmproj-file ...]` 导入并校验；`--download-model <id>` 按 url 下载到临时文件并校验 sha256 后落地

## 构建与测试

```powershell
dotnet build SDemo.ModelHost.slnf -c Release
dotnet test tests\SDemo.ModelHost.Tests\SDemo.ModelHost.Tests.csproj -c Release
```

## 合并的 llama.cpp 运行时（OpenVINO + Vulkan 同一二进制）

运行时随软件一起分发，不再放到 `%LOCALAPPDATA%` 外部目录：

- 仓内源目录：`ModelHost\runtimes\llama.cpp\win-x64-openvino-vulkan\`（被 `.gitignore` 忽略，大文件不进 git）
- 构建时由 `Directory.Build.targets` 自动复制到 Host / Manager 输出目录：
  `src\SDemo.ModelHost.Host\bin\Release\net10.0\runtimes\llama.cpp\win-x64-openvino-vulkan\` 与
  `src\SDemo.ModelHost.Manager\bin\Release\net10.0-windows10.0.19041.0\runtimes\llama.cpp\win-x64-openvino-vulkan\`
- ModelHost 只从自身软件目录的 `runtimes\` 启动 `llama-server.exe` / `llama-tts.exe`；每个子进程都带随机 `--api-key`，只有 ModelHost 持密钥转发，其他软件不能直接调用本地模型端口。

把官方 OpenVINO 发行包与 Vulkan 后端 DLL 合到仓内运行时目录即可让一个 `llama-server.exe` 同时列出 `Vulkan0` 与 `OPENVINO0/1/2`（已验证 `--list-devices` 和各后端 `llama-bench` 推理）：

```powershell
pwsh tools\setup-llama-runtime.ps1 `
  -OpenVinoPackage "C:\Users\...\llama-b13435-bin-win-openvino-2026.5.1-x64" `
  -VulkanPackageDir "C:\Users\...\llama-b13435-bin-win-vulkan-x64"
```

若手头只有单独 `ggml-vulkan.dll`，可传 `-VulkanBackendDll <路径>`（脚本默认也会找 `C:\SDemo\tools\llama-vulkan\ggml-vulkan.dll`）。

设备选择规则（llama.cpp 行为）：

- Vulkan：`--device Vulkan0`（可多卡 `Vulkan0,Vulkan1`）
- OpenVINO：`--device OPENVINO0|1|2`，同时必须用环境变量 `GGML_OPENVINO_DEVICE=CPU|GPU|NPU` 指定实际设备（否则会与当前选中的 OpenVINO 设备不匹配）

ModelHost 的别名配置把两者分开：`--device Vulkan0` 不设 OpenVINO 环境变量；`--device OPENVINO2 --openvino-device NPU` 会为该子进程设置 `GGML_OPENVINO_DEVICE=NPU`。同一 ModelHost 可同时配 `chat.vulkan` 与 `chat.npu` 两个别名，各自拉起一个 llama-server 子进程。

## 启动与配置

```powershell
$exe = "src\SDemo.ModelHost.Host\bin\Release\net10.0\SDemo.ModelHost.exe"

# 1) 注册本地别名（Vulkan / OpenVINO 设备任选；模型换成你的 GGUF）
& $exe --add-local-alias chat.default `
  --model "D:\models\Qwen3-4B-Q4_K_M.gguf" `
  --device Vulkan0 --ctx 8192 --apps sdemo.agent,sdemo.planner,sdemo.kb

# 或走 OpenVINO NPU/GPU（同一个运行时目录，不用换二进制）
& $exe --add-local-alias chat.npu `
  --model "D:\models\Qwen3-4B-Q4_K_M.gguf" `
  --device OPENVINO2 --openvino-device NPU --ctx 8192 --apps sdemo.agent

# 本地 embedding / rerank（--mode 决定 llama-server 启动参数；--pooling 仅在模型默认 pooling 不适配时指定）
& $exe --add-local-alias embed.default `
  --mode embedding --model "D:\models\bge-m3-Q8_0.gguf" --device Vulkan0 `
  --apps sdemo.kb

& $exe --add-local-alias rerank.default `
  --mode rerank --model "D:\models\Qwen3-Reranker-0.6B-Q8_0.gguf" --device Vulkan0 `
  --apps sdemo.kb

# 本地 ASR（Qwen3-ASR 需要主 GGUF + mmproj；--ngl 默认 99，可按机器调整）
& $exe --add-local-alias asr.local `
  --mode asr --model "D:\models\Qwen3-ASR-0.6B-Q8_0.gguf" `
  --mmproj "D:\models\mmproj-Qwen3-ASR-0.6B-BF16.gguf" `
  --device Vulkan0 --ctx 8192 --apps sdemo.meeting --timeout 300

# 2) 注册云端 OpenAI 兼容别名（Key 经 DPAPI 加密）
& $exe --add-cloud-alias chat.cloud `
  --base-url "https://api.deepseek.com/v1" --upstream-model "deepseek-chat" `
  --api-key "sk-..." --apps sdemo.planner,sdemo.kb

& $exe --list-aliases
& $exe --tokens

# 3) 启动
& $exe
```

首次启动会给白名单应用各签发 token 文件；`--issue-token <appId>` 可单独签发/轮换，`--remove-alias <id>` 删除别名。

本地模式说明：

- `chat`：`/v1/chat/completions`
- `embedding`：llama-server 加 `--embedding`；部分 reranker/特殊模型默认 pooling 为 `rank`，用于 embedding 时加 `--pooling mean`
- `rerank`：llama-server 加 `--reranking`，走 `POST /v1/ext/rerank`
- `asr`：llama-server 加 `--mmproj <音频投影> --jinja`，ModelHost 把 WAV 包成 `input_audio` 调 `/v1/chat/completions`，对外暴露 `POST /v1/audio/transcriptions`

客户端调用：

```text
Authorization: Bearer <token>
POST http://127.0.0.1:<port>/v1/chat/completions
POST http://127.0.0.1:<port>/v1/embeddings
POST http://127.0.0.1:<port>/v1/ext/rerank
POST http://127.0.0.1:<port>/v1/audio/transcriptions   # multipart/form-data
GET  http://127.0.0.1:<port>/v1/models
```

云端别名必须额外带 `X-SDemo-Cloud-Consent: confirmed`。响应带 `X-SDemo-Request-Id`，供应用侧对账。
