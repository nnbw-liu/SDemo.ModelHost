# SDemo ModelHost

统一模型能力网关：本地模型由 ModelHost 加载/推理，云端 Provider/Key 由 ModelHost 保存并转发；对外统一提供 OpenAI 兼容接口 + `/v1/ext/*`。

- 设计：[../docs/model-host-design.md](../docs/model-host-design.md)
- 线协议：[../docs/contracts/model-host-protocol.md](../docs/contracts/model-host-protocol.md)
- 工作区入口：[AGENTS.md](AGENTS.md)

## 当前状态（M0 骨架）

- 回环 HTTP（仅 `127.0.0.1`，拒绝非回环 Host）
- per-app Bearer token（SHA-256 存库、文件落 `%LOCALAPPDATA%\SDemo\Hub\apps\sdemo.modelhost\tokens\`，支持轮换）
- SQLite 别名 / ACL / Provider / 审计（`%APPDATA%\SDemo\ModelHost\modelhost.db`，不存正文与 Key）
- `GET /v1/models`（按 appId 过滤，带 `sdemo.capabilities/backend`）
- `POST /v1/chat/completions`（本地 llama.cpp + 云端 OpenAI 兼容转发；支持 SSE 透传）
- `POST /v1/embeddings`（同一通路的本地/云端转发）
- 本地 llama.cpp 子进程隔离、启动就绪探测、崩溃后重启、退出清理
- 云端别名强制 `X-SDemo-Cloud-Consent: confirmed`，失败不静默回退
- 密钥 DPAPI（CurrentUser）加密到 `%LOCALAPPDATA%\SDemo\ModelHost\secrets.dat`
- 运行期文件 `%LOCALAPPDATA%\SDemo\Hub\apps\sdemo.modelhost.json`（hub-app schema + `apiBase`/`tokenDirectory`/`modelHostProtocolVersion`）
- `/v1/audio/speech`、`/v1/audio/transcriptions`、`/v1/ext/rerank`、`/v1/ext/jobs` 暂返回 501 / 未实现

## 构建与测试

```powershell
dotnet build SDemo.ModelHost.slnf -c Release
dotnet test tests\SDemo.ModelHost.Tests\SDemo.ModelHost.Tests.csproj -c Release
```

## 合并的 llama.cpp 运行时（OpenVINO + Vulkan 同一二进制）

ModelHost 默认使用：

```
%LOCALAPPDATA%\SDemo\ModelHost\runtimes\llama.cpp\win-x64-openvino-vulkan\
```

把官方 OpenVINO 发行包与 Vulkan 后端 DLL 合到同一目录即可让一个 `llama-server.exe` 同时列出 `Vulkan0` 与 `OPENVINO0/1/2`（已验证 `--list-devices` 和各后端 `llama-bench` 推理）：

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

客户端调用：

```text
Authorization: Bearer <token>
POST http://127.0.0.1:<port>/v1/chat/completions
POST http://127.0.0.1:<port>/v1/embeddings
GET  http://127.0.0.1:<port>/v1/models
```

云端别名必须额外带 `X-SDemo-Cloud-Consent: confirmed`。响应带 `X-SDemo-Request-Id`，供应用侧对账。
