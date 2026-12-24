using Cuelify.Desktop.Services;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Cuelify.Core.Translation;
using Cuelify.Infrastructure.Translation;

namespace Cuelify.Desktop.ViewModels;

public sealed record RequestHistoryRow(GenerationAuditRecord Record)
{
    public string Scope => Record.FirstWord is { } first ? $"识别词 {first + 1}–{Record.LastWord + 1}" : string.Join("、", Record.CueIds);
    public string Started => Record.StartedAt.ToLocalTime().ToString("MM-dd HH:mm:ss");
    public string Summary => Record.Kind == Record.State ? Record.State : $"{Record.Kind} · {Record.State}";
    public string Detail => $"{Scope} · {Record.ModelName}";
    public string Timing => Record.FinishedAt is { } end ? $"{(end - Record.StartedAt).TotalSeconds:0.00} 秒" : "未完成";
}

public partial class GenerationAuditViewModel(string root, Func<string, Task> copy, Action<Exception> reportError) : ObservableObject
{
    private string _directory = "";
    private int _listRevision;
    private int _detailRevision;
    private IReadOnlyList<GenerationAuditRecord> _records = [];
    private IReadOnlyList<CueRow> _selection = [];
    private GenerationAuditRecord? _loaded;
    public ObservableCollection<RequestHistoryRow> Rows { get; } = [];
    public ObservableCollection<GenerationAuditReference> Origins { get; } = [];
    [ObservableProperty] private GenerationAuditReference? origin;
    [ObservableProperty] private RequestHistoryRow? selected;
    [ObservableProperty] private string title = "选择媒体的分句或结果版本，查看请求与返回。";
    [ObservableProperty] private string status = "尚未选择步骤版本。";
    [ObservableProperty] private string search = "";
    [ObservableProperty] private bool onlyFailures;
    [ObservableProperty] private bool onlyRepairs;
    [ObservableProperty] private bool onlySelection;
    [ObservableProperty] private int detailTab;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(RequestDisplay))] private string requestText = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ResponseDisplay))] private string responseText = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(RequestDisplay)), NotifyPropertyChangedFor(nameof(ResponseDisplay))]
    private bool readableJson = true;
    [ObservableProperty] private string contentText = "";
    [ObservableProperty] private string candidateText = "";
    [ObservableProperty] private string validationText = "";
    public bool HasSelection => _selection.Count > 0;
    public bool HasOrigins => Origins.Count > 0;
    public bool CanFollowParent => _loaded is { ParentId.Length: > 0 } || Origin is not null;
    public string RequestDisplay => Display(RequestText);
    public string ResponseDisplay => Display(ResponseText);
    public string SelectedText => DetailTab switch { 1 => ResponseDisplay, 2 => ContentText, 3 => CandidateText, 4 => ValidationText, _ => RequestDisplay };
    private string Display(string text)
    {
        if (!ReadableJson || text.Length == 0) return text;
        try
        {
            using var json = JsonDocument.Parse(text);
            return JsonSerializer.Serialize(json.RootElement, DesktopJson.Preview.JsonElement);
        }
        catch (JsonException) { return text; }
    }

    public async Task OpenAsync(string directory, string title, IReadOnlyList<CueRow> selection)
    {
        if (!InsideRoot(directory)) throw new InvalidDataException("请求记录目录不在应用数据目录内。");
        ++_listRevision; ++_detailRevision;
        _directory = directory; Title = title; _selection = selection; _records = [];
        Rows.Clear(); Selected = null; ClearDetail();
        Search = ""; OnlyFailures = false; OnlyRepairs = false; OnlySelection = selection.Count > 0;
        OnPropertyChanged(nameof(HasSelection)); await ReloadAsync();
    }

    [RelayCommand]
    private async Task ReloadAsync()
    {
        if (_directory.Length == 0) return;
        var revision = ++_listRevision;
        Status = "正在读取请求记录…";
        try
        {
            var records = await GenerationAuditTrail.ListAsync(_directory);
            if (revision != _listRevision) return;
            _records = records; Filter();
            Status = records.Count == 0 ? "此版本尚无请求记录；旧调用不会补造原始请求与返回。" : $"共 {records.Count} 条记录；缓存命中不代表本次发送了请求。";
        }
        catch (Exception e) { if (revision == _listRevision) { Status = "请求记录读取失败。"; reportError(e); } }
    }

    partial void OnSearchChanged(string value) => Filter();
    partial void OnOnlyFailuresChanged(bool value) => Filter();
    partial void OnOnlyRepairsChanged(bool value) => Filter();
    partial void OnOnlySelectionChanged(bool value) => Filter();
    partial void OnSelectedChanged(RequestHistoryRow? value) => _ = LoadAsync(value);
    partial void OnOriginChanged(GenerationAuditReference? value) => OnPropertyChanged(nameof(CanFollowParent));
    private void Filter()
    {
        var id = Selected?.Record.Id;
        Rows.Clear();
        foreach (var record in _records)
        {
            if (OnlyFailures && record.State is not ("校验失败" or "请求失败" or "已取消" or "部分接受" or "局部校验结束")) continue;
            if (OnlyRepairs && record.Kind is not ("局部修复" or "整块回退" or "整块重试" or "单条补翻")) continue;
            if (OnlySelection && HasSelection && !_selection.Any(cue => record.CueIds.Contains(cue.Id) ||
                cue.SourceRange is { } range && record.FirstWord is { } first && record.LastWord is { } last && range.First <= last && range.Last >= first)) continue;
            var row = new RequestHistoryRow(record);
            if (Search.Length > 0 && !(row.Started + row.Summary + row.Detail + record.Unit).Contains(Search, StringComparison.OrdinalIgnoreCase)) continue;
            Rows.Add(row);
        }
        Selected = Rows.FirstOrDefault(row => row.Record.Id == id) ?? Rows.FirstOrDefault();
    }

    private async Task LoadAsync(RequestHistoryRow? row)
    {
        var revision = ++_detailRevision;
        ClearDetail();
        if (row is null) return;
        try
        {
            var record = await GenerationAuditTrail.ReadAsync(_directory, row.Record.Id);
            if (revision != _detailRevision || record is null) return;
            _loaded = record;
            RequestText = record.Request.Length > 0 ? record.Request : "没有已发送请求正文（缓存命中、准备失败或记录未完成）。\n\n逻辑请求：\n" + record.LogicalRequest;
            ResponseText = record.Response.Length > 0 ? record.Response : "没有原始正常返回；服务错误仅保存安全分类与状态。";
            ContentText = record.Content;
            CandidateText = record.Candidate.Length > 0 ? record.Candidate : "此记录没有程序处理结果。";
            ValidationText = JsonSerializer.Serialize(new ValidationPreview(record.State, record.Detail, record.AcceptedIds, record.ParentId,
                record.CacheSource, record.FinishReason, record.GeneratedTokens, record.StartedAt, record.FinishedAt), DesktopJson.Files.ValidationPreview)
                + (record.Preparation.Length == 0 ? "" : "\n\n实际提示词准备：\n" + record.Preparation);
            foreach (var reference in record.Origins) Origins.Add(reference);
            Origin = Origins.FirstOrDefault();
            OnPropertyChanged(nameof(HasOrigins)); OnPropertyChanged(nameof(CanFollowParent));
        }
        catch (Exception e) { if (revision == _detailRevision) { ValidationText = "记录读取失败。"; reportError(e); } }
    }
    private void ClearDetail()
    {
        _loaded = null; Origins.Clear(); Origin = null;
        RequestText = ResponseText = ContentText = CandidateText = ValidationText = "";
        OnPropertyChanged(nameof(HasOrigins)); OnPropertyChanged(nameof(CanFollowParent));
    }

    [RelayCommand]
    private async Task FollowParentAsync()
    {
        if (_loaded is null) return;
        var reference = Origin ?? new GenerationAuditReference(_directory, _loaded.ParentId);
        if (reference.Directory == ".") reference = reference with { Directory = _directory };
        try
        {
            if (!InsideRoot(reference.Directory) || !File.Exists(Path.Combine(GenerationAuditTrail.EntryDirectory(reference.Directory, reference.Id), "record.json")))
            { Status = "原调用记录已不存在或不在应用数据目录内。"; return; }
            await OpenAsync(reference.Directory, "原调用记录", []);
            Selected = Rows.FirstOrDefault(row => row.Record.Id == reference.Id);
        }
        catch (Exception e) { reportError(e); }
    }

    [RelayCommand]
    private async Task CopyAsync()
    {
        try { await copy(SelectedText); Status = "已复制当前页。"; } catch (Exception e) { reportError(e); }
    }
    [RelayCommand]
    private void OpenDirectory()
    {
        try
        {
            if (_directory.Length > 0 && InsideRoot(_directory) && Directory.Exists(Path.Combine(_directory, "Audit")))
                Process.Start(new ProcessStartInfo(Path.Combine(_directory, "Audit")) { UseShellExecute = true });
        }
        catch (Exception e) { reportError(e); }
    }
    private bool InsideRoot(string path) => Path.GetFullPath(path).StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar,
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}
