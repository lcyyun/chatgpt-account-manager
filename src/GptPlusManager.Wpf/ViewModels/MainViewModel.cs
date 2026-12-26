using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Reflection;
using System.Windows.Data;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GptPlusManager.Core.Codex;
using GptPlusManager.Core.Models;
using GptPlusManager.Core.Network;
using GptPlusManager.Core.Services;
using GptPlusManager.Wpf.Infrastructure;
using GptPlusManager.Wpf.Services;

namespace GptPlusManager.Wpf.ViewModels;

public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private readonly IAccountManagerService _service;
    private readonly IProviderManagerService _providers;
    private readonly IUiService _ui;
    private readonly DispatcherTimer _clock;
    private CancellationTokenSource? _toastCancellation;

    public MainViewModel(IAccountManagerService service, IProviderManagerService providers, IUiService ui)
    {
        _service = service;
        _providers = providers;
        _ui = ui;
        AccountsView = CollectionViewSource.GetDefaultView(Accounts);
        AccountsView.Filter = FilterAccount;
        InitializeCommand = new AsyncRelayCommand(InitializeAsync, () => !IsBusy);
        AddAccountCommand = new RelayCommand(AddAccount, () => !IsBusy && !AccountLoadFailed);
        ExportCommand = new RelayCommand(() => ExportWindow.ShowDialog(_service, _ui), () => !IsBusy && !AccountLoadFailed);
        PreviewProviderCommand = new AsyncRelayCommand(PreviewProviderAsync, () => !IsBusy);
        RestoreConfigCommand = new AsyncRelayCommand(RestoreConfigAsync, () => !IsBusy);
        ApplyProviderCommand = new AsyncRelayCommand(ApplyProviderAsync, () => !IsBusy);
        OpenExportsFolderCommand = new RelayCommand(OpenExportsFolder);
        QueryAllCommand = new AsyncRelayCommand(QueryAllAsync, () => !IsBusy && !IsQueryingAll && !_service.KeepAlive.IsRunning && Accounts.Count > 0);
        SmartSwitchCommand = new AsyncRelayCommand(SmartSwitchAsync, () => !IsBusy && Accounts.Any(x => x.IsAuthorized && !x.IsInvalid));
        SwitchBackToOfficialCommand = new AsyncRelayCommand(SwitchBackToOfficialAsync, () => !IsBusy);
        RestartCodexCommand = new AsyncRelayCommand(RestartCodexAsync, () => !IsBusy);
        ToggleKeepAliveCommand = new AsyncRelayCommand(ToggleKeepAliveAsync, () => !IsBusy);
        SetKeepAliveIntervalCommand = new AsyncRelayCommand<string>(SetKeepAliveIntervalAsync, _ => !IsBusy);
        ToggleThemeCommand = new RelayCommand(ToggleTheme);
        SetCardViewCommand = new RelayCommand(() => IsCompactListView = false);
        SetListViewCommand = new RelayCommand(() => IsCompactListView = true);
        CheckUpdateCommand = new AsyncRelayCommand(() => CheckUpdateAsync(interactive: true), () => !IsBusy);
        ThemeLabel = ThemeService.ThemeLabel;
        _autoRestartCodex = ThemeService.AutoRestartCodex;
        _isCompactListView = ThemeService.CompactListView;
        _clock = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, OnClockTick, Dispatcher.CurrentDispatcher);
        _clock.Start();
        OnClockTick(this, EventArgs.Empty);
    }

    public ObservableCollection<AccountViewModel> Accounts { get; } = [];
    public ICollectionView AccountsView { get; }

    [ObservableProperty] private string _searchText = string.Empty;
    [ObservableProperty] private string _selectedPlanFilter = PlanFilterAll;
    [ObservableProperty] private string _selectedStatusFilter = StatusFilterAll;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private bool _isQueryingAll;
    [ObservableProperty] private double _queryAllProgress;
    [ObservableProperty] private bool _accountLoadFailed;
    [ObservableProperty] private bool _isSavingOrder;
    [ObservableProperty] private string _globalTotpCountdown = "30s";
    [ObservableProperty] private string _themeLabel = string.Empty;
    [ObservableProperty] private int _globalTotpRemaining = 30;
    [ObservableProperty] private string _statusText = "正在读取现有账号";
    [ObservableProperty] private bool _isToastVisible;
    [ObservableProperty] private bool _isToastError;
    [ObservableProperty] private string _toastMessage = string.Empty;
    [ObservableProperty] private bool _autoRestartCodex = true;
    [ObservableProperty] private bool _isCompactListView;
    [ObservableProperty] private bool _hasUpdateAvailable;
    [ObservableProperty] private string _latestUpdateVersion = string.Empty;
    [ObservableProperty] private CodexRoutingMode _routingMode = CodexRoutingMode.Official;
    [ObservableProperty] private string _activeProviderDisplayName = string.Empty;
    [ObservableProperty] private string _activeThirdPartyModel = string.Empty;

    public bool IsThirdPartyMode => RoutingMode == CodexRoutingMode.ThirdParty;
    public bool IsOfficialMode => RoutingMode == CodexRoutingMode.Official;
    public bool IsKeepAliveEnabled => _service.KeepAlive.Enabled;
    public double KeepAliveIntervalHours => _service.KeepAlive.IntervalHours;
    public string UpdateMenuHeader => HasUpdateAvailable && !string.IsNullOrWhiteSpace(LatestUpdateVersion)
        ? $"检查更新（发现 {LatestUpdateVersion}）"
        : "检查更新";

    public string CodexStatusText
    {
        get
        {
            if (IsThirdPartyMode)
            {
                var provider = string.IsNullOrWhiteSpace(ActiveProviderDisplayName)
                    ? "自定义供应商"
                    : ActiveProviderDisplayName;
                var modelSuffix = string.IsNullOrWhiteSpace(ActiveThirdPartyModel)
                    ? string.Empty
                    : $"（{ActiveThirdPartyModel}）";
                return $"Codex：第三方 · {provider}{modelSuffix}";
            }

            var current = Accounts.FirstOrDefault(x => x.IsCurrentCodex && !x.IsInvalid);
            if (current is null)
            {
                return "Codex：官方模式";
            }

            return current.HasPrimaryUsage
                ? $"Codex：官方 · {current.Email}（{current.PlanDisplayName} · 5h 剩 {current.PrimaryRemaining:0}%）"
                : $"Codex：官方 · {current.Email}";
        }
    }

    public bool CanReorder => string.IsNullOrWhiteSpace(SearchText)
        && SelectedPlanFilter == PlanFilterAll
        && SelectedStatusFilter == StatusFilterAll
        && !IsCompactListView
        && !IsBusy
        && !IsQueryingAll
        && !IsSavingOrder;
    public int VisibleAccountCount => AccountsView.Cast<object>().Count();
    public int InvalidAccountCount => Accounts.Count(x => x.IsInvalid);

    public string AccountCountsSummary
    {
        get
        {
            var parts = new List<string>
            {
                $"可见 {VisibleAccountCount}",
                $"有效 {Accounts.Count(x => x.Status == AccountStatus.Active)}"
            };
            var count401 = Accounts.Count(x => x.Status == AccountStatus.Unauthorized401);
            var countExpired = Accounts.Count(x => x.Status == AccountStatus.Expired);
            var countBanned = Accounts.Count(x => x.Status == AccountStatus.Banned);
            var countInvalid = Accounts.Count(x => x.Status == AccountStatus.Invalid);
            if (count401 > 0) parts.Add($"401 {count401}");
            if (countExpired > 0) parts.Add($"过期 {countExpired}");
            if (countBanned > 0) parts.Add($"封号 {countBanned}");
            if (countInvalid > 0) parts.Add($"无效 {countInvalid}");
            return string.Join(" · ", parts);
        }
    }
    public string KeepAliveText => !_service.KeepAlive.Enabled ? "保活：关" :
        _service.KeepAlive.IsRunning ? "保活中" : $"保活 · {_service.KeepAlive.IntervalHours:0.##}h";
    public string KeepAliveHint
    {
        get
        {
            var plan = _service.KeepAlive;
            var last = plan.LastRun?.ToLocalTime().ToString("MM-dd HH:mm") ?? "暂无记录";
            var next = plan.NextRun?.ToLocalTime().ToString("MM-dd HH:mm") ?? "已关闭";
            return $"仅在程序运行时静默刷新已授权账号\n上次执行：{last}\n下次执行：{next}";
        }
    }

    public const string PlanFilterAll = "全部";
    public const string PlanFilterUnknown = "未知";
    public const string StatusFilterAll = "全部状态";

    /// <summary>套餐筛选的可选项。匹配规则：包含（忽略大小写）；「未知」= 套餐名为空（从未查过用量）。</summary>
    public IReadOnlyList<string> PlanFilterOptions { get; } = [PlanFilterAll, "Plus", "Pro", "Free", PlanFilterUnknown];

    /// <summary>账号状态筛选可选项。</summary>
    public IReadOnlyList<string> StatusFilterOptions { get; } = [StatusFilterAll, "有效", "401", "过期", "封号", "无效"];

    partial void OnSelectedPlanFilterChanged(string value)
    {
        // 筛选与搜索一样，都会让可见集合与持久化顺序脱节，拖拽必须禁用。
        AccountsView.Refresh();
        NotifyCounts();
        OnPropertyChanged(nameof(CanReorder));
    }

    partial void OnSelectedStatusFilterChanged(string value)
    {
        AccountsView.Refresh();
        NotifyCounts();
        OnPropertyChanged(nameof(CanReorder));
    }

    /// <summary>
    /// 工具栏按已选中的路由模式应用修改。切回官方由单选按钮执行。
    /// </summary>
    public string ApplyProviderLabel => RoutingMode == CodexRoutingMode.Official
        ? "启用并重启 Codex"
        : "重新应用并重启";

    /// <summary>由 MainWindow 在 ProviderPage 报告模式变化时调用。</summary>
    public void SetRoutingMode(CodexRoutingMode mode) => UpdateRoutingStatus(mode);

    /// <summary>同步全局 Codex 路由模式、供应商名与模型名。</summary>
    public void UpdateRoutingStatus(CodexRoutingMode mode, string? providerName = null, string? model = null)
    {
        RoutingMode = mode;
        if (providerName is not null) ActiveProviderDisplayName = providerName;
        if (model is not null) ActiveThirdPartyModel = model;
        if (mode == CodexRoutingMode.Official)
        {
            ActiveProviderDisplayName = string.Empty;
            ActiveThirdPartyModel = string.Empty;
        }
        NotifyRoutingStatus();
    }

    private void NotifyRoutingStatus()
    {
        OnPropertyChanged(nameof(IsThirdPartyMode));
        OnPropertyChanged(nameof(IsOfficialMode));
        OnPropertyChanged(nameof(CodexStatusText));
        OnPropertyChanged(nameof(ApplyProviderLabel));
    }

    /// <summary>导出目录，显示在状态栏并提供一键打开。</summary>
    public string ExportsDirectory => _service.ExportsDirectory;
    public IAsyncRelayCommand InitializeCommand { get; }
    public IRelayCommand AddAccountCommand { get; }
    public IRelayCommand ExportCommand { get; }

    /// <summary>
    /// 「第三方」页面的动作。页面本身是 ProviderPage（有状态、含输入框），
    /// 由 MainWindow 在创建时注入；ViewModel 只负责把工具栏按钮连过去。
    /// </summary>
    public IAsyncRelayCommand PreviewProviderCommand { get; }
    public IAsyncRelayCommand RestoreConfigCommand { get; }
    public IAsyncRelayCommand ApplyProviderCommand { get; }

    /// <summary>由 MainWindow 在构造 ProviderPage 后注入。</summary>
    public ProviderPage? ProviderPage { get; set; }
    public IRelayCommand OpenExportsFolderCommand { get; }
    public IAsyncRelayCommand QueryAllCommand { get; }
    public IAsyncRelayCommand SmartSwitchCommand { get; }
    public IAsyncRelayCommand SwitchBackToOfficialCommand { get; }
    public IAsyncRelayCommand RestartCodexCommand { get; }
    public IAsyncRelayCommand ToggleKeepAliveCommand { get; }
    public IAsyncRelayCommand<string> SetKeepAliveIntervalCommand { get; }
    public IRelayCommand ToggleThemeCommand { get; }
    public IRelayCommand SetCardViewCommand { get; }
    public IRelayCommand SetListViewCommand { get; }

    /// <summary>与 GitHub Releases 对比版本，发现新版给出下载入口。</summary>
    public IAsyncRelayCommand CheckUpdateCommand { get; }

    partial void OnSearchTextChanged(string value) { AccountsView.Refresh(); NotifyCounts(); OnPropertyChanged(nameof(CanReorder)); }
    partial void OnAutoRestartCodexChanged(bool value) => ThemeService.SetAutoRestartCodex(value);
    partial void OnIsCompactListViewChanged(bool value)
    {
        ThemeService.SetCompactListView(value);
        OnPropertyChanged(nameof(CanReorder));
    }
    partial void OnHasUpdateAvailableChanged(bool value) => OnPropertyChanged(nameof(UpdateMenuHeader));
    partial void OnLatestUpdateVersionChanged(string value) => OnPropertyChanged(nameof(UpdateMenuHeader));
    partial void OnIsQueryingAllChanged(bool value)
    {
        QueryAllCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanReorder));
    }
    partial void OnIsBusyChanged(bool value)
    {
        InitializeCommand.NotifyCanExecuteChanged();
        AddAccountCommand.NotifyCanExecuteChanged();
        ExportCommand.NotifyCanExecuteChanged();
        PreviewProviderCommand.NotifyCanExecuteChanged();
        RestoreConfigCommand.NotifyCanExecuteChanged();
        ApplyProviderCommand.NotifyCanExecuteChanged();
        QueryAllCommand.NotifyCanExecuteChanged();
        SmartSwitchCommand.NotifyCanExecuteChanged();
        SwitchBackToOfficialCommand.NotifyCanExecuteChanged();
        RestartCodexCommand.NotifyCanExecuteChanged();
        ToggleKeepAliveCommand.NotifyCanExecuteChanged(); CheckUpdateCommand.NotifyCanExecuteChanged();
        SetKeepAliveIntervalCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanReorder));
    }

    private void NotifyKeepAlive()
    {
        OnPropertyChanged(nameof(KeepAliveText));
        OnPropertyChanged(nameof(KeepAliveHint));
        OnPropertyChanged(nameof(IsKeepAliveEnabled));
        OnPropertyChanged(nameof(KeepAliveIntervalHours));
        QueryAllCommand.NotifyCanExecuteChanged();
    }
    partial void OnIsSavingOrderChanged(bool value) => OnPropertyChanged(nameof(CanReorder));

    public AccountViewModel[] CaptureOrder() => Accounts.ToArray();

    public int GetGroupStart(bool invalid) => invalid ? Accounts.Count(x => !x.IsInvalid) : 0;
    public int GetGroupEnd(bool invalid) => invalid ? Accounts.Count : Accounts.Count(x => !x.IsInvalid);

    public int PreviewMove(AccountViewModel source, int insertionBoundary)
    {
        if (!CanReorder) return Accounts.IndexOf(source);
        var oldIndex = Accounts.IndexOf(source);
        if (oldIndex < 0) return oldIndex;
        var min = GetGroupStart(source.IsInvalid);
        var maxBoundary = GetGroupEnd(source.IsInvalid);
        insertionBoundary = Math.Clamp(insertionBoundary, min, maxBoundary);
        var newIndex = AccountOrdering.ResolveMoveIndex(oldIndex, insertionBoundary, min, maxBoundary);
        if (newIndex != oldIndex) Accounts.Move(oldIndex, newIndex);
        return newIndex;
    }

    public void RestoreOrder(IReadOnlyList<AccountViewModel> original)
    {
        for (var desired = 0; desired < original.Count; desired++)
        {
            var current = Accounts.IndexOf(original[desired]);
            if (current >= 0 && current != desired) Accounts.Move(current, desired);
        }
    }

    public async Task CommitOrderAsync(IReadOnlyList<AccountViewModel> original)
    {
        if (IsSavingOrder) return;
        IsSavingOrder = true;
        try
        {
            await _service.SaveOrderAsync(Accounts.Select(x => x.Id).ToArray());
            ShowToast("账号顺序已保存", false);
        }
        catch (Exception ex)
        {
            RestoreOrder(original);
            ShowToast(ex.Message, true);
        }
        finally { IsSavingOrder = false; }
    }

    public async Task MoveAccountAsync(AccountViewModel source, AccountViewModel target)
    {
        if (!CanReorder || ReferenceEquals(source, target) || source.IsInvalid != target.IsInvalid) return;
        var original = CaptureOrder();
        var targetIndex = Accounts.IndexOf(target);
        PreviewMove(source, targetIndex);
        await CommitOrderAsync(original);
    }

    public void ShowToast(string message, bool isError)
    {
        _toastCancellation?.Cancel(); _toastCancellation = new CancellationTokenSource();
        ToastMessage = message; IsToastError = isError; IsToastVisible = true;
        _ = HideToastAsync(_toastCancellation.Token);
    }

    private async Task InitializeAsync()
    {
        await RunGlobalAsync(async ct =>
        {
            await ReloadFromServiceAsync(ct);
            await _service.KeepAlive.InitializeAsync(ct);
            NotifyKeepAlive();
        }, null);

        // 启动后静默检查一次更新：只在确有新版时提示，失败不打扰。
        _ = RunStartupUpdateCheckAsync();
    }

    /// <summary>启动时的静默更新检查。任何结果都不抛出、失败不打扰。</summary>
    private async Task RunStartupUpdateCheckAsync()
    {
        try
        {
            // 等界面完全起来再查，别抢启动时的状态提示。
            await Task.Delay(TimeSpan.FromSeconds(5));
            await CheckUpdateAsync(interactive: false);
        }
        catch
        {
            // 静默检查永远不打扰用户。
        }
    }

    /// <summary>
    /// 检查更新：与 GitHub Releases 对比当前版本。
    ///
    /// <para><paramref name="interactive"/>=true 是用户点按钮——三种结果都要给反馈；
    /// false 是启动时的静默检查——只在确有新版本时提示。</para>
    /// </summary>
    private async Task CheckUpdateAsync(bool interactive)
    {
        var current = CurrentVersionString();
        var result = await new UpdateChecker().CheckAsync(current);

        if (!result.IsSuccess)
        {
            if (interactive) ShowToast("检查更新失败：" + result.Error, true);
            return;
        }

        if (!result.UpdateAvailable)
        {
            HasUpdateAvailable = false;
            LatestUpdateVersion = string.Empty;
            if (interactive) ShowToast($"已是最新版本（{current}）", false);
            return;
        }

        HasUpdateAvailable = true;
        LatestUpdateVersion = result.LatestVersion ?? string.Empty;

        if (!interactive)
        {
            ShowToast($"发现新版本 {result.LatestVersion}（当前 {current}），可在右上角 ⚙ 菜单下载", false);
            return;
        }

        var message = $"发现新版本 {result.LatestVersion}（当前 {current}）"
            + (result.PublishedAt.HasValue ? $"，发布于 {result.PublishedAt:yyyy-MM-dd}" : string.Empty)
            + "\n\n打开下载页？";
        if (result.ReleaseUrl is not null && _ui.Ask("检查更新", message))
        {
            _ui.OpenUrl(result.ReleaseUrl);
        }
    }

    /// <summary>当前程序版本（InformationalVersion 去掉构建元数据，如 0.7.1+abc → 0.7.1）。</summary>
    private static string CurrentVersionString()
    {
        var asm = System.Reflection.Assembly.GetExecutingAssembly();
        var v = asm.GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? asm.GetName().Version?.ToString()
            ?? "0.0.0";
        var plus = v.IndexOf('+');
        return plus >= 0 ? v[..plus] : v;
    }

    private void OpenExportsFolder() => _ui.RevealInExplorer(_service.ExportsDirectory);

    private async Task ReloadFromServiceAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<AccountSnapshot> snapshots;
        try
        {
            snapshots = await _service.LoadAccountsAsync(cancellationToken);
        }
        catch
        {
            AccountLoadFailed = true;
            StatusText = "账号加载失败，已暂停写入";
            throw;
        }
        AccountLoadFailed = false;
        Accounts.Clear();
        foreach (var snapshot in snapshots) Accounts.Add(CreateAccount(snapshot));
        StatusText = $"{Accounts.Count} 个账号 · 数据已从现有目录加载";
        ApplyDefaultOrdering();
        OnClockTick(this, EventArgs.Empty);
        NotifyCounts();
        NotifyRoutingStatus();
        QueryAllCommand.NotifyCanExecuteChanged();
        SmartSwitchCommand.NotifyCanExecuteChanged();
    }

    private void AddAccount()
    {
        // 弹窗内分「手动添加 / 批量导入」两页；任一页提交后都重新载入列表。
        if (AccountEditorWindow.ShowAddDialog(_service, _ui)) _ = RunGlobalAsync(ReloadFromServiceAsync, null);
    }

    private async Task EditAccountAsync(AccountViewModel account)
    {
        var request = AccountEditorWindow.ShowDialog(account.ToEditRequest());
        if (request is null) return;
        await account.ApplyEditAsync(request); AccountsView.Refresh(); NotifyCounts();
    }

    private async Task DeleteAccountAsync(AccountViewModel account)
    {
        if (!_ui.Confirm("删除账号", $"确定删除 {account.Email}？账号数据和本地授权令牌将不再从界面访问。")) return;
        await _service.DeleteAccountAsync(account.Id); Accounts.Remove(account); NotifyCounts();
        NotifyRoutingStatus();
        QueryAllCommand.NotifyCanExecuteChanged();
        SmartSwitchCommand.NotifyCanExecuteChanged();
        ShowToast("账号已删除", false);
    }

    private async Task QueryAllAsync()
    {
        if (IsQueryingAll || IsBusy) return;
        IsQueryingAll = true;
        QueryAllProgress = 0;
        try
        {
            var targets = Accounts.Where(x => x.IsAuthorized && !x.IsInvalid && !x.IsAuthorizing && !x.IsBusy).ToArray();
            if (targets.Length == 0)
            {
                StatusText = "没有可查询的已授权账号";
                ShowToast(StatusText, false);
                return;
            }
            var done = 0; var failed = 0;
            StatusText = $"正在查询用量 0/{targets.Length}（非阻塞，可继续复制与搜索）";
            foreach (var account in targets)
            {
                if (!await account.QueryUsageFromBatchAsync()) failed++;
                done++;
                QueryAllProgress = Math.Round((double)done / targets.Length * 100);
                StatusText = $"正在查询用量 {done}/{targets.Length}（非阻塞，可继续复制与搜索）";
            }
            StatusText = $"用量已刷新 · {targets.Length - failed} 成功" + (failed > 0 ? $" · {failed} 失败" : string.Empty);
            NotifyCounts();
            NotifyRoutingStatus();
            SmartSwitchCommand.NotifyCanExecuteChanged();
            ShowToast(StatusText, failed > 0);
        }
        finally
        {
            IsQueryingAll = false;
            QueryAllProgress = 0;
        }
    }

    private async Task SwitchToOfficialAccountAsync(AccountViewModel account)
    {
        await _service.SwitchCodexAsync(account.Id);
        var switchedFromThirdParty = false;
        try
        {
            var status = await _providers.GetStatusAsync();
            if (status.Mode == CodexRoutingMode.ThirdParty)
            {
                await _providers.ApplyOfficialAsync();
                switchedFromThirdParty = true;
                UpdateRoutingStatus(CodexRoutingMode.Official);
                if (ProviderPage is not null) await ProviderPage.RefreshStatusAsync();
            }
        }
        catch
        {
            // 若未配置或读取 config.toml 失败，不阻塞 auth.json 切换结果。
        }

        foreach (var item in Accounts)
        {
            item.IsCurrentCodex = ReferenceEquals(item, account);
        }
        AccountsView.Refresh();
        NotifyCounts();
        NotifyRoutingStatus();

        if (AutoRestartCodex)
        {
            await _service.RestartCodexAsync();
            var prefix = switchedFromThirdParty ? "已切回官方并切换至" : "已切换到";
            var message = $"{prefix} {account.Email} 并重启 Codex";
            StatusText = message;
            ShowToast(message, false);
        }
        else
        {
            var prefix = switchedFromThirdParty ? "已切回官方并切换至" : "已切换到";
            var message = $"{prefix} {account.Email}（未自动重启）";
            StatusText = message;
            ShowToast(message, false);
        }
    }

    private async Task SmartSwitchAsync()
    {
        var candidates = Accounts
            .Where(x => x.IsAuthorized && !x.IsInvalid && !x.IsAuthorizing && !x.IsBusy)
            .OrderByDescending(x => x.HasPrimaryUsage)
            .ThenByDescending(x => x.HasPrimaryUsage ? x.PrimaryRemaining : -1)
            .ThenByDescending(x => x.HasSecondaryUsage ? x.SecondaryRemaining : -1)
            .ThenBy(x => x.PlanSortKey)
            .ToArray();

        if (candidates.Length == 0)
        {
            ShowToast("没有可切换的已授权账号", true);
            return;
        }

        var best = candidates[0];
        if (IsOfficialMode && best.IsCurrentCodex)
        {
            ShowToast($"当前 {best.Email} 已是余量最高账号（5h 剩 {best.PrimaryRemaining:0}%）", false);
            return;
        }

        await RunGlobalAsync(async _ => await SwitchToOfficialAccountAsync(best), null);
    }

    private async Task SwitchBackToOfficialAsync()
    {
        await RunGlobalAsync(async ct =>
        {
            await _providers.ApplyOfficialAsync(ct);
            UpdateRoutingStatus(CodexRoutingMode.Official);
            if (ProviderPage is not null) await ProviderPage.RefreshStatusAsync();
            if (AutoRestartCodex)
            {
                await _service.RestartCodexAsync(ct);
            }
            await RefreshCurrentAccountAsync();
            var tail = AutoRestartCodex ? "并已重启 Codex" : "（未自动重启）";
            var message = $"已切回官方模式 {tail}";
            StatusText = message;
            ShowToast(message, false);
        }, null);
    }

    private async Task RestartCodexAsync()
    {
        if (!_ui.Confirm("重启 Codex", "正在运行的 ChatGPT / Codex 任务会被中断，确定继续？")) return;
        await RunGlobalAsync(_service.RestartCodexAsync, "ChatGPT / Codex 已重新启动");
    }

    private void ToggleTheme()
    {
        ThemeService.Toggle();
        ThemeLabel = ThemeService.ThemeLabel;
    }

    private Task ToggleKeepAliveAsync() =>
        ConfigureKeepAliveAsync(!_service.KeepAlive.Enabled, _service.KeepAlive.IntervalHours);

    private Task SetKeepAliveIntervalAsync(string? hours) =>
        int.TryParse(hours, out var interval) ? ConfigureKeepAliveAsync(true, interval) : Task.CompletedTask;

    private Task ConfigureKeepAliveAsync(bool enabled, double hours) => RunGlobalAsync(async ct =>
    {
        await _service.KeepAlive.ConfigureAsync(enabled, hours, ct);
        NotifyKeepAlive();
    }, enabled ? $"已开启保活，每 {hours:0.##} 小时一次" : "保活已关闭");

    private async Task RunKeepAliveAsync()
    {
        try
        {
            var task = _service.KeepAlive.RunIfDueAsync(async ct =>
            {
                var succeeded = 0;
                var failed = 0;
                foreach (var card in Accounts.ToArray())
                {
                    ct.ThrowIfCancellationRequested();
                    if (!Accounts.Contains(card)) continue;
                    var result = await card.RefreshForKeepAliveAsync(ct);
                    if (result == true) succeeded++;
                    if (result == false) failed++;
                }
                return new KeepAliveRunResult(succeeded, failed);
            });
            NotifyKeepAlive();
            if (await task is { } result)
            {
                StatusText = $"保活完成 · {result.Succeeded} 成功 · {result.Failed} 失败";
                AccountsView.Refresh();
                NotifyCounts();
                NotifyRoutingStatus();
            }
        }
        catch (Exception) { StatusText = "保活未完成，5 分钟后重试"; }
        finally { NotifyKeepAlive(); }
    }

    private AccountViewModel CreateAccount(AccountSnapshot snapshot) =>
        new(snapshot, _service, _ui, EditAccountAsync, DeleteAccountAsync, OnAccountStateChanged,
            OnAccountValidityChanged, OnAccountPlanChanged, ShowToast, SwitchToOfficialAccountAsync);

    /// <summary>仅刷新显示状态（Codex 标记、授权状态等），不改变账号顺序。</summary>
    private void OnAccountStateChanged(AccountViewModel changed)
    {
        if (changed.IsCurrentCodex)
            foreach (var account in Accounts.Where(x => !ReferenceEquals(x, changed))) account.IsCurrentCodex = false;
        AccountsView.Refresh();
        NotifyCounts();
        NotifyRoutingStatus();
        SmartSwitchCommand.NotifyCanExecuteChanged();
    }

    /// <summary>有效 / 无效状态变化时，把卡片移入对应分组并保存顺序。</summary>
    private async void OnAccountValidityChanged(AccountViewModel changed)
    {
        OnAccountStateChanged(changed);
        await ApplyDefaultOrderingAsync(commit: true);
        NotifyCounts();
    }

    /// <summary>
    /// 套餐变化（查用量后）时的默认重排。不落盘：持久化的顺序只承担
    /// "同一档内的手动排序"，档位本身每次加载都会重新推导。
    /// </summary>
    private void OnAccountPlanChanged(AccountViewModel changed) => ApplyDefaultOrdering();

    /// <summary>
    /// 默认排序：订阅优先、无效沉底；同一档内保持用户手动排的顺序。
    /// </summary>
    private async Task ApplyDefaultOrderingAsync(bool commit)
    {
        var before = CaptureOrder();
        ApplyDefaultOrdering();
        NotifyCounts();
        if (commit && !before.SequenceEqual(Accounts)) await CommitOrderAsync(before);
    }

    private void ApplyDefaultOrdering() =>
        RestoreOrder(AccountOrdering.StableOrdered(Accounts, a => a.PlanSortKey));

    private bool FilterAccount(object item)
    {
        if (item is not AccountViewModel a) return false;

        // 套餐筛选：null/空 = 套餐未知（从未查过用量的账号）
        if (SelectedPlanFilter != PlanFilterAll)
        {
            var plan = a.PlanName;
            var matches = string.IsNullOrEmpty(plan)
                ? SelectedPlanFilter == PlanFilterUnknown
                : SelectedPlanFilter == PlanFilterUnknown
                    ? false
                    : plan.Contains(SelectedPlanFilter, StringComparison.OrdinalIgnoreCase);
            if (!matches) return false;
        }

        if (SelectedStatusFilter != StatusFilterAll)
        {
            var statusMatches = SelectedStatusFilter switch
            {
                "有效" => a.Status == AccountStatus.Active,
                "401" => a.Status == AccountStatus.Unauthorized401,
                "过期" => a.Status == AccountStatus.Expired,
                "封号" => a.Status == AccountStatus.Banned,
                "无效" => a.Status == AccountStatus.Invalid,
                _ => true
            };
            if (!statusMatches) return false;
        }

        return string.IsNullOrWhiteSpace(SearchText)
            || a.Email.Contains(SearchText, StringComparison.OrdinalIgnoreCase)
            || a.Note.Contains(SearchText, StringComparison.OrdinalIgnoreCase)
            || a.PlanName.Contains(SearchText, StringComparison.OrdinalIgnoreCase);
    }

    private void OnClockTick(object? sender, EventArgs e)
    {
        var now = DateTimeOffset.Now; var seconds = 30 - (int)(now.ToUnixTimeSeconds() % 30);
        GlobalTotpRemaining = seconds; GlobalTotpCountdown = $"{seconds:00}s";
        foreach (var account in Accounts) account.Tick(now);
        if (!IsBusy && !IsQueryingAll && !AccountLoadFailed && !IsSavingOrder && _service.KeepAlive.IsDue)
            _ = RunKeepAliveAsync();
    }

    private async Task RunGlobalAsync(Func<CancellationToken, Task> action, string? success)
    {
        if (IsBusy) return; IsBusy = true;
        try { await action(CancellationToken.None); if (success is not null) ShowToast(success, false); }
        catch (Exception ex) { ShowToast(ex.Message, true); }
        finally { IsBusy = false; }
    }

    private async Task HideToastAsync(CancellationToken token)
    {
        try { await Task.Delay(2600, token); IsToastVisible = false; } catch (OperationCanceledException) { }
    }

    private void NotifyCounts()
    {
        OnPropertyChanged(nameof(CanReorder));
        OnPropertyChanged(nameof(VisibleAccountCount));
        OnPropertyChanged(nameof(InvalidAccountCount));
        OnPropertyChanged(nameof(AccountCountsSummary));
        SmartSwitchCommand.NotifyCanExecuteChanged();
    }

    private async Task PreviewProviderAsync()
    {
        if (ProviderPage is null) return;
        await RunGlobalAsync(async _ => await ProviderPage.PreviewAsync(), null);
    }

    private async Task RestoreConfigAsync()
    {
        if (ProviderPage is null) return;
        await RunGlobalAsync(async _ => await ProviderPage.RestoreLatestBackupAsync(), null);
    }

    private async Task ApplyProviderAsync()
    {
        if (ProviderPage is null) return;

        // 应用会重启 Codex，属于有外部影响的操作，用忙碌遮罩挡住重复点击。
        await RunGlobalAsync(async _ => await ProviderPage.ApplyAsync(), null);
    }

    /// <summary>切换模式会重启 Codex，账号页的"当前账号"缓存随之过期，重新读一次。</summary>
    public async Task RefreshCurrentAccountAsync()
    {
        try
        {
            var email = await _service.GetCurrentCodexEmailAsync();
            foreach (var account in Accounts)
            {
                account.IsCurrentCodex = !string.IsNullOrWhiteSpace(email)
                    && string.Equals(account.Email, email, StringComparison.OrdinalIgnoreCase);
            }
            NotifyCounts();
            NotifyRoutingStatus();
        }
        catch (Exception)
        {
            // 刷新失败不影响刚完成的切换，不打扰用户。
        }
    }

    public void Dispose()
    {
        _clock.Stop();
        _toastCancellation?.Cancel();
        _service.Dispose();
        _providers.Dispose();
    }
}
