using Cuelify.Core.Projects;
using Cuelify.Infrastructure.Transcription;

namespace Cuelify.Infrastructure.Storage;

public sealed class ProjectStore(string root)
{
    public string Root { get; } = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
    public List<string> Notices { get; } = [];
    public string ProjectsRoot => Path.Combine(Root, "Projects");
    private static string Id(string id) => Guid.TryParseExact(id, "N", out _) ? id : throw new InvalidDataException("项目或任务 ID 无效。");
    public string ProjectDirectory(string projectId) => Path.Combine(ProjectsRoot, Id(projectId));
    public string MediaDirectory(string projectId, string mediaId) => Path.Combine(ProjectDirectory(projectId), "Media", Id(mediaId));
    public string StageDirectory(string projectId, string mediaId, TaskStage stage, string version) =>
        Path.Combine(MediaDirectory(projectId, mediaId), stage.ToString(), Id(version));
    public FileStream AcquireProject(string projectId)
    {
        var directory = ProjectDirectory(projectId);
        Directory.CreateDirectory(directory);
        return new(Path.Combine(directory, "project.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }
    public void ValidateSource(string path)
    {
        if (Path.GetFullPath(path).StartsWith(ProjectsRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("原媒体请放在项目数据目录以外。");
    }

    // 只接受由本库按项目和媒体 ID 构造的目录，不跟随目录链接。
    private void CheckDirectory(string path)
    {
        for (var dir = new DirectoryInfo(path); dir.FullName != Root; dir = dir.Parent!)
            if (dir.Exists && dir.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("项目数据目录包含链接，无法删除。");
    }

    public async Task DeleteProjectAsync(ProjectDocument project)
    {
        var directory = ProjectDirectory(project.Id);
        CheckDirectory(directory);
        using (AcquireProject(project.Id))
        {
            var saved = await ReadProjectAsync(project.Id);
            CheckRevision(project.Revision, saved.Revision);
            var media = Path.Combine(directory, "Media");
            CheckDirectory(media);
            if (Directory.Exists(media)) await Task.Run(() => Directory.Delete(media, recursive: true));
            foreach (var temporary in Directory.EnumerateFiles(directory, "project.json.*.tmp")) File.Delete(temporary);
            File.Delete(Path.Combine(directory, "project.json"));
        }
        File.Delete(Path.Combine(directory, "project.lock"));
        Directory.Delete(directory);
    }

    public async Task DeleteMediaAsync(ProjectDocument project, string mediaId)
    {
        var directory = MediaDirectory(project.Id, mediaId);
        CheckDirectory(directory);
        using var projectLock = AcquireProject(project.Id);
        var saved = await ReadProjectAsync(project.Id);
        CheckRevision(project.Revision, saved.Revision);
        if (!saved.MediaIds.Contains(mediaId)) throw new InvalidOperationException("媒体已不在项目中。");
        await Task.Run(() => Directory.Delete(directory, recursive: true));
        project.MediaIds.Remove(mediaId);
        project.Batch?.Items.RemoveAll(item => item.MediaId == mediaId);
        if (project.Batch?.Items.Count == 0) project.Batch = null;
        await SaveAsync(project);
    }

    public async Task<IReadOnlyList<ProjectDocument>> ListAsync(CancellationToken token = default)
    {
        Notices.Clear(); var projects = new List<ProjectDocument>();
        if (!Directory.Exists(ProjectsRoot)) return projects;
        foreach (var directory in Directory.EnumerateDirectories(ProjectsRoot))
        {
            try
            {
                var project = await AtomicFile.ReadJsonAsync<ProjectDocument>(Path.Combine(directory, "project.json"), token);
                if (project is null) continue;
                Validate(project);
                if (Path.GetFileName(directory) != project.Id) throw new InvalidDataException("项目目录与 ID 不一致。");
                project.LastOpenedAt = project.ModifiedAt;
                projects.Add(project);
            }
            catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException)
            { Notices.Add($"无法读取项目 {Path.GetFileName(directory)}：{e.Message}"); }
        }
        return projects.OrderByDescending(p => p.LastOpenedAt).ToArray();
    }
    public async Task<ProjectDocument> ReadProjectAsync(string id, CancellationToken token = default)
    {
        var project = await AtomicFile.ReadJsonAsync<ProjectDocument>(Path.Combine(ProjectDirectory(id), "project.json"), token)
            ?? throw new InvalidDataException("项目已移走，请刷新项目列表。");
        Validate(project);
        if (project.Id != id) throw new InvalidDataException("项目目录与 ID 不一致。");
        return project;
    }

    // 所有编辑由项目锁串行化。修订号识别在等待锁之前读取的过期对象。
    private static void CheckRevision(long expected, long? actual)
    {
        if (expected != (actual ?? 0) || actual == 0)
            throw new InvalidOperationException("项目已在其他窗口中更改，请重新打开后再操作。");
    }

    public async Task SaveAsync(ProjectDocument project, CancellationToken token = default)
    {
        Validate(project);
        var path = Path.Combine(ProjectDirectory(project.Id), "project.json");
        var saved = await AtomicFile.ReadJsonAsync<ProjectDocument>(path, token);
        CheckRevision(project.Revision, saved?.Revision);
        project.ModifiedAt = DateTimeOffset.UtcNow;
        project.Revision++;
        try { await AtomicFile.WriteJsonAsync(path, project, token); }
        catch { project.Revision--; throw; }
    }

    private string StagePath(string projectId, string mediaId, TaskStage kind, string version) =>
        Path.Combine(StageDirectory(projectId, mediaId, kind, version), "stage.json");

    public async Task SaveTaskAsync(string projectId, MediaTaskDocument task, CancellationToken token = default, TaskStage? changed = null)
    {
        Validate(task);
        var path = Path.Combine(MediaDirectory(projectId, task.Id), "task.json");
        var saved = await AtomicFile.ReadJsonAsync<MediaTaskDocument>(path, token);
        CheckRevision(task.Revision, saved?.Revision);
        var current = new Dictionary<TaskStage, string>();
        foreach (var kind in TaskStagePlan.Steps())
        {
            var stage = task.Stage(kind);
            if (stage.Version.Length == 0)
            {
                if (stage.State == ProcessingState.NotStarted) continue;
                stage.Version = Guid.NewGuid().ToString("N");
            }
            current[kind] = stage.Version;
            if (changed is null || kind == changed || !File.Exists(StagePath(projectId, task.Id, kind, stage.Version)))
                await AtomicFile.WriteJsonAsync(StagePath(projectId, task.Id, kind, stage.Version), stage, token);
        }
        task.CurrentVersions = current;
        task.Revision++;
        try { await AtomicFile.WriteJsonAsync(path, task, token); }
        catch { task.Revision--; throw; }
    }

    private static void Recover(StageRecord stage)
    {
        if (stage.State != ProcessingState.Running) return;
        stage.State = ProcessingState.Interrupted;
        stage.Error = "上次处理已中断。";
        foreach (var unit in stage.UnitStates.Where(u => u.Value == ProcessingState.Running).Select(u => u.Key).ToArray())
            stage.UnitStates[unit] = ProcessingState.Interrupted;
    }

    public async Task<MediaTaskDocument> LoadTaskAsync(string projectId, string mediaId, CancellationToken token = default)
    {
        var task = await ReadTaskAsync(projectId, mediaId, token);
        foreach (var stage in task.Stages) Recover(stage);
        return task;
    }

    public async Task<MediaTaskDocument> ReadTaskAsync(string projectId, string mediaId, CancellationToken token = default)
    {
        var task = await AtomicFile.ReadJsonAsync<MediaTaskDocument>(Path.Combine(MediaDirectory(projectId, mediaId), "task.json"), token)
            ?? throw new InvalidDataException("媒体任务记录缺失。");
        if (task.Id != mediaId || task.SchemaVersion != 4 || task.CurrentVersions is null)
            throw new InvalidDataException("媒体目录或任务版本不匹配。");
        foreach (var (kind, version) in task.CurrentVersions)
        {
            var record = await AtomicFile.ReadJsonAsync<StageRecord>(StagePath(projectId, mediaId, kind, version), token);
            if (record?.Version != version) throw new InvalidDataException("当前步骤记录缺失或版本不匹配。");
            if (record.State == ProcessingState.Completed)
                record.ResultUnavailable = !File.Exists(ResolveResult(projectId, mediaId, record.ResultPath));
            task.SetStage(kind, record);
        }
        Validate(task);
        return task;
    }

    public async Task<IReadOnlyList<StageRecord>> VersionsAsync(string projectId, MediaTaskDocument task, TaskStage kind, CancellationToken token = default, bool matchingUpstreamOnly = false)
    {
        var current = task.Stage(kind);
        var versions = new List<StageRecord>();
        if (current.Version.Length > 0) versions.Add(current);
        var directory = Path.Combine(MediaDirectory(projectId, task.Id), kind.ToString());
        if (Directory.Exists(directory))
            foreach (var version in Directory.EnumerateDirectories(directory))
            {
                if (!Guid.TryParseExact(Path.GetFileName(version), "N", out _) || Path.GetFileName(version) == current.Version) continue;
                try
                {
                    var record = await AtomicFile.ReadJsonAsync<StageRecord>(Path.Combine(version, "stage.json"), token);
                    if (record is null || record.Version != Path.GetFileName(version)) continue;
                Recover(record);
                    _ = ResolveResult(projectId, task.Id, record.ResultPath);
                    versions.Add(record);
                }
                catch (InvalidDataException e) { Notices.Add(e.Message); }
            }
        if (matchingUpstreamOnly)
        {
            var upstreamKind = TaskStagePlan.Upstream(kind);
            var upstreamId = upstreamKind is { } upstream ? task.Stage(upstream).Version : "";
            versions = versions.Where(v => v.UpstreamStage == upstreamKind && v.UpstreamVersionId == upstreamId &&
                (upstreamKind is null ? task.SourceSha256 is null || v.InputIdentity == task.SourceSha256 : upstreamId.Length > 0)).ToList();
        }
        return versions.OrderByDescending(v => v.CreatedAt).ThenByDescending(v => v.Version, StringComparer.Ordinal).ToArray();
    }
    public async Task SetCurrentAsync(string projectId, MediaTaskDocument task, TaskStage kind, StageRecord record, CancellationToken token = default)
    {
        var candidates = await VersionsAsync(projectId, task, kind, token, matchingUpstreamOnly: true);
        var selected = candidates.FirstOrDefault(v => v.Version == record.Version) ?? throw new InvalidOperationException("该版本不属于当前上游，请重新选择。");
        task.SetStage(kind, selected);
        await SelectDownstreamAsync(projectId, task, kind, token);
        await SaveTaskAsync(projectId, task, token);
    }
    public async Task SelectDownstreamAsync(string projectId, MediaTaskDocument task, TaskStage? after, CancellationToken token = default)
    {
        var steps = TaskStagePlan.Steps();
        var start = after is null ? 1 : steps.ToList().IndexOf(after.Value) + 1;
        foreach (var kind in steps.Skip(start))
            task.SetStage(kind, (await VersionsAsync(projectId, task, kind, token, matchingUpstreamOnly: true)).FirstOrDefault() ?? new());
    }
    public Task SaveWorkspaceAsync(WorkspaceState state, CancellationToken token = default) =>
        AtomicFile.WriteJsonAsync(Path.Combine(Root, "workspace.json"), state, token);
    public Task<WorkspaceState?> LoadWorkspaceAsync(CancellationToken token = default) =>
        AtomicFile.ReadJsonAsync<WorkspaceState>(Path.Combine(Root, "workspace.json"), token);
    public ChunkingResult ResolveChunks(string projectId, ChunkingResult chunks)
    {
        var root = ProjectDirectory(projectId);
        return chunks with
        {
            Files = chunks.Files.Select(f => f with { Path = ResolveInside(root, f.Path) }).ToArray(),
            PcmPath = chunks.PcmPath.Length == 0 ? "" : ResolveInside(root, chunks.PcmPath)
        };
    }
    public string ResolveResult(string projectId, string mediaId, string path) => ResolveInside(MediaDirectory(projectId, mediaId), path);
    private static string ResolveInside(string directory, string path)
    {
        var full = Path.GetFullPath(Path.Combine(directory, path));
        if (Path.IsPathRooted(path) || !full.StartsWith(directory + Path.DirectorySeparatorChar, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new InvalidDataException("任务结果路径超出项目目录。");
        return full;
    }
    public Task<T?> ReadResultAsync<T>(string projectId, string mediaId, string path, CancellationToken token = default) where T : class =>
        AtomicFile.ReadJsonAsync<T>(ResolveResult(projectId, mediaId, path), token);
    private static void Validate(ProjectDocument project)
    {
        _ = Id(project.Id);
        if (project.SchemaVersion != 2) throw new InvalidDataException("项目版本不受支持，已保留原文件。");
        if (string.IsNullOrWhiteSpace(project.Name) || project.ModelOverrides is null || project.MediaIds is null || project.MediaIds.Distinct().Count() != project.MediaIds.Count)
            throw new InvalidDataException("项目格式或版本无效，请检查项目文件。");
        foreach (var id in project.MediaIds) _ = Id(id);
        if (project.Batch is { } batch)
        {
            if (!Enum.IsDefined(batch.State) || batch.Items is null || batch.Items.Select(i => i.MediaId).Distinct().Count() != batch.Items.Count)
                throw new InvalidDataException("批量记录无效。");
            foreach (var item in batch.Items)
            {
                _ = Id(item.MediaId);
                if (!Enum.IsDefined(item.State) || item.Stages is null || item.Stages.Any(s => !Enum.IsDefined(s)))
                    throw new InvalidDataException("批量步骤无效。");
            }
        }
    }
    private static void Validate(MediaTaskDocument task)
    {
        _ = Id(task.Id);
        if (task.SchemaVersion != 4 || string.IsNullOrWhiteSpace(task.InputPath) || task.Chunking is null || task.Asr is null || task.Subtitles is null || task.Translation is null)
            throw new InvalidDataException("媒体任务格式或版本无效。");
        foreach (var stage in task.Stages)
        {
            if (stage.Version is null || stage.InputIdentity is null || stage.InputResultPath is null || stage.OutputIdentity is null ||
                stage.ResultPath is null || stage.PreviousVersionId is null || stage.Error is null)
                throw new InvalidDataException("阶段记录字段无效。");
            if (stage.Version.Length > 0) _ = Id(stage.Version);
            if (stage.UpstreamVersionId.Length > 0) _ = Id(stage.UpstreamVersionId);
            if (stage.UpstreamStage is { } upstream && !Enum.IsDefined(upstream) || !Enum.IsDefined(stage.Operation)) throw new InvalidDataException("上游步骤或执行方式无效。");
            if (!Enum.IsDefined(stage.State) || stage.FailedUnits is null || stage.UnitStates is null || stage.UnitStates.Values.Any(state => !Enum.IsDefined(state))) throw new InvalidDataException("阶段状态无效。");
        }
    }
}
