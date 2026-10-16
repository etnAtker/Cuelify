# 开发指南

本文件负责环境、依赖、命令、发布与资源来源。完整入口见[文档索引](README.md)；源码仓库中的产品契约、架构和 Agent 工作方式见 [Agent 专用索引](agents/README.md)。

## 环境与结构

使用 Windows x64 和 `global.json` 指定的 .NET SDK 10.0.301，可在 Rider 开发。测试中的媒体集成用例要求 `ffmpeg.exe`、`ffprobe.exe` 在 PATH，并使用 Windows PowerShell 验证进程取消。

| 项目 | 职责 |
| --- | --- |
| `src/Cuelify.Core` | 媒体接口、分片规划、时间轴、cue 构建、提示词与对齐、SRT 序列化 |
| `src/Cuelify.Infrastructure` | Process/FFmpeg、Silero、ElevenLabs、HTTP 翻译、本地 Vulkan、原子存储与业务编排 |
| `src/Cuelify.Desktop` | Avalonia 单窗口、Fluent 资源、MVVM、主密码解锁与会话凭据、配置与文件对话框 |
| `tests/Cuelify.Tests` | 纯逻辑、fake HTTP、真实 FFmpeg 集成和本地引擎参数/证据判定 |
| `tests/Cuelify.Desktop.Tests` | 配置、命令、取消/关闭、导出和 headless XAML 测试 |

核心与 Infrastructure 为 net10.0 类库；桌面为 net10.0-windows / win-x64。固定依赖包括 Avalonia 11.3.12、CommunityToolkit.Mvvm 8.4.2、ONNX Runtime 1.30.0。版本以项目文件和依赖锁文件为准。

## 数据流与约束

识别、翻译、缓存和桌面状态的实现说明统一在[当前架构](agents/architecture.md)维护；不可破坏的时间轴、输出与凭据契约在[产品范围](agents/product.md)维护。修改这些部分时同步相关测试，不另造处理管线。

## 构建与测试

以下命令按改动内容和风险选择，在仓库根目录执行；提交或 amend 不要求自动运行这些命令：

```powershell
dotnet restore Cuelify.slnx --locked-mode
dotnet build Cuelify.slnx -c Release --no-restore
dotnet test Cuelify.slnx -c Release --no-build --logger 'trx;LogFileName=tests.trx'
```

测试自动生成临时媒体，结束后清理。HTTP 和桌面业务替身不调用付费服务、不加载真实 GGUF；Vulkan 合成日志只检查证据判定逻辑。可设置 `CUELIFY_UI_ARTIFACTS` 到 Git 忽略的输出目录保存 headless 截图。

依赖变化时先常规还原更新对应锁文件，再执行 locked restore；不要为消除告警而关闭依赖审计。解决方案只包含正式应用和测试项目。

## 发布

```powershell
dotnet publish src/Cuelify.Desktop/Cuelify.Desktop.csproj -c Release -r win-x64 --self-contained true -o artifacts/publish/win-x64
pwsh -File scripts/Verify-Release.ps1
```

检查脚本要求 PowerShell 7，是开发工具，桌面用户无需安装。它核对必要资产、Silero 哈希、Windows x64 原生目录、包内 .NET 运行时与正常启动/退出；不调用服务，不等同于无 SDK 机器或 GPU 生成验收。

发布目录包含 Silero ONNX、.NET 自包含运行时、ONNX CPU、Skia/ANGLE 原生库、README、项目 MIT `LICENSE`、开发/排障文档和第三方许可。FFmpeg 由用户准备，llama.cpp 与 GGUF 在应用中下载或由用户选择，不随包分发。`Directory.Build.targets` 过滤 NuGet 原生内容，只保留 win-x64。缺少 Silero 则发布明确失败。

项目自有代码与文档采用 [MIT](../LICENSE)。`licenses/packages.json` 记录依赖来源、版权和许可文本映射；版本变更时同步核对相应许可及第三方声明，保持全文完整。原生间接组件的许可选择与源码获取说明按实际发行构建核对，不能只以主库 MIT 判定整个发行包的义务。

## 模型资源

