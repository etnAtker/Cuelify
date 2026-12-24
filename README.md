# Cuelify

在 Windows 上把本地音视频翻译成 SRT 字幕。可以按项目顺序处理多段媒体，也可以只重翻一句，保留时间轴和其他译文。

[使用指南](docs/usage.md) · [模型与服务](docs/models.md) · [故障排查](docs/troubleshooting.md) · [开发指南](docs/development.md)

## 从视频到字幕

Cuelify 先按语音停顿分片，再识别带时间的词，分成字幕并翻译。在「结果」中可以对照原文检查译文。导出的 UTF-8 SRT 只包含译文，例如下面这两条字幕。

```srt
1
00:00:01,200 --> 00:00:03,800
我们沿着河岸走吧。

2
00:00:04,100 --> 00:00:06,500
日落前就能到灯塔。
```

如果第二句里的地名译错了，选中这一条，点击「重新翻译所选字幕」。如果要调整断句，回到「分句」重新生成，再翻译对应的字幕。

## 快速开始

1. **启动应用。** 在 Windows 11 x64 上完整解压 `win-x64.zip`，运行 `Cuelify.Desktop.exe`。发行包自带 .NET 10 和 Silero VAD，请保留同目录的 5 个原生 DLL 和 `Assets/`。
2. **准备 FFmpeg。** 将 `ffmpeg.exe` 和 `ffprobe.exe` 加入系统 PATH，或在「设置 → 语音识别 → 识别与音频高级参数」填写两个程序的完整路径。
3. **配置识别和翻译。** 在「设置」中分别打开「语音识别」和「翻译服务」，按下表准备资源，点击「保存设置」。
4. **新建项目。** 点击「新建项目…」，用「添加媒体…」或拖放加入音视频。在「项目设置…」确认源语言、目标语言、识别引擎和翻译模型。首次使用可选「程序分句后翻译」。
5. **开始处理。** 不勾选时检查整个项目，勾选后只检查勾选的媒体。点击「开始处理」，核对范围和待执行步骤后确认。已完成的步骤会跳过。
6. **导出字幕。** 选中一段媒体，在「结果」核对完整译文，点击「导出 SRT…」并选择保存位置。

## 选择本地或云端服务

| 步骤 | 本地 | 云端 |
| --- | --- | --- |
| 语音识别 | CrispASR，支持 Qwen3-ASR 和日语 Parakeet | ElevenLabs Scribe，默认 `scribe_v3`，可选 `scribe_v2` |
| 分句 | 程序分句无需模型，也可选本地模型分句 | 使用云端模型分句 |
| 翻译 | llama.cpp 加载 GGUF 模型 | DeepSeek 或 OpenAI 兼容服务 |

各步骤可以混搭。全本地处理需要支持 Vulkan 的显卡和驱动，准备好[运行包与模型](docs/models.md)后无需云端密钥。云端识别会上传音频，云端分句和翻译会发送相应文本，服务商可能收费。使用云端服务时先设置主密码，再填写对应的 API 密钥。

## 从源码运行

在 Windows 11 x64 上安装 `global.json` 指定的 .NET 10 SDK，在仓库根目录执行以下命令。

```powershell
dotnet restore Cuelify.slnx --locked-mode
dotnet run --project src/Cuelify.Desktop -c Release --no-restore
```

[开发指南](docs/development.md)提供构建、测试和发布命令。[文档索引](docs/README.md)列出项目数据、凭证和排障等主题。

## 许可

Cuelify 的代码和文档采用 [MIT 许可证](LICENSE)。依赖和随附资源的许可见[第三方声明](THIRD-PARTY-NOTICES.md)和 `licenses/`。FFmpeg、CrispASR、llama.cpp 和 GGUF 模型需单独准备，使用时遵循各自的许可及服务条款。
