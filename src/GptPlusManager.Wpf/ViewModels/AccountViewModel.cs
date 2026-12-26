using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GptPlusManager.Core.Models;
using GptPlusManager.Core.Services;
using GptPlusManager.Wpf.Infrastructure;
using GptPlusManager.Wpf.Services;
using UsageSnapshot = GptPlusManager.Wpf.Services.UsageSnapshot;

namespace GptPlusManager.Wpf.ViewModels;

public sealed partial class AccountViewModel : ObservableObject
{
    private readonly IAccountManagerService _service;
    private readonly IUiService _ui;
    private readonly Func<AccountViewModel, Task> _editRequested;
    private readonly Func<AccountViewModel, Task> _deleteRequested;

    /// <summary>账号状态变化（如 Codex 标记）。只刷新显示，绝不改变列表顺序。</summary>
    private readonly Action<AccountViewModel> _stateChanged;

    /// <summary>账号有效性变化。需要把卡片移入对应的有效 / 无效分组。</summary>
    private readonly Action<AccountViewModel> _validityChanged;

    /// <summary>套餐变化（查用量后升级 / 过期）。默认排序是订阅优先，所以要触发重排。</summary>
    private readonly Action<AccountViewModel> _planChanged;

    private readonly Action<string, bool> _toast;
    private readonly Func<AccountViewModel, Task>? _switchCodexRequested;
    private IAccountAuthorizationSession? _authorizationSession;

    public AccountViewModel(AccountSnapshot s, IAccountManagerService service, IUiService ui,
        Func<AccountViewModel, Task> editRequested, Func<AccountViewModel, Task> deleteRequested,
        Action<AccountViewModel> stateChanged, Action<AccountViewModel> validityChanged,
        Action<AccountViewModel> planChanged, Action<string, bool> toast,
        Func<AccountViewModel, Task>? switchCodexRequested = null)
    {
        _service = service; _ui = ui; _editRequested = editRequested; _deleteRequested = deleteRequested;
        _stateChanged = stateChanged; _validityChanged = validityChanged; _planChanged = planChanged; _toast = toast;
        _switchCodexRequested = switchCodexRequested;
        AuthorizeCommand = new AsyncRelayCommand(StartAuthorizationAsync, () => !IsBusy && !IsAuthorizing);
        ReopenAuthorizationCommand = new RelayCommand(OpenAuthorizationWindow, () => IsAuthorizing);
        CopyAuthorizationUrlCommand = new RelayCommand(CopyAuthorizationUrl, () => IsAuthorizing);
        CancelAuthorizationCommand = new RelayCommand(CancelAuthorization, () => IsAuthorizing);
        QueryUsageCommand = new AsyncRelayCommand(QueryUsageAsync, CanRun);
        EditCommand = new AsyncRelayCommand(() => _editRequested(this), CanRun);
        DeleteCommand = new AsyncRelayCommand(DeleteAsync, CanRun);
        SwitchCodexCommand = new AsyncRelayCommand(SwitchCodexAsync, CanRun);
        ConsumeResetCommand = new AsyncRelayCommand(ConsumeResetAsync, () => CanRun() && ResetCreditsAvailable > 0);
        ToggleInvalidCommand = new AsyncRelayCommand(ToggleInvalidAsync, CanRun);
        SetStatusCommand = new AsyncRelayCommand<string>(SetStatusByNameAsync, _ => CanRun());
        TogglePasswordCommand = new RelayCommand(() => IsPasswordVisible = !IsPasswordVisible);
        ToggleSecretCommand = new RelayCommand(() => IsSecretVisible = !IsSecretVisible);
        ToggleCodeCommand = new RelayCommand(() => IsCodeVisible = !IsCodeVisible);
        CopyEmailCommand = new RelayCommand(() => Copy(Email, "邮箱"));
        CopyPasswordCommand = new RelayCommand(() => Copy(Password, "密码"));
        CopySecretCommand = new RelayCommand(() => Copy(TwoFactorSecret, "2FA 密钥"));
        CopyCodeCommand = new AsyncRelayCommand(CopyCodeAsync);
        // 属性赋值必须在命令创建之后：变更处理器会通知命令刷新可用状态。
        Apply(s);
        Tick(DateTimeOffset.Now);
    }

