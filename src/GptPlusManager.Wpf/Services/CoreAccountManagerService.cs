using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using GptPlusManager.Core.Codex;
using GptPlusManager.Core.Models;
using GptPlusManager.Core.Network;
using GptPlusManager.Core.Persistence;
using GptPlusManager.Core.Security;
using GptPlusManager.Core.Services;
using CoreUsageSnapshot = GptPlusManager.Core.Models.UsageSnapshot;

namespace GptPlusManager.Wpf.Services;

public sealed class CoreAccountManagerService : IAccountManagerService
{
    private readonly AppPaths _paths;
    private readonly AccountRepository _accounts;
    private readonly SettingsRepository _settings;
    private readonly LegacyTokenStore _tokens;
    private readonly CodexAuthStore _codex;
    private readonly HttpClient _http;
    private readonly AuthClient _auth;
    private readonly UsageClient _usage;
    private readonly ClientProcessService _processes = new();
    private readonly TotpService _totp = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private List<AccountRecord> _records = [];
    private Dictionary<Guid, AccountRecord> _byId = [];
    private bool _loaded;

    public CoreAccountManagerService(string dataRoot, string? userProfile = null, HttpMessageHandler? handler = null)
    {
        _paths = new AppPaths(dataRoot);
        _accounts = new AccountRepository(_paths);
        _settings = new SettingsRepository(_paths);
        KeepAlive = new KeepAliveService(_settings);
        _tokens = new LegacyTokenStore(_paths);
        _codex = new CodexAuthStore(userProfile);
        _http = handler is null ? new HttpClient() : new HttpClient(handler);
        _http.Timeout = TimeSpan.FromSeconds(35);
        _auth = new AuthClient(_http, _tokens, _codex);
        _usage = new UsageClient(_http, _auth);
    }

    public Task<string?> GetCurrentCodexEmailAsync(CancellationToken cancellationToken = default) =>
        _codex.GetCurrentEmailAsync(cancellationToken);

