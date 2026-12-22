# ModelHost M0 验证记录（2026-12-22）

> 方案：[../../docs/model-host-design.md](../../docs/model-host-design.md) · 契约：[../../docs/contracts/model-host-protocol.md](../../docs/contracts/model-host-protocol.md)

## 构建与单测

- `dotnet build SDemo.ModelHost.slnf -c Release`：0 warning / 0 error。
- `dotnet test tests/SDemo.ModelHost.Tests/SDemo.ModelHost.Tests.csproj -c Release`：12/12 通过。
  覆盖：健康检查免鉴权、缺/错 token 401、非回环 Host 拒绝、`/v1/models` 按 ACL 过滤与 `owned_by/sdemo` 字段、越权 403 不触达后端、本地 chat OpenAI 形状与审计无正文、云端缺确认头 403、带确认头转发 upstream model、云端失败不回落本地、SSE 透传、错误能力/未知模型/未实现 501、token 轮换旧值失效、DPAPI 密钥读写往返。

## llama.cpp 合并运行时（OpenVINO + Vulkan）

运行时目录：`%LOCALAPPDATA%\SDemo\ModelHost\runtimes\llama.cpp\win-x64-openvino-vulkan\`

组装：官方 `llama-b13435-bin-win-openvino-2026.5.1-x64`（llama.cpp build 13435 / commit `0c93da0d7`）+ `ggml-vulkan.dll`（本机 `tools/llama-vulkan`，build 12464）。`tools/setup-llama-runtime.ps1` 自动复制并校验设备。

`llama-server.exe --list-devices` 同时列出：

```
Vulkan0: Intel(R) Graphics
OPENVINO0: GGML_OPENVINO_DEVICE=CPU - Intel(R) Core(TM) Ultra 7 365
OPENVINO1: GGML_OPENVINO_DEVICE=GPU - Intel(R) Graphics (iGPU)
OPENVINO2: GGML_OPENVINO_DEVICE=NPU (selected) - Intel(R) AI Boost (NPU 5010)
```

`llama-bench`（Qwen3-Reranker 0.6B Q4_K_M，pp16/tg8 单轮）：

| 后端设备 | pp16 t/s | tg8 t/s |
| --- | ---: | ---: |
| Vulkan0（iGPU） | 852.29 | 89.65 |
| OPENVINO2（NPU，`GGML_OPENVINO_DEVICE=NPU`） | 204.33 | 37.44 |
| OPENVINO1（GPU，`GGML_OPENVINO_DEVICE=GPU`） | 285.06 | 31.49 |
| OPENVINO0（CPU，`GGML_OPENVINO_DEVICE=CPU`） | 52.70 | 5.62 |

注意：OpenVINO 的实际设备由 `GGML_OPENVINO_DEVICE` 决定；`--device OPENVINO*` 必须与之匹配，否则 llama.cpp 报设备未选中。

## 端到端冒烟（ModelHost → llama-server OpenVINO+Vulkan 运行时）

- 本地别名：`chat.default`，模型 `gemma-4-E2B-it-Q4_K_M.gguf`（3.4 GB），`--device Vulkan0`，`--ctx 2048`，`--apps sdemo.agent`。
- `GET /v1/health` → 200 `{ok:true, appId:"sdemo.modelhost", protocolVersion:1}`。
- `GET /v1/models`（Bearer `sdemo.agent` token）→ `chat.default`，`owned_by:"sdemo.modelhost"`，`sdemo:{capabilities:["chat"],backend:"local"}`。
- `POST /v1/chat/completions`（`max_tokens:16`）→ 200，`choices[0].message.content == "pong"`，`system_fingerprint:"b13435-0c93da0d7"`，耗时约 33 秒（含 3.4 GB 模型冷启动首轮加载）。
- 退出后 llama-server 子进程随 ModelHost 关闭，无残留。

## 已知限制

- `ggml-vulkan.dll` 为 Vulkan 后端 DLL 独立组装（build 12464）；官方同 build（13435）Vulkan 包若可用，`tools/setup-llama-runtime.ps1 -VulkanPackageDir` 可直接替换为同 build 后端。如后续需要彻底同源，可在有 Vulkan SDK（glslc）的环境用 commit `0c93da0d7` 同时开启 `GGML_OPENVINO=ON` 与 `GGML_VULKAN=ON` 重建。
- OpenVINO 的 CPU/GPU/NPU 由每个 llama-server 子进程的 `GGML_OPENVINO_DEVICE` 固定，不能在同一进程内同时跑多个 OpenVINO 设备；但可与 Vulkan 同时出现在同一二进制并通过不同别名/子进程分别使用。
- 本地/云端 embedding 转发路径已实现，但本机暂未用真实 embedding GGUF 做端到端实机验证；语音（ASR/TTS）、rerank、异步 jobs 仍在 M1/M2。