    public Guid Id { get; private set; }
    [ObservableProperty] private string _email = string.Empty;
    [ObservableProperty] private string _password = string.Empty;
    [ObservableProperty] private string _twoFactorSecret = string.Empty;
    [ObservableProperty] private DateTimeOffset? _purchasedAt;
    [ObservableProperty] private string _note = string.Empty;
    [ObservableProperty] private string _planName = string.Empty;
    [ObservableProperty] private DateTimeOffset? _subscriptionUntil;
    [ObservableProperty] private bool _isAuthorized;
    [ObservableProperty] private bool _isInvalid;
    [ObservableProperty] private AccountStatus _status = AccountStatus.Active;
    [ObservableProperty] private bool _isCurrentCodex;
    [ObservableProperty] private double _primaryUsagePercent;
    [ObservableProperty] private double _secondaryUsagePercent;
    [ObservableProperty] private string _primaryDescription = "5小时窗口";
    [ObservableProperty] private string _secondaryDescription = "每周窗口";
    [ObservableProperty] private DateTimeOffset? _primaryResetsAt;
    [ObservableProperty] private DateTimeOffset? _secondaryResetsAt;
    [ObservableProperty] private int _resetCreditsAvailable;
    [ObservableProperty] private bool _isPasswordVisible;
    [ObservableProperty] private bool _isSecretVisible;
    [ObservableProperty] private bool _isCodeVisible;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private bool _isCodeCopied;
    [ObservableProperty] private bool _isAuthorizing;
    [ObservableProperty] private string _authorizationUrl = string.Empty;
    [ObservableProperty] private string _authorizationStatus = "等待浏览器完成登录";
    [ObservableProperty] private bool _hasPrimaryUsage;
    [ObservableProperty] private bool _hasSecondaryUsage;
    [ObservableProperty] private string _totpCode = "------";
    [ObservableProperty] private string _primaryResetText = string.Empty;
    [ObservableProperty] private string _secondaryResetText = string.Empty;

    public string PasswordMask => new('•', Math.Clamp(Password.Length, 8, 14));

    /// <summary>
    /// 2FA 密钥的打码形态。密钥与验证码默认都隐藏——这两样比密码更致命：
    /// 拿到密钥就能永久生成验证码，等于账号的第二把钥匙一直挂在明面上。
    /// </summary>
    public string SecretMask => new('•', Math.Clamp(TwoFactorSecret.Length, 8, 14));

    /// <summary>验证码显示值：隐藏时用 6 个圆点占位，保持与 6 位数字相同的视觉宽度。</summary>
    public string TotpDisplay => IsCodeVisible ? TotpCode : "••••••";

    /// <summary>
    /// 默认排序键（订阅优先、无效沉底），由 <see cref="AccountOrdering.PlanSortKey"/> 统一判定。
    /// 套餐在查用量后变化时通知宿主重排。
    /// </summary>
    public int PlanSortKey => AccountOrdering.PlanSortKey(Status, PlanName);

    public bool IsUnauthorized401 => Status == AccountStatus.Unauthorized401;
    public bool IsExpired => Status == AccountStatus.Expired;
    public bool IsBanned => Status == AccountStatus.Banned;
    public bool IsGenericInvalid => Status == AccountStatus.Invalid;
    public bool IsAbnormal => Status != AccountStatus.Active;
    public bool IsWarningStatus => Status is AccountStatus.Unauthorized401 or AccountStatus.Expired;
    public bool IsHardInvalid => Status is AccountStatus.Banned or AccountStatus.Invalid;

