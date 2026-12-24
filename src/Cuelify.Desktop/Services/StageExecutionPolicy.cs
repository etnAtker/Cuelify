using Cuelify.Core.Projects;
using Cuelify.Core.Translation;

namespace Cuelify.Desktop.Services;

internal static class StageExecutionPolicy
{
    public static bool NeedsModel(TaskStage kind, AppSettings settings) => kind == TaskStage.Translation ||
        kind == TaskStage.Subtitles && settings.GetPipeline().Method == SegmentationMethod.Model;
    public static bool NeedsCloud(TaskStage kind, AppSettings settings) => NeedsModel(kind, settings) && settings.Provider != TranslationProvider.Local;
    public static AppSettings ResolveSettings(MediaTaskDocument task, TaskStage kind, ProcessingMode mode, AppSettings requested)
    {
        var record = task.Stage(kind);
        if (mode == ProcessingMode.Restart || record.Version.Length == 0 ||
            ConfigurationStore.ReadSnapshot(record.Settings) is not { } saved) return requested.ForStep(kind);
        if (saved.ModelSha256.Length > 0 && requested.ModelFiles.TryGetValue(saved.LocalModelId, out var file) &&
            file.Sha256.Length > 0 && saved.ModelSha256 != file.Sha256)
            throw new ArgumentException("版本使用的模型文件已更换，请重新执行。");
        return ConfigurationStore.WithAssets(saved, requested);
    }
    public static List<TaskStage> NeededStages(MediaTaskDocument task) => TaskStagePlan.Steps().SkipWhile(k => task.Stage(k).IsReady).ToList();
    public static List<TaskStage> FailedStages(MediaTaskDocument task) => TaskStagePlan.Steps()
        .Where(k => task.Stage(k).FailedUnits.Count > 0 && !(task.Stage(k).WorkPlanKnown && task.Stage(k).HasPendingWork) && !task.Stage(k).NeedsUpdate).ToList();
}