仓库包含固定 [Silero VAD](https://github.com/snakers4/silero-vad) ONNX，来源提交 `1e261b036686cd0017d500ee96acd1c4ba572a9d` 的 `src/silero_vad/data/silero_vad.onnx`，MIT 许可。文件 SHA-256：

```text
1a153a22f4509e292a94e67d6f9b85e8deb25b4988682b7e174c65279d8788e3
```

GGUF 不纳入版本控制，预置模型与下载来源见 [README](../README.md#本地模型)。应用下载与默认路径直接位于配置文件同级目录，使用稳定模型 ID 作为本地文件名；用户也可选择其他目录下的模型。`ModelDownloadService` 动态查询各模型来源仓库当前量化文件、修订、大小和可用哈希，远端文件名及哈希不固化在代码中。一次下载使用本次查询的修订保持内容一致；下次操作重新查询，不将旧修订作为全局固定版本。

## llama.cpp 运行包与本地验收

不再依赖 LLamaSharp NuGet 包。`LlamaPackageService` 从 ggml-org/llama.cpp 的发布列表中寻找最新 Windows x64 Vulkan ZIP，包括滚动预发布；不固化构建号。包的大小、SHA-256 和下载地址取自本次官方元数据，下载完成才解压安装，拒绝越界路径和链接。安装目录为配置目录的 `llama.cpp/<tag>-<digest-prefix>/`，保留配套文件并获取对应 tag 的 MIT LICENSE；不同版本共存。手动运行包通过 `--help`、`--version`、`--list-devices` 检查。

`llama-server` 以 Vulkan 设备、固定 slot 数和总上下文预算启动，显式禁用自动容量调整及共享 KV 池，并核对 `/props` 的每 slot 容量。日志级别 4 保留原生模型加载信息，不使用包含提示词正文的 debug/verbose。单条预算、模板、生成和 EOS 走服务端 API，流式连接关闭传递取消；Windows Job Object 保证应用异常退出时回收子进程。

普通测试跳过真实 GPU 用例。显式准备模型后，在 Windows x64 上执行下面的可维护测试；它会通过生产下载服务准备运行包，生成新的短句、取消一次生成并验证后续请求和进程释放。`CUELIFY_LOCAL_MODEL` 为 GGUF 资产路径，不是凭据；7B 时另设 `CUELIFY_LOCAL_MODEL_ID=hy-mt2-7b-q4km`，Qwen 时设 `CUELIFY_LOCAL_MODEL_ID=qwen3.5-9b-q4km`。

```powershell
$env:CUELIFY_LOCAL_MODEL = '<已准备的 GGUF 绝对路径>'
$env:CUELIFY_LOCAL_ARTIFACTS = Join-Path (Get-Location) 'artifacts/local-acceptance'
dotnet test tests/Cuelify.Tests/Cuelify.Tests.csproj -c Release --filter 'FullyQualifiedName~LocalGpuAcceptanceTests'
```

证据保存在指定的忽略目录，真实生成、缓存、普通测试与 GUI 人工验收分别报告。此命令不读取云端凭据、不调用付费服务。

## 真实验证

程序分句的项目缓存离线验证使用 `ProgramSentenceReplayTests`。将 `CUELIFY_SENTENCE_TASK` 指向已有项目的 `task.json`，`CUELIFY_SENTENCE_ARTIFACTS` 指向独立忽略目录，可用 `CUELIFY_SENTENCE_EXPECTED_COUNT` 指定预期句数。执行 `dotnet test tests/Cuelify.Desktop.Tests/Cuelify.Desktop.Tests.csproj -c Release --filter 'FullyQualifiedName~ProgramSentenceReplayTests'`。测试只读取当前分句版本所引用的 ASR 词和分句快照，调用正式 DesktopJobService 程序分句路径，将结果、内部原文 SRT 和 evidence.json 写入新的 `replay-*` 产物目录。验证连续词覆盖、原词不变、显示文本一致和原任务/阶段文件哈希不变，不运行 ASR、模型分句或翻译，不覆盖项目结果；未提供路径时普通回归跳过。它是已有真实 ASR 数据的离线回放，不是新增识别或翻译验收。

使用窗口中的连接测试与真实媒体流程验证云端服务和本地模型。新请求需要对应 Key，可能计费；缓存命中应单独记录，不能充当真实推理。确认 Vulkan 设备、非零 GPU layer offload、实际生成、取消与释放，不以设备发现或 CPU 生成代替。

发行验收应包含独立无 SDK 的 Windows 11 x64、原生文件对话框/拖放、键盘焦点、明暗主题、100%/150%/200% DPI、长媒体听音与播放器加载 SRT。当前覆盖情况和待验收项统一在[验证状态](agents/status.md)维护。报告和运行日志保存到仓库外或忽略的 `artifacts/`。

### 提示词与真实批量 GPU 验证

普通测试覆盖兼容 API/DeepSeek/本地引擎的单条和批量协议（HTTP/本地 session 为替身），以及库引用、删除替代、快照、缓存、预算拆批与 headless XAML。要验证三个内置模板的真实生成，指定已有模型及完整官方运行程序：

```powershell
$env:CUELIFY_LOCAL_MODEL = '<官方 1.8B Q6_K GGUF 绝对路径>'
$env:CUELIFY_LOCAL_SERVER = '<完整运行包中的 llama-server.exe 绝对路径>'
$env:CUELIFY_LOCAL_ARTIFACTS = Join-Path (Get-Location) 'artifacts/prompt-refactor/gpu'
dotnet test tests/Cuelify.Tests/Cuelify.Tests.csproj -c Release --filter 'FullyQualifiedName~IndependentTemplatesRunSingleContextAndBatchOnRealVulkan'
```

该用例验证底层翻译步骤模板，不是当前管线默认值验收。不下载运行包、不读写用户设置/凭证，批量模板要求两条字幕同次请求成功且无补翻，记录实际 GPU、EOS、零缓存及释放。

### 字幕管线实际验证

CrispASR 接入的真实验证使用 CrispAsrAcceptanceTests，普通回归默认跳过。显式设置 CUELIFY_CRISP_PROGRAM、CUELIFY_CRISP_MODEL、CUELIFY_CRISP_ALIGNER、CUELIFY_CRISP_INPUT、CUELIFY_LOCAL_MODEL、CUELIFY_LOCAL_SERVER，并将 CUELIFY_LOCAL_ARTIFACTS 指向忽略目录的绝对路径。完整流程用指定媒体建立隔离项目，执行正式四步及 SRT 导出，验证单常驻 HTTP 实例和缓存恢复，不修改用户全局设置或原项目。ProductionDownloaders 用例另下载运行包并通过动态来源信息校验已有 GGUF；取消及 ResidentServerReusesModelsCancelsActiveInferenceAndRestarts 用例依赖已生成的分片，可在完整流程后单独执行。后者记录冷/热请求、相同 PID/字词、运行中取消、重启及释放。变量是媒体/运行资产路径，不是凭据。

Parakeet 日语 Q8 的正式流程验证使用 `ParakeetAcceptanceTests`，普通回归默认跳过。设置 `CUELIFY_PARAKEET_PROGRAM`、`CUELIFY_PARAKEET_MODEL` 为本机 Vulkan 运行程序及 GGUF，`CUELIFY_PARAKEET_CHUNKS` 指向已有 `ChunkingResult` JSON，`CUELIFY_PARAKEET_INDICES` 为其中待测分片的逗号分隔索引，`CUELIFY_PARAKEET_ARTIFACTS` 为独立忽略目录绝对路径；可用 `CUELIFY_PARAKEET_VAD` 指定 Silero 文件，否则使用随包模型。通过 `dotnet test tests/Cuelify.Desktop.Tests/Cuelify.Desktop.Tests.csproj -c Release --filter 'FullyQualifiedName~ParakeetAcceptanceTests'` 执行。生产服务对选中的原缓存 WAV 分别建立隔离媒体，执行短分片、真实识别、程序分句和缓存复跑；不覆盖原项目，不调用翻译或云端。另验证同 PID 热请求、运行中取消、重启和进程释放。产物内原文 SRT 是各样本的局部时间，不是完整项目译文字幕。

```powershell
dotnet test tests/Cuelify.Desktop.Tests/Cuelify.Desktop.Tests.csproj -c Release --filter 'FullyQualifiedName~RealProjectStagesRecognizeTranslateResumeAndExportWithoutCloudCredentials'
dotnet test tests/Cuelify.Desktop.Tests/Cuelify.Desktop.Tests.csproj -c Release --filter 'FullyQualifiedName~ProductionDownloadersInstall|FullyQualifiedName~RealCrispProcessCancellation'
```

普通回归覆盖提供商无关输出契约、程序/模型分句同构、阶段校验和缓存隔离、版本级联、仅本步快照、重翻冻结以及配置/旧联合结果迁移。真实测试读取显式指定的已有 ASR Words，不重新调用 ElevenLabs。

```powershell
$env:CUELIFY_LOCAL_MODEL = '<已有 7B 或 Index GGUF 的绝对路径>'
$env:CUELIFY_LOCAL_MODEL_ID = 'index-translate-9b-q4km' # 或 hy-mt2-7b-q4km
$env:CUELIFY_LOCAL_SERVER = '<完整 Vulkan 包中的 llama-server.exe>'
$env:CUELIFY_PIPELINE_WORDS = '<已有任务的 words.json 绝对路径>'
$env:CUELIFY_LOCAL_ARTIFACTS = Join-Path (Get-Location) 'artifacts/pipelines/local'
dotnet test tests/Cuelify.Desktop.Tests/Cuelify.Desktop.Tests.csproj -c Release --filter 'FullyQualifiedName~SubtitlePipelineGpuTests'
```

默认验收模型分句后翻译，可设 CUELIFY_PIPELINE_SECONDS 限制样本；联合流程已移除。用例实际分句、翻译、导出、复用成功阶段、重翻一条并保持其余 cue/时码；另生成短句取得服务 GPU 证据并验证释放。测试每请求上下文 16384、并发 1，不代表默认 4096/并发 2 的容量和耗时。

线上真实用例 SubtitlePipelineCloudTests 需显式授权费用并在测试进程提供 CUELIFY_PIPELINE_CLOUD_KEY 和上述词缓存/产物变量，默认跳过。密钥不可进入脚本、JSON、参数或仓库；正常应用凭证流程不读取该变量。用例使用首 60 秒、非思考 deepseek-flash，记录独立分句、翻译、缓存恢复和定向重翻。产物包含原文与实际响应，放忽略目录，分享前检查。