    public string SubscriptionText => SubscriptionUntil.HasValue ? $"订阅至 {SubscriptionUntil:yyyy-MM-dd}" : "订阅时间未知";
    public string AuthorizationText => Status switch
    {
        AccountStatus.Banned => "账号封号",
        AccountStatus.Expired => "账号过期",
        AccountStatus.Unauthorized401 => "授权失效 (401)",
        AccountStatus.Invalid => "账号无效",
        _ => IsAuthorized ? "授权有效" : "尚未授权"
    };
    public string StatusBadgeText => Status switch
    {
        AccountStatus.Banned => "封号",
        AccountStatus.Expired => "过期",
        AccountStatus.Unauthorized401 => "401",
        AccountStatus.Invalid => "无效",
        _ => IsCurrentCodex ? "● 使用中" : IsAuthorized ? "已授权" : "未授权"
    };
    public string AuthorizeButtonLabel => IsUnauthorized401 ? "重新授权" : "授权登录";
    public string InvalidButtonText => IsAbnormal ? "恢复有效" : "标记无效";
    public string ResetCreditText => $"重置卡 {ResetCreditsAvailable} 张";
    public string CompactResetCreditLabel => ResetCreditsAvailable > 0 ? $"兑换重置卡 ({ResetCreditsAvailable})" : "兑换重置卡";
    public string PlanDisplayName => string.IsNullOrWhiteSpace(PlanName) ? "套餐未知" : PlanName;
    public bool HasResetCredits => ResetCreditsAvailable > 0;
    public bool ShowAuthorizePrimary => Status == AccountStatus.Unauthorized401 || (Status == AccountStatus.Active && !IsAuthorized);
    public bool ShowSwitchPrimary => Status == AccountStatus.Active && IsAuthorized && !IsCurrentCodex;
    public bool ShowCurrentQueryPrimary => Status == AccountStatus.Active && IsAuthorized && IsCurrentCodex;
    public bool ShowExpiredActions => Status == AccountStatus.Expired;
    public bool ShowHardInvalidActions => Status is AccountStatus.Banned or AccountStatus.Invalid;
    public bool HasUsage => HasPrimaryUsage || HasSecondaryUsage;
    public double PrimaryRemaining => Math.Max(0, 100 - PrimaryUsagePercent);
    public double SecondaryRemaining => Math.Max(0, 100 - SecondaryUsagePercent);

    public IAsyncRelayCommand AuthorizeCommand { get; }
    public IRelayCommand ReopenAuthorizationCommand { get; }
    public IRelayCommand CopyAuthorizationUrlCommand { get; }
    public IRelayCommand CancelAuthorizationCommand { get; }
    public IAsyncRelayCommand QueryUsageCommand { get; }
    public IAsyncRelayCommand EditCommand { get; }
    public IAsyncRelayCommand DeleteCommand { get; }
    public IAsyncRelayCommand SwitchCodexCommand { get; }
    public IAsyncRelayCommand ConsumeResetCommand { get; }
    public IAsyncRelayCommand ToggleInvalidCommand { get; }
    public IAsyncRelayCommand<string> SetStatusCommand { get; }
    public IRelayCommand TogglePasswordCommand { get; }
    public IRelayCommand ToggleSecretCommand { get; }
    public IRelayCommand ToggleCodeCommand { get; }
    public IRelayCommand CopyEmailCommand { get; }
    public IRelayCommand CopyPasswordCommand { get; }
    public IRelayCommand CopySecretCommand { get; }
    public IAsyncRelayCommand CopyCodeCommand { get; }

    partial void OnPasswordChanged(string value) => OnPropertyChanged(nameof(PasswordMask));
    partial void OnTwoFactorSecretChanged(string value) => OnPropertyChanged(nameof(SecretMask));
    partial void OnTotpCodeChanged(string value) => OnPropertyChanged(nameof(TotpDisplay));
    partial void OnIsCodeVisibleChanged(bool value) => OnPropertyChanged(nameof(TotpDisplay));
    partial void OnStatusChanged(AccountStatus value)
    {
        OnPropertyChanged(nameof(AuthorizationText));
        OnPropertyChanged(nameof(InvalidButtonText));
        OnPropertyChanged(nameof(PlanSortKey));
        NotifyStateVisuals();
    }
    partial void OnIsInvalidChanged(bool value)
    {
        OnPropertyChanged(nameof(AuthorizationText));
        OnPropertyChanged(nameof(InvalidButtonText));
        if (value && Status == AccountStatus.Active) Status = AccountStatus.Invalid;
        else if (!value && Status != AccountStatus.Active) Status = AccountStatus.Active;
        NotifyStateVisuals();
    }
    // 套餐变化意味着默认排序档位可能变了（升级成订阅 / 过期降为 free），通知宿主重排。
    partial void OnPlanNameChanged(string value) { OnPropertyChanged(nameof(PlanDisplayName)); _planChanged?.Invoke(this); }
    partial void OnIsAuthorizedChanged(bool value) { OnPropertyChanged(nameof(AuthorizationText)); NotifyStateVisuals(); }
    partial void OnIsCurrentCodexChanged(bool value) => NotifyStateVisuals();
    partial void OnHasPrimaryUsageChanged(bool value) => OnPropertyChanged(nameof(HasUsage));
    partial void OnHasSecondaryUsageChanged(bool value) => OnPropertyChanged(nameof(HasUsage));
    partial void OnResetCreditsAvailableChanged(int value)
    {
        OnPropertyChanged(nameof(ResetCreditText));
        OnPropertyChanged(nameof(CompactResetCreditLabel));
        OnPropertyChanged(nameof(HasResetCredits));
        ConsumeResetCommand.NotifyCanExecuteChanged();
    }
    partial void OnPrimaryUsagePercentChanged(double value) => OnPropertyChanged(nameof(PrimaryRemaining));
    partial void OnSecondaryUsagePercentChanged(double value) => OnPropertyChanged(nameof(SecondaryRemaining));
    partial void OnSubscriptionUntilChanged(DateTimeOffset? value) => OnPropertyChanged(nameof(SubscriptionText));

