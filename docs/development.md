# 开发指南

[文档索引](README.md) · [构建与测试](#构建与测试) · [发布](#发布) · [本地推理验证](#本地推理验证) · [字幕管线验证](#字幕管线验证)

## 环境与结构

在 Windows 11 x64 上使用 `global.json` 指定的 .NET 10 SDK（10.0.301，允许同功能带的更新补丁）。媒体集成测试需要 PATH 中的 `ffmpeg.exe`、`ffprobe.exe`。进程取消测试使用 Windows PowerShell，发行检查使用 PowerShell 7。

| 项目 | 职责 |
| --- | --- |
| `src/Cuelify.Core` | 媒体接口、分片规划、时间轴、cue 构建、提示词与对齐、SRT 序列化 |
| `src/Cuelify.Infrastructure` | FFmpeg 进程、Silero VAD、ElevenLabs、CrispASR、云端与本地翻译、原子存储和处理编排 |
| `src/Cuelify.Desktop` | Avalonia 单窗口、Fluent 资源、MVVM、主密码解锁与会话凭据、配置与文件对话框 |
| `tests/Cuelify.Tests` | 纯逻辑、模拟 HTTP、真实 FFmpeg 集成和本地引擎参数/证据判定 |
| `tests/Cuelify.Desktop.Tests` | 配置、命令、取消/关闭、导出和 无窗口 XAML 测试 |

核心与 Infrastructure 为 net10.0 类库。桌面为 net10.0-windows / win-x64。固定依赖包括 Avalonia 11.3.12、CommunityToolkit.Mvvm 8.4.2、ONNX Runtime 1.30.0。版本以项目文件和依赖锁文件为准。

## 数据流与约束

1. 项目持有统一的语言、管线、识别和步骤模型设置。`ffprobe` 在添加媒体时检查音轨与时长。每个媒体单独保存处理版本和缓存。
2. `ProjectTaskService` 按分片、识别词、分句、结果四步调度。原始识别词和时间保持不变。分句覆盖连续词范围并确定字幕 ID 和时码。翻译、补译及重翻只填充译文。
3. 版本通过直接上游 ID 关联。版本预览不改变当前版本。继续和失败重试读版本快照，重新执行读当前设置。导出使用选定版本的完整译文。

[数据与删除](usage.md#数据与删除)列出磁盘结构。源码中的 `docs/agents/product.md` 和 `docs/agents/architecture.md` 分别定义产品契约和实现细节。

## 构建与测试

在仓库根目录执行以下命令。

```powershell
dotnet restore Cuelify.slnx --locked-mode
dotnet build Cuelify.slnx -c Release --no-restore
dotnet test Cuelify.slnx -c Release --no-build --logger 'trx;LogFileName=tests.trx'
```

测试会创建并清理临时媒体。普通回归使用模拟服务，真实 GPU 和云端用例需要单独指定环境变量。`CUELIFY_UI_ARTIFACTS` 可指定无窗口测试截图的输出目录。临时日志、截图和报告放在 `.agent-tmp/` 下。

依赖版本由项目文件和锁文件共同确定。更新依赖时先常规还原并核对锁文件，再运行锁定还原，保留依赖安全审计。

## 发布

```powershell
dotnet publish src/Cuelify.Desktop/Cuelify.Desktop.csproj -c Release -r win-x64 --self-contained true -p:RestoreLockedMode=true
pwsh -File scripts/Verify-Release.ps1
```

| 位置 | 内容 |
| --- | --- |
| `dist/win-x64/` | 可直接运行的 Windows x64 自包含程序 |
| `dist/win-x64.zip` | 同一目录的完整发行包 |
| `.agent-tmp/validation/release.json` | 发行检查的默认报告 |
| 构建输出目录 | 调试符号 |

若 `dist/` 和 `.agent-tmp/` 未被 Git 忽略，在 `.git/info/exclude` 中分别添加 `/dist/` 和 `/.agent-tmp/`。发布前核对目录中清单以外的文件。

### 运行时与发行资源

`PublishTrimmed=true`、`TrimMode=full` 启用完整裁剪。应用使用 CoreCLR 和 JIT。`PublishSingleFile=true` 将托管程序集和 .NET 10 运行时合并到 EXE。`IncludeNativeLibrariesForSelfExtract` 和 `EnableCompressionInSingleFile` 均关闭，5 个原生 DLL 从 EXE 同目录直接加载。

发行目录包含 `Assets/silero_vad.onnx`、README、`docs/*.md`、`LICENSE`、`THIRD-PARTY-NOTICES.md` 和 `licenses/`。`Directory.Build.targets` 仅保留 win-x64 原生依赖。FFmpeg、CrispASR、llama.cpp 和 GGUF 均需另行准备。

项目自有代码与文档采用 [MIT](../LICENSE)。`licenses/packages.json` 记录依赖来源、版权和许可文本映射。版本变更时同步核对相应许可及第三方声明，保持全文完整。原生间接组件的许可选择与源码获取说明按实际发行构建核对，不能只以主库 MIT 判定整个发行包的义务。

### 发行检查

`scripts/Verify-Release.ps1` 核对发行文件及 Silero 哈希，使用隔离目录启动 `--verify-release`。检查覆盖 JSON 反射开关、设置读取、VAD 推理、默认识别模型、四步快照、项目读写删除、主窗口创建和正常退出。脚本核对运行时及 ONNX、Skia 的加载位置，并检查 `DOTNET_BUNDLE_EXTRACT_BASE_DIR` 指向的空目录未写入文件。检查不调用外部服务。

独立无 SDK 的 Windows 11 x64、原生文件对话框与拖放、键盘焦点、明暗主题、100% / 150% / 200% DPI、长媒体听音和播放器加载 SRT 需另行验收。源码中的 `docs/agents/status.md` 记录验证证据。

### JSON 兼容性

桌面进程关闭 System.Text.Json 默认反射，ILLink 警告视为错误。按所属层在 `TranslationJson`、`StorageJson`、`LlamaJson` 或 `DesktopJson` 注册类型。跨层使用 `AtomicFile` 时显式传入相应类型信息。持久化哈希依赖字段名、字段顺序、空值和转义规则。缺失字段的默认值与显式零值应分别验证。

以下命令还会关闭测试进程的默认 JSON 反射，覆盖配置、凭证、快照、提示词和重试。

```powershell
dotnet test Cuelify.slnx -c Release --no-restore -p:JsonSerializerIsReflectionEnabledByDefault=false --filter 'FullyQualifiedName~TrimCompatibilityTests|FullyQualifiedName~CredentialStoreTests|FullyQualifiedName~ConfigurationSecretTests|FullyQualifiedName~TranslationPromptTests|FullyQualifiedName~ContinueAfterRetranslationFailure|FullyQualifiedName~PreparationFailureKeepsOptions|FullyQualifiedName~RetryFailedTranslationOnlyTargetsFailures'
```

## 模型资源

仓库包含固定 [Silero VAD](https://github.com/snakers4/silero-vad) ONNX，来源提交 `1e261b036686cd0017d500ee96acd1c4ba572a9d` 的 `src/silero_vad/data/silero_vad.onnx`，MIT 许可。文件的 SHA-256 如下。

```text
1a153a22f4509e292a94e67d6f9b85e8deb25b4988682b7e174c65279d8788e3
```

[模型与服务](models.md)列出模型、量化和来源。`ModelDownloadService` 按本次查询的修订下载 GGUF，核对大小和可用哈希。默认路径为 `Models/<模型 ID>.gguf`。本地模型文件不纳入版本控制。

`LlamaPackageService` 从 ggml-org/llama.cpp 的发布列表中寻找最新 Windows x64 Vulkan ZIP，包括滚动预发布。不固化构建号。包的大小、SHA-256 和下载地址取自本次官方元数据，下载完成才解压安装，拒绝越界路径和链接。安装目录为配置目录的 `Runtimes/llama.cpp/<tag>-<digest-prefix>/`，保留配套文件并获取对应 tag 的 MIT LICENSE。不同版本共存。手动运行包通过 `--help`、`--version`、`--list-devices` 检查。

`llama-server` 以 Vulkan 设备、固定 slot 数和总上下文预算启动，显式禁用自动容量调整及共享 KV 池，并核对 `/props` 的每 slot 容量。日志级别 4 保留原生模型加载信息，不使用包含提示词正文的 debug/verbose。单条预算、模板、生成和 EOS 走服务端 API，流式连接关闭传递取消。Windows Job Object 保证应用异常退出时回收子进程。

## 本地推理验证

在独立的 PowerShell 会话中设置以下路径，以免其他测试进程意外运行真实推理。以下整组用例需要已有 GGUF 和 Vulkan 运行程序，其中 `OfficialPackageRunsConcurrentTranslationsCancelsAndReleasesProcess` 还会从网络下载官方运行包。使用 7B 时设置 `CUELIFY_LOCAL_MODEL_ID=hy-mt2-7b-q4km`，使用 Qwen 时设置 `CUELIFY_LOCAL_MODEL_ID=qwen3.5-9b-q4km`。

```powershell
$env:CUELIFY_LOCAL_MODEL = '<已准备的 GGUF 绝对路径>'
$env:CUELIFY_LOCAL_SERVER = '<完整运行包中的 llama-server.exe 绝对路径>'
$env:CUELIFY_LOCAL_ARTIFACTS = Join-Path (Get-Location) '.agent-tmp/local-acceptance'
dotnet test tests/Cuelify.Tests/Cuelify.Tests.csproj -c Release --filter 'FullyQualifiedName~LocalGpuAcceptanceTests'
```

检查 Vulkan 设备、非零 GPU 卸载层数、实际生成、取消及进程释放。分别记录真实生成、缓存命中、模拟测试和人工检查的结果。

### 提示词与批量翻译

使用 Hy-MT2-1.8B 和完整的 Vulkan 运行包验证底层翻译模板。该用例要求两条字幕在同次批量请求中成功返回，记录 GPU、EOS、缓存及资源释放情况。

```powershell
$env:CUELIFY_LOCAL_MODEL = '<官方 1.8B Q6_K GGUF 绝对路径>'
$env:CUELIFY_LOCAL_SERVER = '<完整运行包中的 llama-server.exe 绝对路径>'
$env:CUELIFY_LOCAL_ARTIFACTS = Join-Path (Get-Location) '.agent-tmp/prompts/gpu'
dotnet test tests/Cuelify.Tests/Cuelify.Tests.csproj -c Release --filter 'FullyQualifiedName~IndependentTemplatesRunSingleContextAndBatchOnRealVulkan'
```

## 字幕管线验证

### 离线回放程序分句

将 `CUELIFY_SENTENCE_TASK` 指向已有项目的 `task.json`，`CUELIFY_SENTENCE_ARTIFACTS` 指向独立的临时输出目录，可选 `CUELIFY_SENTENCE_EXPECTED_COUNT` 指定期望句数。

```powershell
dotnet test tests/Cuelify.Desktop.Tests/Cuelify.Desktop.Tests.csproj -c Release --filter 'FullyQualifiedName~ProgramSentenceReplayTests'
```

测试通过 `DesktopJobService` 回放当前分句版本引用的识别词和快照，校验原词、连续覆盖、显示文本及项目文件哈希。输出目录 `replay-*` 包含分句结果、原文 SRT 和 `evidence.json`。此用例不会重新识别或翻译。

### CrispASR 与本地翻译

准备 `CUELIFY_CRISP_PROGRAM`、`CUELIFY_CRISP_MODEL`、`CUELIFY_CRISP_ALIGNER`、`CUELIFY_CRISP_INPUT`、`CUELIFY_LOCAL_MODEL`、`CUELIFY_LOCAL_SERVER`，并将 `CUELIFY_LOCAL_ARTIFACTS` 指向临时输出目录的绝对路径。

```powershell
dotnet test tests/Cuelify.Desktop.Tests/Cuelify.Desktop.Tests.csproj -c Release --filter 'FullyQualifiedName~RealProjectStagesRecognizeTranslateResumeAndExportWithoutCloudCredentials'
dotnet test tests/Cuelify.Desktop.Tests/Cuelify.Desktop.Tests.csproj -c Release --filter 'FullyQualifiedName~ProductionDownloadersInstall|FullyQualifiedName~RealCrispProcessCancellation'
```

完整流程在隔离项目中执行四步和 SRT 导出，检查单个常驻 HTTP 实例和缓存复用。下载用例会访问网络，取消用例依赖已生成的分片。`ResidentServerReusesModelsCancelsActiveInferenceAndRestarts` 可独立验证同进程复用、取消、重启和释放。

### Parakeet 日语识别

`CUELIFY_PARAKEET_PROGRAM` 和 `CUELIFY_PARAKEET_MODEL` 分别指向 Vulkan 程序和 GGUF。`CUELIFY_PARAKEET_CHUNKS` 指向已有 `ChunkingResult` JSON，`CUELIFY_PARAKEET_INDICES` 为逗号分隔的分片索引。`CUELIFY_PARAKEET_ARTIFACTS` 使用临时目录绝对路径。可选 `CUELIFY_PARAKEET_VAD` 指定 Silero 文件。

```powershell
dotnet test tests/Cuelify.Desktop.Tests/Cuelify.Desktop.Tests.csproj -c Release --filter 'FullyQualifiedName~ParakeetAcceptanceTests'
```

用例对选中的 WAV 分片建立隔离媒体，验证短分片、真实识别、程序分句、缓存、取消和进程释放。原文 SRT 使用样本局部时间，不调用翻译或云端服务。

### 模型分句与翻译

使用已有的 ASR 词缓存运行模型分句、翻译、导出和定向重翻。`CUELIFY_PIPELINE_SECONDS` 可限制样本时长。此测试的上下文为 16384 token、并发为 1。

```powershell
$env:CUELIFY_LOCAL_MODEL = '<已有 7B 或 Index GGUF 的绝对路径>'
$env:CUELIFY_LOCAL_MODEL_ID = 'index-translate-9b-q4km' # 或 hy-mt2-7b-q4km
$env:CUELIFY_LOCAL_SERVER = '<完整 Vulkan 包中的 llama-server.exe>'
$env:CUELIFY_PIPELINE_WORDS = '<已有任务的 words.json 绝对路径>'
$env:CUELIFY_LOCAL_ARTIFACTS = Join-Path (Get-Location) '.agent-tmp/pipelines/local'
dotnet test tests/Cuelify.Desktop.Tests/Cuelify.Desktop.Tests.csproj -c Release --filter 'FullyQualifiedName~SubtitlePipelineGpuTests'
```

### 云端调用

`SubtitlePipelineCloudTests` 默认跳过。取得费用授权后，仅向测试进程提供 `CUELIFY_PIPELINE_CLOUD_KEY`、词缓存和输出目录变量。桌面程序不读取这个密钥变量。请勿将密钥写入脚本、JSON、命令行参数或仓库。

用例使用前 60 秒的词缓存和关闭思考的 `deepseek-flash`，验证分句、翻译、缓存恢复与定向重翻。产物含原文和实际响应，分享前请检查。
