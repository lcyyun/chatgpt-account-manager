using System.Text.Json;
using GptPlusManager.Core.Models;

namespace GptPlusManager.Core.Persistence;

public sealed class AccountRepository : IDisposable
{
    private readonly string _path;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public AccountRepository(AppPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        _path = paths.AccountsFile;
    }

    public AccountRepository(string dataRoot) : this(new AppPaths(dataRoot))
    {
    }

    public async Task<IReadOnlyList<AccountRecord>> LoadAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var file = await AtomicJsonFile.ReadAsync<JsonElement?>(_path, cancellationToken).ConfigureAwait(false);
            if (file is null) return [];
            var accounts = AccountFile.Decode(file.Value);
            foreach (var account in accounts)
            {
                if (account is null) throw new JsonException("账号列表中存在空记录。");
                account.NormalizeStrings();
            }

            // 旧版数组先完整解析，再以原 JSON 迁移，保留旧版额外字段。迁移失败时不返回空列表。
            if (file.Value.ValueKind == JsonValueKind.Array)
                await AccountFile.WriteAsync(_path, file.Value, cancellationToken).ConfigureAwait(false);

            return accounts;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveAsync(IEnumerable<AccountRecord> accounts, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(accounts);
        var snapshot = accounts.ToList();
        foreach (var account in snapshot)
        {
            ArgumentNullException.ThrowIfNull(account);
            account.NormalizeStrings();
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await AccountFile.WriteAsync(_path, snapshot, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public static Task WriteBackupAsync(string path, IReadOnlyList<AccountRecord> accounts, CancellationToken cancellationToken = default) =>
        AccountFile.WriteAsync(path, accounts, cancellationToken);

    public void Dispose() => _gate.Dispose();
}