    private void NotifyStateVisuals()
    {
        OnPropertyChanged(nameof(IsUnauthorized401));
        OnPropertyChanged(nameof(IsExpired));
        OnPropertyChanged(nameof(IsBanned));
        OnPropertyChanged(nameof(IsGenericInvalid));
        OnPropertyChanged(nameof(IsAbnormal));
        OnPropertyChanged(nameof(IsWarningStatus));
        OnPropertyChanged(nameof(IsHardInvalid));
        OnPropertyChanged(nameof(StatusBadgeText));
        OnPropertyChanged(nameof(AuthorizeButtonLabel));
        OnPropertyChanged(nameof(ShowAuthorizePrimary));
        OnPropertyChanged(nameof(ShowSwitchPrimary));
        OnPropertyChanged(nameof(ShowCurrentQueryPrimary));
        OnPropertyChanged(nameof(ShowExpiredActions));
        OnPropertyChanged(nameof(ShowHardInvalidActions));
    }
    partial void OnIsAuthorizingChanged(bool value)
    {
        NotifyAccountCommands();
        ReopenAuthorizationCommand.NotifyCanExecuteChanged();
        CopyAuthorizationUrlCommand.NotifyCanExecuteChanged();
        CancelAuthorizationCommand.NotifyCanExecuteChanged();
    }

    partial void OnIsBusyChanged(bool value) => NotifyAccountCommands();

    private void NotifyAccountCommands()
    {
        AuthorizeCommand.NotifyCanExecuteChanged(); QueryUsageCommand.NotifyCanExecuteChanged(); EditCommand.NotifyCanExecuteChanged();
        DeleteCommand.NotifyCanExecuteChanged(); SwitchCodexCommand.NotifyCanExecuteChanged(); ConsumeResetCommand.NotifyCanExecuteChanged();
        ToggleInvalidCommand.NotifyCanExecuteChanged(); SetStatusCommand.NotifyCanExecuteChanged();
    }

    public void Tick(DateTimeOffset now)
    {
        TotpCode = _service.GenerateTotp(TwoFactorSecret, now);
        PrimaryResetText = FormatRemaining(PrimaryResetsAt, now); SecondaryResetText = FormatRemaining(SecondaryResetsAt, now);
    }

    public AccountEditRequest ToEditRequest() => new(Email, Password, TwoFactorSecret, PurchasedAt, Note);
    public async Task ApplyEditAsync(AccountEditRequest request) => await RunAsync(async () =>
    {
        Apply(await _service.UpdateAccountAsync(Id, request));
        Tick(DateTimeOffset.Now);
    });
    public async Task<bool> QueryUsageFromBatchAsync()
    {
        try
        {
            await QueryUsageCoreAsync();
            return true;
        }
        catch (AccountStatusAutoUpdatedException ex)
        {
            ApplyAutoStatus(ex.NewStatus);
            _toast($"{Email}: {ex.Message}", true);
            return false;
        }
        catch (Exception ex)
        {
            _toast($"{Email}: {ex.Message}", true);
            return false;
        }
    }

    private bool CanRun() => !IsBusy && !IsAuthorizing;

    public async Task<bool?> RefreshForKeepAliveAsync(CancellationToken ct)
    {
        if (!IsAuthorized || IsInvalid || !CanRun()) return null;
        IsBusy = true;
        try
        {
            var previousStatus = Status;
            var snapshot = await _service.QueryUsageAsync(Id, ct);
            ct.ThrowIfCancellationRequested();
            Apply(snapshot);
            Tick(DateTimeOffset.Now);
            if (previousStatus != Status) _validityChanged(this);
            return true;
        }
        catch (AccountStatusAutoUpdatedException ex) when (!ct.IsCancellationRequested)
        {
            ApplyAutoStatus(ex.NewStatus);
            return false;
        }
        catch (Exception) when (!ct.IsCancellationRequested) { return false; }
        finally { IsBusy = false; }
    }

