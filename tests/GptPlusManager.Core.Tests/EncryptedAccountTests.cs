using System.Text.Json;
using GptPlusManager.Core.Models;
using GptPlusManager.Core.Persistence;
using GptPlusManager.Core.Services;

namespace GptPlusManager.Core.Tests;

public sealed class EncryptedAccountTests
{
    private const string Password = "fixture password | with spaces ";
    private const string Secret = "JBSWY3DPEHPK3PXP";

    [Fact]
    public async Task LegacyMigration_EncryptsOnceAndPreservesCredentialsAndOrder()
    {
        using var root = new TemporaryDirectory();
        var paths = new AppPaths(root.Path);
        using var accounts = new AccountRepository(paths);
        await File.WriteAllTextAsync(paths.AccountsFile, """
            [{"Email":"test@example.test","Password":"fixture password | with spaces ","Secret":"JBSWY3DPEHPK3PXP","UsageP1":28},
             {"Email":"next@example.test","Password":null,"Note":"备注"}]
            """);
        var loaded = await accounts.LoadAsync();
        var encrypted = await File.ReadAllTextAsync(paths.AccountsFile);
        Assert.Contains("gptplus.accounts.dpapi.v1", encrypted);
        Assert.DoesNotContain(Password, encrypted);
        Assert.DoesNotContain(Secret, encrypted);
        Assert.DoesNotContain("test@example.test", encrypted);
        Assert.Equal(Password, loaded[0].Password);
        Assert.Equal(Secret, loaded[0].Secret);
        var reopened = await accounts.LoadAsync();
        Assert.Equal(28, reopened[0].UsageP1);
        Assert.Equal("备注", reopened[1].Note);
        Assert.Equal(string.Empty, reopened[1].Password);
        Assert.Equal(encrypted, await File.ReadAllTextAsync(paths.AccountsFile));
        Assert.Single(Directory.GetFiles(root.Path));
    }

    [Fact]
    public async Task CorruptPayload_FailsClosedForLoadAndImportWithoutReplacingOriginal()
    {
        using var root = new TemporaryDirectory();
        var paths = new AppPaths(root.Path);
        using var accounts = new AccountRepository(paths);
        const string bad = """{"Format":"gptplus.accounts.dpapi.v1","Payload":"AQID"}""";
        await File.WriteAllTextAsync(paths.AccountsFile, bad);
        await Assert.ThrowsAsync<InvalidDataException>(() => accounts.LoadAsync());
        Assert.Throws<InvalidDataException>(() => AccountImportExport.Parse(bad, out _));
        Assert.Equal(bad, await File.ReadAllTextAsync(paths.AccountsFile));
    }

    [Fact]
    public async Task UnknownFormatAndInvalidArray_AreNeverMigrated()
    {
        using var root = new TemporaryDirectory();
        var paths = new AppPaths(root.Path);
        using var accounts = new AccountRepository(paths);
        foreach (var invalid in new[] { """{"Format":"future"}""", """[{"Email":"ok"},null]""" })
        {
            await File.WriteAllTextAsync(paths.AccountsFile, invalid);
            await Assert.ThrowsAsync<JsonException>(() => accounts.LoadAsync());
            Assert.Equal(invalid, await File.ReadAllTextAsync(paths.AccountsFile));
        }
    }

    [Fact]
    public async Task JsonBackup_CanBeImportedWithoutPlaintextIntermediateFiles()
    {
        using var root = new TemporaryDirectory();
        var path = Path.Combine(root.Path, "backup.json");
        await AccountRepository.WriteBackupAsync(path, [new AccountRecord
        {
            Email = "test@example.test", Password = Password, Secret = Secret
        }]);
        var backup = await File.ReadAllTextAsync(path);
        Assert.DoesNotContain(Password, backup);
        Assert.DoesNotContain(Secret, backup);
        var restored = Assert.Single(AccountImportExport.Parse(backup, out var skipped));
        Assert.Equal(0, skipped);
        Assert.Equal(Password, restored.Password);
        Assert.Equal(Secret, restored.Secret);
        Assert.Single(Directory.GetFiles(root.Path));
    }
}
