using CommunityToolkit.Mvvm.ComponentModel;

namespace Cuelify.Desktop.ViewModels;

public partial class MainWindowViewModel
{
    private GenerationAuditViewModel? _requests;
    public GenerationAuditViewModel Requests => _requests ??= new(_store.Root, _dialogs.CopyTextAsync, ReportError);
    [ObservableProperty] private int logsTabIndex;
    internal async Task ShowRequestHistoryAsync(string directory, string title, IReadOnlyList<CueRow> selection)
    {
        Page = AppPage.Logs; LogsTabIndex = 1;
        try { await Requests.OpenAsync(directory, title, selection); } catch (Exception e) { ReportError(e); }
    }
}
