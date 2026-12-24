using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Cuelify.Desktop.Services;
using Cuelify.Core.Media;
using Cuelify.Infrastructure.Media;
using Cuelify.Infrastructure.Speech;
using Cuelify.Infrastructure.Translation.Local;

namespace Cuelify.Desktop.ViewModels;

public partial class MainWindowViewModel
{
    private HttpClient? _crispHttp;
    private ILlamaPackageService _crispPackages = null!;
    [ObservableProperty] private string crispStatus = "";
    [ObservableProperty] private bool isCrispPreparing;
    public string[] SpeechProviderNames { get; } = ["ElevenLabs", "CrispASR"];
    public int SpeechProviderIndex
    {
        get => (int)Settings.SpeechProvider;
        set { if (value is >= 0 and <= 1) Settings.SpeechProvider = (SpeechProvider)value; }
    }
    public bool IsCrispAsr => Settings.SpeechProvider == SpeechProvider.CrispASR;
    public IReadOnlyList<EmbeddedModel> CrispModels => CrispAsrModels.Presets;
    public EmbeddedModel SelectedCrispModel
    {
        get => CrispAsrModels.Get(Settings.CrispModelId);
        set { if (CanConfigure && value is not null) Settings.CrispModelId = value.Id; }
    }
    public bool NeedsCrispAligner => CrispAsrModels.Describe(Settings.CrispModelId).Aligner is not null;
    public double SpeechChunkLimitSeconds => IsCrispAsr ? CrispAsrModels.Describe(Settings.CrispModelId).Chunks.MaximumDuration.TotalSeconds : 36000;
    public string CrispChunkHint => $"当前模型的分片上限为 {SpeechChunkLimitSeconds} 秒。";
    public string CrispFilesStatus => $"运行程序：{(File.Exists(Settings.CrispProgramPath) ? Settings.CrispProgramVersion.Length > 0 ? Settings.CrispProgramVersion : "已选择" : "未准备")}；" +
        $"识别模型：{(File.Exists(Settings.CrispModelPath) ? "已准备" : "未准备")}" +
        (NeedsCrispAligner ? $"；对齐模型：{(File.Exists(Settings.CrispAlignerPath) ? "已准备" : "未准备")}。" : "；使用原生词时间戳。" );
    private void InitializeCrispPackages(ILlamaPackageService? packages)
    {
        _crispHttp = new() { Timeout = Timeout.InfiniteTimeSpan };
        _crispPackages = packages ?? new LlamaPackageService(_crispHttp, RuntimePackageSource.Crisp);
    }
    private void SpeechSettingsChanged(PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(AppSettings.CrispProgramPath) && !_loadingSettings) Settings.CrispProgramVersion = "";
        if (args.PropertyName is nameof(AppSettings.SpeechProvider) or nameof(AppSettings.CrispModelId) or
            nameof(AppSettings.CrispProgramPath) or nameof(AppSettings.CrispProgramVersion) or nameof(AppSettings.CrispModelPath) or nameof(AppSettings.CrispAlignerPath) || _loadingSettings)
        {
            OnPropertyChanged(nameof(SpeechProviderIndex)); OnPropertyChanged(nameof(IsCrispAsr));
            OnPropertyChanged(nameof(SelectedCrispModel)); OnPropertyChanged(nameof(CrispFilesStatus));
            OnPropertyChanged(nameof(NeedsCrispAligner)); OnPropertyChanged(nameof(SpeechChunkLimitSeconds)); OnPropertyChanged(nameof(CrispChunkHint));
            if (args.PropertyName is nameof(AppSettings.SpeechProvider) or nameof(AppSettings.CrispModelId)) CrispStatus = "";
        }
    }
    private IProgress<ModelDownloadProgress> CrispProgress(CancellationToken token, string name) => new Progress<ModelDownloadProgress>(value => Post(token, () =>
    {
        CrispStatus = name + "：" + value.Stage;
        Activity.Update(CrispStatus, new(value.Bytes, value.TotalBytes ?? 0) { Unit = value.Unit }, reset: true);
    }));
    private async Task RunCrispOperationAsync(Func<CancellationToken, Task> action)
    {
        if (!CanConfigure) return;
        IsCrispPreparing = true;
        try
        {
            await ExecuteAsync(async token =>
            {
                try { await action(token); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { CrispStatus = "已取消，可继续下载或重新选择。"; throw; }
                catch { CrispStatus = "准备未完成，请检查错误提示后重试。"; throw; }
            });
        }
        finally { IsCrispPreparing = false; OnPropertyChanged(nameof(CrispFilesStatus)); }
    }
    [RelayCommand(CanExecute = nameof(CanConfigure))]
    private Task DownloadCrispRuntimeAsync() => RunCrispOperationAsync(async token =>
    {
        var installation = await Task.Run(() => _crispPackages.DownloadAsync(_store.RuntimesRoot, CrispProgress(token, "CrispASR"), token), token);
        Settings.CrispProgramPath = installation.ServerPath; Settings.CrispProgramVersion = installation.Version;
        CrispStatus = "CrispASR 已下载并解压，保存设置后用于新的识别。";
    });
    [RelayCommand(CanExecute = nameof(CanConfigure))]
    private Task DownloadCrispModelsAsync() => RunCrispOperationAsync(async token =>
    {
        var model = SelectedCrispModel;
        var file = await Task.Run(() => _downloads.DownloadAsync(model, _store.ModelsRoot, CrispProgress(token, model.Name), token), token);
        Settings.SetSpeechModelFile(model.Id, file);
        if (CrispAsrModels.Describe(model.Id).Aligner is { } aligner)
        {
            file = await Task.Run(() => _downloads.DownloadAsync(aligner, _store.ModelsRoot, CrispProgress(token, "对齐模型"), token), token);
            Settings.SetSpeechModelFile(aligner.Id, file);
        }
        CrispStatus = "模型已下载并校验，保存设置后用于新的识别。";
    });
    [RelayCommand(CanExecute = nameof(CanConfigure))]
    private async Task ChooseCrispProgramAsync()
    {
        var path = await _dialogs.OpenAsync("选择 crispasr.exe", ["crispasr.exe", "*.exe"]);
        if (path is null) return;
        await RunCrispOperationAsync(async token =>
        {
            Activity.Update("检查 CrispASR 运行程序…", reset: true);
            var result = await new ProcessCommandRunner().RunAsync(new(path, ["--help"], TimeSpan.FromSeconds(30)), null, token);
            var details = result.StandardOutput + result.StandardError;
            if (result.ExitCode != 0 || !details.Contains("crispasr", StringComparison.OrdinalIgnoreCase) || !details.Contains("vulkan", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("请选择支持 Vulkan 的完整 CrispASR 运行包中的 crispasr.exe。");
            Settings.CrispProgramPath = Path.GetFullPath(path); Settings.CrispProgramVersion = details.Split('\n')[0].Trim();
            CrispStatus = "运行程序已选择，保存设置后用于新的识别。";
        });
    }
    [RelayCommand(CanExecute = nameof(CanConfigure))]
    private Task ChooseCrispModelAsync() => ChooseCrispFileAsync(false);
    [RelayCommand(CanExecute = nameof(CanConfigure))]
    private Task ChooseCrispAlignerAsync() => ChooseCrispFileAsync(true);
    private async Task ChooseCrispFileAsync(bool aligner)
    {
        var path = await _dialogs.OpenAsync(aligner ? "选择对齐模型" : "选择识别模型", ["*.gguf"]);
        if (path is null) return;
        try
        {
            _ = ModelFileVersion.Read(path);
            using var file = File.OpenRead(path);
            if (aligner) Settings.CrispAlignerPath = Path.GetFullPath(path); else Settings.CrispModelPath = Path.GetFullPath(path);
            CrispStatus = "模型文件已选择，保存设置后用于新的识别。";
        }
        catch (Exception exception) { ReportError(exception); }
    }
    private void RefreshSpeechCommands()
    {
        DownloadCrispRuntimeCommand.NotifyCanExecuteChanged(); DownloadCrispModelsCommand.NotifyCanExecuteChanged();
        ChooseCrispProgramCommand.NotifyCanExecuteChanged(); ChooseCrispModelCommand.NotifyCanExecuteChanged(); ChooseCrispAlignerCommand.NotifyCanExecuteChanged();
    }
}
