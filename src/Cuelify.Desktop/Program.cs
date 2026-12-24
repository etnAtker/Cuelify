using Avalonia;
using Cuelify.Core.Projects;
using Cuelify.Desktop.Services;
using Cuelify.Infrastructure.Speech;
using Cuelify.Infrastructure.Storage;
using System.Text.Json;
using System.Runtime.InteropServices;

namespace Cuelify.Desktop;

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException("Cuelify 仅支持 Windows x64。");
        if (args is not ["--verify-release"]) return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);

        // 发行检查只用临时配置，在创建窗口前用实际发布的程序集验证设置读写。
        var directory = Directory.CreateTempSubdirectory("Cuelify-");
        try
        {
            var store = new ConfigurationStore(directory.FullName);
            VerifySettingsAsync(store).GetAwaiter().GetResult();
            Console.WriteLine($"RuntimeVersion={Environment.Version}");
            return BuildAvaloniaApp(store).StartWithClassicDesktopLifetime(args);
        }
        finally { directory.Delete(recursive: true); }
    }

    private static async Task VerifySettingsAsync(ConfigurationStore store)
    {
        if (JsonSerializer.IsReflectionEnabledByDefault)
            throw new InvalidDataException("发行包必须关闭默认 JSON 反射。");
        var old = Path.Combine(store.Root, "settings.json");
        const string legacy = """{"SchemaVersion":6,"VadPath":"missing-model.onnx"}""";
        await File.WriteAllTextAsync(old, legacy);
        var settings = await store.LoadAsync() ?? throw new InvalidDataException("隔离设置加载失败。");
        if (settings.AsrModel != "scribe_v3" || !File.Exists(settings.VadPath))
            throw new InvalidDataException("默认识别模型或 VAD 资源配置无效。");
        // 用一帧静音执行推理，确认发布目录中的 ONNX 原生库能加载外部模型。
        using var silence = new MemoryStream(new byte[1024]);
        await new SileroVoiceActivityDetector(settings.VadPath).DetectAsync(silence, CancellationToken.None);
        settings.TargetStyle = "发行检查";
        await store.SaveAsync(settings, []);
        var saved = await store.LoadAsync();
        if (await File.ReadAllTextAsync(old) != legacy || saved?.TargetStyle != settings.TargetStyle || !saved.Models.ContainsKey(settings.ModelKey()))
            throw new InvalidDataException("发行包设置读写检查失败。");
        foreach (var stage in new[] { TaskStage.Chunking, TaskStage.Asr, TaskStage.Subtitles, TaskStage.Translation })
        {
            var snapshot = ConfigurationStore.ReadSnapshot(StageSettingsSnapshot.Capture(stage, saved));
            if (snapshot is null || ProjectTaskService.ConfigurationIdentity(stage, snapshot) != ProjectTaskService.ConfigurationIdentity(stage, saved))
                throw new InvalidDataException($"发行包步骤快照检查失败，步骤为 {stage}。");
        }

        var projects = new ProjectStore(store.Root);
        var media = new MediaTaskDocument { InputPath = "verify.mp4" };
        var project = new ProjectDocument { Options = ConfigurationStore.ProjectOptions(saved), MediaIds = [media.Id] };
        await projects.SaveAsync(project);
        await projects.SaveTaskAsync(project.Id, media);
        var loaded = await projects.ReadProjectAsync(project.Id);
        var task = await projects.LoadTaskAsync(loaded.Id, loaded.MediaIds.Single());
        if (task.InputPath != media.InputPath || ConfigurationStore.ReadSnapshot(loaded.Options)?.TargetStyle != settings.TargetStyle)
            throw new InvalidDataException("发行包项目读写检查失败。");
        await projects.DeleteProjectAsync(loaded);
        if (Directory.Exists(projects.ProjectDirectory(loaded.Id)))
            throw new InvalidDataException("发行包项目删除检查失败。");
    }

    public static AppBuilder BuildAvaloniaApp() => BuildAvaloniaApp(new ConfigurationStore());
    private static AppBuilder BuildAvaloniaApp(ConfigurationStore store) =>
        AppBuilder.Configure(() => new App { Configuration = store }).UseWin32().UseSkia();
}