    private async Task StartAuthorizationAsync()
    {
        if (IsAuthorizing) return;
        try
        {
            _authorizationSession?.Dispose();
            _authorizationSession = _service.StartAuthorization(Id);
            AuthorizationUrl = _authorizationSession.AuthorizationUri.AbsoluteUri;
            IsAuthorizing = true;
            OpenAuthorizationWindow();
            var result = await _authorizationSession.Completion;
            IsAuthorized = result.IsAuthorized;
            IsInvalid = result.IsInvalid;
            if (result.IsAuthorized && !result.IsInvalid) Status = AccountStatus.Active;
            IsCurrentCodex = result.IsCurrentCodex;
            var statusMessage = result.StatusText;
            if (result.IsAuthorized && !result.IsInvalid)
            {
                try
                {
                    Apply(await _service.QueryUsageAsync(Id));
                    Tick(DateTimeOffset.Now);
                    statusMessage = "授权成功，已自动更新用量";
                }
                catch
                {
                    // 授权本身已成功，首次自动查用量失败不阻断流程。
                }
            }
            _validityChanged(this);
            _toast($"{Email}: {statusMessage}", false);
        }
        catch (OperationCanceledException)
        {
            AuthorizationStatus = "授权已取消";
            _toast("授权已取消", false);
        }
        catch (Exception ex)
        {
            AuthorizationStatus = ex.Message;
            _toast(ex.Message, true);
        }
        finally
        {
            IsAuthorizing = false;
            AuthorizationUrl = string.Empty;
            _authorizationSession?.Dispose();
            _authorizationSession = null;
        }
    }

    private void OpenAuthorizationWindow()
    {
        AuthorizationStatus = _authorizationSession?.OpenPrivateWindow() == true
            ? "请在隐私窗口中完成登录"
            : "无法启动隐私窗口，请复制登录链接并在隐私窗口中打开";
    }

    private void CopyAuthorizationUrl()
    {
        if (AuthorizationUrl.Length == 0) return;
        _ui.CopyText(AuthorizationUrl);
        _toast("登录链接已复制", false);
    }

    private void CancelAuthorization()
    {
        _authorizationSession?.Cancel();
        AuthorizationStatus = "正在取消…";
    }
    private async Task QueryUsageAsync() => await RunAsync(async () =>
    {
        try
        {
            await QueryUsageCoreAsync();
        }
        catch (AccountStatusAutoUpdatedException ex)
        {
            ApplyAutoStatus(ex.NewStatus);
            _toast($"{Email}: {ex.Message}", true);
        }
    });

    private async Task QueryUsageCoreAsync()
    {
        var previousStatus = Status;
        Apply(await _service.QueryUsageAsync(Id));
        Tick(DateTimeOffset.Now);
        if (previousStatus != Status)
        {
            _validityChanged(this);
            _toast($"{Email}: 状态已更新为「{AccountStatusCodec.ToDisplayText(Status)}」", IsAbnormal);
        }
        else
        {
            _stateChanged(this);
            _toast($"已更新 {Email} 的用量", false);
        }
    }

    private async Task DeleteAsync() => await RunAsync(() => _deleteRequested(this));

    private async Task SwitchCodexAsync() => await RunAsync(async () =>
    {
        try
        {
            if (_switchCodexRequested is not null)
            {
                await _switchCodexRequested(this);
                return;
            }
            await _service.SwitchCodexAsync(Id);
            IsCurrentCodex = true;
            _stateChanged(this);
            _toast($"Codex 已切换到 {Email}", false);
        }
        catch (AccountStatusAutoUpdatedException ex)
        {
            ApplyAutoStatus(ex.NewStatus);
            _toast($"{Email}: {ex.Message}", true);
        }
    });

    private async Task ConsumeResetAsync() => await RunAsync(async () => { if (!_ui.Confirm("兑换重置卡", $"对 {Email} 使用一张重置卡？两个用量窗口会被重置。")) return; var r = await _service.ConsumeResetCreditAsync(Id); ResetCreditsAvailable = r.AvailableCredits; await QueryUsageCoreAsync(); _toast(r.Message, false); });

    private Task ToggleInvalidAsync() =>
        SetStatusCoreAsync(IsAbnormal ? AccountStatus.Active : AccountStatus.Invalid);

