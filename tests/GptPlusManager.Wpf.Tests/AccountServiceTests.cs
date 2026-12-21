using GptPlusManager.Core.Models;
using GptPlusManager.Core.Persistence;
using GptPlusManager.Core.Security;
using GptPlusManager.Wpf.Services;
using Xunit;

namespace GptPlusManager.Wpf.Tests;

public sealed class AccountServiceTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("GptPlusManager.Tests-");
    private readonly CoreAccountManagerService _service;
    private readonly AppPaths _paths;
    private static readonly AccountEditRequest First = new("one@example.test", "original", "", null, "");
    private static readonly AccountEditRequest Second = First with { Email = "two@example.test" };

    public AccountServiceTests()
    {
        _paths = new AppPaths(_root.FullName);
        _service = new CoreAccountManagerService(_root.FullName, _root.FullName);
    }

    [Theory]
    [InlineData("[")]
    [InlineData("null")]
    [InlineData("[null]")]
    public async Task UnreadableFile_BlocksWritesUntilSuccessfulReload(string invalid)
    {
        await File.WriteAllTextAsync(_paths.AccountsFile, invalid);
        await Assert.ThrowsAsync<System.Text.Json.JsonException>(() => _service.LoadAccountsAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.AddAccountAsync(First));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.ImportTextAsync("a | b", "test"));
        Assert.Equal(invalid, await File.ReadAllTextAsync(_paths.AccountsFile));
        await File.WriteAllTextAsync(_paths.AccountsFile, "[]");
        Assert.Empty(await _service.LoadAccountsAsync());
        await _service.AddAccountAsync(First);
        Assert.Single(await _service.LoadAccountsAsync());
    }

    [Fact]
    public async Task InvalidEdit_DoesNotLeakIntoNextSave()
    {
        await _service.LoadAccountsAsync();
        var original = await _service.AddAccountAsync(First);
        await Assert.ThrowsAsync<FormatException>(() => _service.UpdateAccountAsync(original.Id,
            First with { Password = "invalid edit", TwoFactorSecret = "!" }));
        await _service.AddAccountAsync(Second);
        Assert.Equal(First.Password, (await _service.LoadAccountsAsync())[0].Password);
    }

    [Fact]
    public async Task FailedWrites_DoNotChangeListOrIndex()
    {
        await _service.LoadAccountsAsync();
        var one = await _service.AddAccountAsync(First);
        var two = await _service.AddAccountAsync(Second);
        using (File.Open(_paths.AccountsFile, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await Assert.ThrowsAsync<IOException>(() => _service.AddAccountAsync(First with { Email = "third@example.test" }));
            await Assert.ThrowsAsync<IOException>(() => _service.UpdateAccountAsync(one.Id, First with { Password = "new" }));
            await Assert.ThrowsAsync<IOException>(() => _service.ImportTextAsync("one@example.test | changed", "test"));
            await Assert.ThrowsAsync<IOException>(() => _service.SaveOrderAsync([two.Id, one.Id]));
            await Assert.ThrowsAsync<IOException>(() => _service.DeleteAccountAsync(one.Id));
        }
        await _service.SetInvalidAsync(one.Id, true);
        var saved = await _service.LoadAccountsAsync();
        Assert.Equal(new[] { one.Id, two.Id }, saved.Select(s => s.Id));
        Assert.Equal(First.Password, saved[0].Password);
    }

    [Fact]
    public async Task Rename_DoesNotMoveTokensOrCachedUsage_AndReturnsUsableId()
    {
        using var repository = new AccountRepository(_paths);
        await repository.SaveAsync([new AccountRecord
        {
            Email = First.Email, UsagePlan = "plus", UsageP1 = 42, ResetCreditsAvailable = 2,
            CodexSwitchedAt = "01-01 12:00"
        }]);
        using var tokens = new LegacyTokenStore(_paths);
        await tokens.SaveAsync(First.Email, new TokenSet { Email = First.Email, AccessToken = "fixture" });
        var old = Assert.Single(await _service.LoadAccountsAsync());
        var renamed = await _service.UpdateAccountAsync(old.Id, Second);
        Assert.False(tokens.Exists(Second.Email));
        Assert.True(tokens.Exists(First.Email));
        Assert.False(renamed.IsAuthorized);
        Assert.False(renamed.HasPrimaryUsage);
        Assert.Empty(renamed.PlanName);
        Assert.Equal(0, renamed.ResetCreditsAvailable);
        Assert.Empty(Assert.Single(await repository.LoadAsync()).CodexSwitchedAt);
        await _service.SetInvalidAsync(renamed.Id, true);
        Assert.Equal(renamed.Id, Assert.Single(await _service.LoadAccountsAsync()).Id);
        await _service.DeleteAccountAsync(renamed.Id);
        Assert.Empty(await _service.LoadAccountsAsync());
    }

    [Fact]
    public async Task DuplicateEmail_IsRejectedButCaseOnlyEditKeepsTokenLookup()
    {
        await _service.LoadAccountsAsync();
        var one = await _service.AddAccountAsync(First);
        var two = await _service.AddAccountAsync(Second);
        var duplicate = First with { Email = " ONE@example.test " };
        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.AddAccountAsync(duplicate));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.UpdateAccountAsync(two.Id, duplicate));
        using var tokens = new LegacyTokenStore(_paths);
        await tokens.SaveAsync(First.Email, new TokenSet { Email = First.Email, AccessToken = "fixture" });
        Assert.True((await _service.UpdateAccountAsync(one.Id, duplicate)).IsAuthorized);
    }

    [Fact]
    public async Task MismatchedLegacyAuthorization_CannotSwitchCodex()
    {
        await _service.LoadAccountsAsync();
        var one = await _service.AddAccountAsync(First);
        using var tokens = new LegacyTokenStore(_paths);
        await tokens.SaveAsync(First.Email, new TokenSet { Email = Second.Email, AccessToken = "fixture" });
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => _service.SwitchCodexAsync(one.Id));
        Assert.Contains("邮箱不一致", error.Message);
        Assert.False(File.Exists(Path.Combine(_root.FullName, ".codex", "auth.json")));
    }

    [Fact]
    public async Task RepeatedImports_RetainBothPreImportBackups()
    {
        await _service.LoadAccountsAsync();
        await _service.AddAccountAsync(First);
        var first = await _service.ImportTextAsync("one@example.test | changed", "test");
        var second = await _service.ImportTextAsync("two@example.test | another", "test");
        Assert.NotEqual(first.BackupPath, second.BackupPath);
        Assert.Contains(First.Password, await File.ReadAllTextAsync(first.BackupPath!));
        Assert.Contains("changed", await File.ReadAllTextAsync(second.BackupPath!));
    }

    public void Dispose()
    {
        _service.Dispose();
        _root.Delete(recursive: true);
    }
}