    public async Task<IReadOnlyList<AccountSnapshot>> LoadAccountsAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            _loaded = false;
            var records = (await _accounts.LoadAsync(cancellationToken)).ToList();
            var index = BuildIndex(records);
            var currentEmail = await _codex.GetCurrentEmailAsync(cancellationToken);
            var snapshots = records.Select(x => ToSnapshot(x, currentEmail)).ToArray();
            _records = records;
            _byId = index;
            _loaded = true;
            return snapshots;
        }
        finally { _gate.Release(); }
    }

    public async Task<AccountSnapshot> AddAccountAsync(AccountEditRequest request, CancellationToken cancellationToken = default)
    {
        Validate(request);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            EnsureLoaded();
            EnsureUniqueEmail(request.Email);
            var record = new AccountRecord();
            ApplyEdit(record, request);
            var snapshot = ToSnapshot(record, await _codex.GetCurrentEmailAsync(cancellationToken));
            await CommitAsync([.. _records, record], cancellationToken);
            return snapshot;
        }
        finally { _gate.Release(); }
    }

    public async Task<AccountSnapshot> UpdateAccountAsync(Guid accountId, AccountEditRequest request, CancellationToken cancellationToken = default)
    {
        Validate(request);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var original = Get(accountId);
            var sameEmail = string.Equals(original.Email, request.Email.Trim(), StringComparison.OrdinalIgnoreCase);
            if (!sameEmail) EnsureUniqueEmail(request.Email);

            // 令牌文件名区分邮箱大小写。仅改大小写时保留原拼写，换邮箱时清空旧身份的缓存。
            var edited = sameEmail ? original.Copy() : new AccountRecord { CreatedAt = original.CreatedAt };
            if (!sameEmail) edited.SetStatus(original.EffectiveStatus);
            ApplyEdit(edited, sameEmail ? request with { Email = original.Email } : request);
            var snapshot = ToSnapshot(edited, await _codex.GetCurrentEmailAsync(cancellationToken));
            await CommitAsync(_records.Select(x => x == original ? edited : x).ToList(), cancellationToken);
            return snapshot;
        }
        finally { _gate.Release(); }
    }

    public async Task DeleteAccountAsync(Guid accountId, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var record = Get(accountId);
            await CommitAsync(_records.Where(x => x != record).ToList(), cancellationToken);
        }
        finally { _gate.Release(); }
    }

    public async Task SaveOrderAsync(IReadOnlyList<Guid> accountIds, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            EnsureLoaded();
            var ordered = accountIds.Distinct().Select(Get).ToList();
            ordered.AddRange(_records.Except(ordered));
            await CommitAsync(ordered, cancellationToken);
        }
        finally { _gate.Release(); }
    }

    public IAccountAuthorizationSession StartAuthorization(
        Guid accountId,
        CancellationToken cancellationToken = default)
    {
        var record = Get(accountId);
        var session = _auth.StartAuthorizationSession(
            openSystemBrowser: false, // 由界面统一处理首次启动和重试，显示启动失败的提示。
            timeout: TimeSpan.FromMinutes(5),
            cancellationToken: cancellationToken);
        return new AccountAuthorizationSession(this, record, session);
    }

    private async Task<AuthResult> CompleteAuthorizationAsync(
        AccountRecord record,
        IAuthorizationSession session)
    {
        var result = await session.Completion.ConfigureAwait(false);
        if (!result.Succeeded)
        {
            throw new InvalidOperationException(Localize(result));
        }

        var token = result.Value!.Tokens;
        if (!string.IsNullOrWhiteSpace(token.Email)
            && !string.Equals(token.Email, record.Email, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"浏览器登录的是 {token.Email}，与卡片账号不一致。");
        }

        await _auth.SaveTokensAsync(record.Email, token).ConfigureAwait(false);
        await ChangeAsync(StableId(record), x => x.SetStatus(AccountStatus.Active), CancellationToken.None).ConfigureAwait(false);
        return new AuthResult(
            true,
            false,
            "授权成功",
            await _codex.IsCurrentEmailAsync(record.Email).ConfigureAwait(false));
    }

    public async Task<UsageSnapshot> QueryUsageAsync(Guid accountId, CancellationToken cancellationToken = default)
    {
        var record = Get(accountId);
        var previousPlan = record.UsagePlan;
        var previousStatus = record.EffectiveStatus;
        var result = await _usage.GetUsageAsync(record, cancellationToken);
        if (!result.Succeeded)
        {
            var detected = DetectFailureStatus(result);
            if (detected.HasValue)
            {
                await ChangeAsync(accountId, x => x.SetStatus(detected.Value), cancellationToken);
                throw new AccountStatusAutoUpdatedException(detected.Value, FormatAutoStatusMessage(detected.Value));
            }
            throw new InvalidOperationException(Localize(result));
        }

        var snapshot = result.Value!;
        var updated = await ChangeAsync(accountId, x =>
        {
            snapshot.ApplyTo(x);
            var isExpiredByDate = snapshot.SubscriptionUntil.HasValue && snapshot.SubscriptionUntil.Value < DateTimeOffset.Now;
            var downgradedFromPaid = AccountOrdering.IsSubscribedPlan(previousPlan)
                && string.Equals(snapshot.PlanType?.Trim(), "free", StringComparison.OrdinalIgnoreCase);

            if (isExpiredByDate || downgradedFromPaid)
            {
                x.SetStatus(AccountStatus.Expired);
            }
            else if (previousStatus == AccountStatus.Unauthorized401)
            {
                x.SetStatus(AccountStatus.Active);
            }
            else if (previousStatus == AccountStatus.Expired
                     && AccountOrdering.IsSubscribedPlan(snapshot.PlanType)
                     && (!snapshot.SubscriptionUntil.HasValue || snapshot.SubscriptionUntil.Value >= DateTimeOffset.Now))
            {
                x.SetStatus(AccountStatus.Active);
            }
        }, cancellationToken);
        return ToUiUsage(updated, snapshot);
    }

    public async Task<ResetCreditUiResult> ConsumeResetCreditAsync(Guid accountId, CancellationToken cancellationToken = default)
    {
        var record = Get(accountId);
        var result = await _usage.ConsumeResetCreditAsync(record, cancellationToken);
        if (result.Value is null) throw new InvalidOperationException(Localize(result));
        await ChangeAsync(accountId, x => x.ResetCreditsAvailable = result.Value.AvailableCredits, cancellationToken);
        if (!result.Succeeded) throw new InvalidOperationException(Localize(result));
        var refreshed = await QueryUsageAsync(accountId, cancellationToken);
        return new(result.Value.Code, result.Value.WindowsReset, refreshed.ResetCreditsAvailable,
            $"已重置 {result.Value.WindowsReset} 个用量窗口");
    }

    public async Task SwitchCodexAsync(Guid accountId, CancellationToken cancellationToken = default)
    {
        var record = Get(accountId);
        var tokenResult = await _auth.GetValidTokensAsync(record, cancellationToken: cancellationToken);
        if (!tokenResult.Succeeded)
        {
            var detected = DetectFailureStatus(tokenResult);
            if (detected.HasValue)
            {
                await ChangeAsync(accountId, x => x.SetStatus(detected.Value), cancellationToken);
                throw new AccountStatusAutoUpdatedException(detected.Value, FormatAutoStatusMessage(detected.Value));
            }
            throw new InvalidOperationException(Localize(tokenResult));
        }
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var current = Get(accountId);
            await _codex.SwitchAccountAsync(tokenResult.Value!, cancellationToken);
            var switchedAt = DateTime.Now.ToString("MM-dd HH:mm");
            var records = _records.Select(item =>
            {
                var copy = item.Copy();
                copy.CodexSwitchedAt = item == current ? switchedAt : string.Empty;
                return copy;
            }).ToList();
            await CommitAsync(records, cancellationToken);
        }
        finally { _gate.Release(); }
    }

    public Task<AccountSnapshot> SetInvalidAsync(Guid accountId, bool isInvalid, CancellationToken cancellationToken = default) =>
        SetStatusAsync(accountId, isInvalid ? AccountStatus.Invalid : AccountStatus.Active, cancellationToken);

    public async Task<AccountSnapshot> SetStatusAsync(Guid accountId, AccountStatus status, CancellationToken cancellationToken = default)
    {
        var currentEmail = await _codex.GetCurrentEmailAsync(cancellationToken);
        var record = await ChangeAsync(accountId, x => x.SetStatus(status), cancellationToken);
        return ToSnapshot(record, currentEmail);
    }

    public string ExportsDirectory => _paths.ExportsDirectory;

    public async Task<string> BackupJsonAsync(CancellationToken cancellationToken = default)
    {
        EnsureLoaded();
        Directory.CreateDirectory(_paths.ExportsDirectory);
        var path = Path.Combine(_paths.ExportsDirectory, $"accounts-{DateTime.Now:yyyyMMdd-HHmmssfff}-{Guid.NewGuid():N}.json");
        // 序列化当前内存快照，而不是复制磁盘文件，保证导出内容与界面一致。
        await AccountRepository.WriteBackupAsync(path, _records, cancellationToken);
        return path;
    }

    public async Task<string> ExportTextAsync(CancellationToken cancellationToken = default)
    {
        EnsureLoaded();
        Directory.CreateDirectory(_paths.ExportsDirectory);
        var path = Path.Combine(_paths.ExportsDirectory, $"accounts-{DateTime.Now:yyyyMMdd-HHmmssfff}-{Guid.NewGuid():N}.txt");
        await File.WriteAllLinesAsync(path, _records.Select(x => x.DisplayLine), new UTF8Encoding(false), cancellationToken);
        return path;
    }

    public IReadOnlyList<string> ListExportFiles()
    {
        if (!Directory.Exists(_paths.ExportsDirectory)) return [];
        return Directory.EnumerateFiles(_paths.ExportsDirectory, "accounts-*.*")
            .Where(x => x.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                     || x.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .ToArray();
    }

    public async Task<ImportUiResult> ImportTextAsync(string content, string sourceLabel, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(content))
            throw new InvalidOperationException("导入内容为空。");

        await _gate.WaitAsync(cancellationToken);
        string? backupPath = null;
        try
        {
            EnsureLoaded();
            var incoming = AccountImportExport.Parse(content, out var parseSkipped);
            if (incoming.Count == 0)
                throw new InvalidOperationException("没有解析到任何账号，请检查内容格式（应为 JSON 备份，或每行「邮箱 | 密码 | 密钥」）。");

            // 导入前先备份，便于回滚一次误操作。
            backupPath = await BackupJsonAsync(cancellationToken);

            var merged = _records.Select(x => x.Copy()).ToList();
            var summary = AccountImportExport.Merge(merged, incoming);
            summary = summary with { Skipped = summary.Skipped + parseSkipped };
            if (summary.Total > 0) await CommitAsync(merged, cancellationToken);

            return new ImportUiResult(sourceLabel, summary, backupPath);
        }
        finally { _gate.Release(); }
    }

    private static Dictionary<Guid, AccountRecord> BuildIndex(List<AccountRecord> records)
    {
        var index = new Dictionary<Guid, AccountRecord>();
        foreach (var record in records)
        {
            if (!index.TryAdd(StableId(record), record))
                throw new InvalidDataException("存在邮箱与创建时间均相同的账号，请检查 accounts.json 中的重复记录。");
        }
        return index;
    }

    // 调用方持有 _gate。先检查候选数据，文件原子替换成功后才发布列表和索引。
    private async Task CommitAsync(List<AccountRecord> records, CancellationToken cancellationToken)
    {
        EnsureLoaded();
        var index = BuildIndex(records);
        await _accounts.SaveAsync(records, cancellationToken);
        _records = records;
        _byId = index;
    }

    // 网络请求结束后重新获取当前记录，保留等待期间已提交的其他字段。
    private async Task<AccountRecord> ChangeAsync(Guid id, Action<AccountRecord> change, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var original = Get(id);
            var edited = original.Copy();
            change(edited);
            await CommitAsync(_records.Select(x => x == original ? edited : x).ToList(), cancellationToken);
            return edited;
        }
        finally { _gate.Release(); }
    }

    private void EnsureLoaded()
    {
        if (!_loaded) throw new InvalidOperationException("账号数据尚未成功加载，请先重新加载。");
    }

    private void EnsureUniqueEmail(string email)
    {
        if (_records.Any(x => string.Equals(x.Email.Trim(), email.Trim(), StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("该邮箱已存在，请编辑已有账号。");
    }

    public KeepAliveService KeepAlive { get; }

    public Task RestartCodexAsync(CancellationToken cancellationToken = default) =>
        _processes.RestartAsync(cancellationToken: cancellationToken);

    public string GenerateTotp(string secret, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(secret) || !_totp.IsValidSecret(secret)) return "------";
        return _totp.GetCurrentCode(secret, now).Code;
    }

    private AccountRecord Get(Guid id)
    {
        EnsureLoaded();
        return _byId.TryGetValue(id, out var record) ? record : throw new KeyNotFoundException("账号不存在或已刷新。");
    }

    private static void Validate(AccountEditRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Email)) throw new InvalidOperationException("邮箱不能为空。");
    }

    private void ApplyEdit(AccountRecord target, AccountEditRequest request)
    {
        target.Email = request.Email.Trim();
        target.Password = request.Password;
        if (!string.IsNullOrWhiteSpace(request.TwoFactorSecret) && !_totp.IsValidSecret(request.TwoFactorSecret))
            throw new FormatException("2FA 密钥格式不正确。");
        target.Secret = string.IsNullOrWhiteSpace(request.TwoFactorSecret) ? string.Empty : _totp.NormalizeBase32(request.TwoFactorSecret);
        target.PurchasedAt = request.PurchasedAt?.ToString("yyyy-MM-dd") ?? string.Empty;
        target.Note = request.Note.Trim();
    }

    private AccountSnapshot ToSnapshot(AccountRecord x, string? currentEmail) => new(
        StableId(x), x.Email, x.Password, x.Secret, ParseDate(x.PurchasedAt), x.Note, x.UsagePlan,
        FromUnix(x.SubscriptionUntilUnix), _tokens.Exists(x.Email), AccountStatusCodec.IsAbnormal(x.EffectiveStatus),
        string.Equals(x.Email, currentEmail, StringComparison.OrdinalIgnoreCase),
        x.UsageP1 >= 0, x.UsageP2 >= 0,
        Positive(x.UsageP1), Positive(x.UsageP2), x.UsageP1Desc, x.UsageP2Desc,
        FromUnix(x.UsageP1ResetAt), FromUnix(x.UsageP2ResetAt), x.ResetCreditsAvailable, x.UsageCheckedAt,
        x.EffectiveStatus);

    private static UsageSnapshot ToUiUsage(AccountRecord account, CoreUsageSnapshot snapshot) => new(
        snapshot.PlanType, snapshot.Primary is not null, snapshot.Secondary is not null,
        Positive(account.UsageP1), Positive(account.UsageP2), account.UsageP1Desc,
        account.UsageP2Desc, FromUnix(account.UsageP1ResetAt), FromUnix(account.UsageP2ResetAt),
        snapshot.SubscriptionUntil, account.ResetCreditsAvailable, AccountStatusCodec.IsAbnormal(account.EffectiveStatus),
        account.EffectiveStatus);

    private static AccountStatus? DetectFailureStatus<T>(OperationResult<T> result)
    {
        var code = result.ErrorCode ?? string.Empty;
        var message = result.Message ?? string.Empty;
        if (code.Contains("account_deactivated", StringComparison.OrdinalIgnoreCase)
            || code.Contains("account_suspended", StringComparison.OrdinalIgnoreCase)
            || message.Contains("account_deactivated", StringComparison.OrdinalIgnoreCase)
            || message.Contains("account_suspended", StringComparison.OrdinalIgnoreCase))
        {
            return AccountStatus.Banned;
        }

        if (result.StatusCode == HttpStatusCode.Unauthorized
            || code.Equals("invalid_grant", StringComparison.OrdinalIgnoreCase)
            || code.Equals("refresh_token_reused", StringComparison.OrdinalIgnoreCase)
            || code.Equals("token_expired", StringComparison.OrdinalIgnoreCase))
        {
            return AccountStatus.Unauthorized401;
        }

        return null;
    }

    private static string FormatAutoStatusMessage(AccountStatus status) => status switch
    {
        AccountStatus.Banned => "账号已被封禁/停用，已自动标记为「封号」",
        AccountStatus.Unauthorized401 => "接口返回 401 授权失效，已自动标记为「401」，请重新授权",
        _ => "账号状态已更新"
    };

    private static double Positive(double value) => value < 0 ? 0 : Math.Clamp(value, 0, 100);
    private static DateTimeOffset? FromUnix(double value) => value is > 1_000_000_000 and <= 253402300799 ? DateTimeOffset.FromUnixTimeSeconds((long)value).ToLocalTime() : null;
    private static DateTimeOffset? ParseDate(string value) => DateTimeOffset.TryParse(value, out var parsed) ? parsed : null;
    private static Guid StableId(AccountRecord record)
    {
        var key = string.IsNullOrWhiteSpace(record.CreatedAt) ? record.Email : record.CreatedAt + "|" + record.Email;
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(key.ToLowerInvariant()));
        return new Guid(hash.AsSpan(0, 16));
    }
    private static string Localize<T>(OperationResult<T> result) => result.ErrorCode switch
    {
        "not_authorized" => "该账号尚未授权，请先授权登录。",
        "network_error" => "网络连接失败：" + result.Message,
        "request_timeout" => "请求超时，请稍后重试。",
        "no_credit" => "该账号没有可用重置卡。",
        "nothing_to_reset" => "当前没有需要重置的已用额度。",
        _ => result.Message
    };

    private sealed class AccountAuthorizationSession : IAccountAuthorizationSession
    {
        private readonly IAuthorizationSession _session;

        public AccountAuthorizationSession(
            CoreAccountManagerService owner,
            AccountRecord record,
            IAuthorizationSession session)
        {
            _session = session;
            Completion = owner.CompleteAuthorizationAsync(record, session);
        }

        public Uri AuthorizationUri => _session.AuthorizationUri;
        public Task<AuthResult> Completion { get; }
        public bool OpenPrivateWindow() => _session.OpenSystemBrowser();
        public void Cancel() => _session.Cancel();
        public void Dispose() => _session.Dispose();
    }

    public void Dispose()
    {
        KeepAlive.Cancel();
        _auth.Dispose(); _codex.Dispose(); _tokens.Dispose(); _accounts.Dispose(); _settings.Dispose(); _http.Dispose(); _gate.Dispose();
    }
}