    private Task SetStatusByNameAsync(string? statusName) =>
        Enum.TryParse<AccountStatus>(statusName, ignoreCase: true, out var target)
            ? SetStatusCoreAsync(target)
            : Task.CompletedTask;

    private async Task SetStatusCoreAsync(AccountStatus target) => await RunAsync(async () =>
    {
        Apply(await _service.SetStatusAsync(Id, target));
        _validityChanged(this);
        _toast($"已将 {Email} 标记为「{AccountStatusCodec.ToDisplayText(target)}」", target != AccountStatus.Active);
    });

    private void ApplyAutoStatus(AccountStatus newStatus)
    {
        Status = newStatus;
        IsInvalid = AccountStatusCodec.IsAbnormal(newStatus);
        _validityChanged(this);
    }
    private void Copy(string value, string label) { if (string.IsNullOrEmpty(value)) return; _ui.CopyText(value); _toast($"已复制{label}", false); }
    private async Task CopyCodeAsync() { _ui.CopyText(TotpCode); IsCodeCopied = true; _toast("验证码已复制", false); await Task.Delay(650); IsCodeCopied = false; }

    private async Task RunAsync(Func<Task> action)
    {
        if (IsBusy) return; IsBusy = true;
        try { await action(); } catch (Exception ex) { _toast(ex.Message, true); }
        finally { IsBusy = false; }
    }

    private void Apply(AccountSnapshot s)
    {
        Id = s.Id;
        Email = s.Email; Password = s.Password; TwoFactorSecret = s.TwoFactorSecret; PurchasedAt = s.PurchasedAt; Note = s.Note;
        PlanName = s.PlanName; SubscriptionUntil = s.SubscriptionUntil; IsAuthorized = s.IsAuthorized;
        var resolvedStatus = s.Status == AccountStatus.Active && s.IsInvalid ? AccountStatus.Invalid : s.Status;
        Status = resolvedStatus;
        IsInvalid = AccountStatusCodec.IsAbnormal(resolvedStatus);
        IsCurrentCodex = s.IsCurrentCodex;
        HasPrimaryUsage = s.HasPrimaryUsage; HasSecondaryUsage = s.HasSecondaryUsage;
        PrimaryUsagePercent = s.PrimaryUsagePercent; SecondaryUsagePercent = s.SecondaryUsagePercent; PrimaryDescription = string.IsNullOrWhiteSpace(s.PrimaryDescription) ? "5小时窗口" : s.PrimaryDescription;
        SecondaryDescription = string.IsNullOrWhiteSpace(s.SecondaryDescription) ? "每周窗口" : s.SecondaryDescription; PrimaryResetsAt = s.PrimaryResetsAt; SecondaryResetsAt = s.SecondaryResetsAt; ResetCreditsAvailable = s.ResetCreditsAvailable;
    }

    private void Apply(UsageSnapshot s)
    {
        PlanName = s.PlanName; HasPrimaryUsage = s.HasPrimaryUsage; HasSecondaryUsage = s.HasSecondaryUsage;
        PrimaryUsagePercent = s.PrimaryPercent; SecondaryUsagePercent = s.SecondaryPercent;
        PrimaryDescription = string.IsNullOrWhiteSpace(s.PrimaryDescription) ? "5小时窗口" : s.PrimaryDescription; SecondaryDescription = string.IsNullOrWhiteSpace(s.SecondaryDescription) ? "每周窗口" : s.SecondaryDescription;
        PrimaryResetsAt = s.PrimaryResetsAt; SecondaryResetsAt = s.SecondaryResetsAt; SubscriptionUntil = s.SubscriptionUntil; ResetCreditsAvailable = s.ResetCreditsAvailable;
        var resolvedStatus = s.Status == AccountStatus.Active && s.IsInvalid ? AccountStatus.Invalid : s.Status;
        Status = resolvedStatus;
        IsInvalid = AccountStatusCodec.IsAbnormal(resolvedStatus);
    }

    private static string FormatRemaining(DateTimeOffset? resetAt, DateTimeOffset now)
    {
        if (!resetAt.HasValue) return "重置时间未知"; var r = resetAt.Value - now;
        if (r <= TimeSpan.Zero) return "已到重置时间"; if (r.TotalDays >= 1) return $"{(int)r.TotalDays}天 {r.Hours}小时后";
        return $"{r.Hours:00}:{r.Minutes:00}:{r.Seconds:00} 后";
    }
}
