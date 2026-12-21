using GptPlusManager.Core.Codex;
using GptPlusManager.Wpf.Services;
using Xunit;

namespace GptPlusManager.Wpf.Tests;

public sealed class ProviderServiceTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("GptPlusManager.Providers-");
    private readonly CoreProviderManagerService _service;
    private readonly ProviderSecrets _secrets;
    private readonly ProviderDefinition _provider = new() { Id = "alpha", BaseUrl = "https://example.test/v1" };

    public ProviderServiceTests()
    {
        _service = new CoreProviderManagerService(_root.FullName, _root.FullName);
        _secrets = new ProviderSecrets(_root.FullName);
    }

    [Fact]
    public async Task SaveAndRotate_DoesNotApplyOrExposeKey()
    {
        await _service.SaveProviderAsync(_provider, null, "  Bearer fixture-first \n");
        await _service.SaveProviderAsync(_provider, "alpha", "  ");
        Assert.Equal("fixture-first", await _secrets.GetAsync("ALPHA"));
        await _service.SaveProviderAsync(_provider, "alpha", "fixture-new");
        Assert.Equal("fixture-new", await _secrets.GetAsync("alpha"));
        Assert.Null(await _service.GetActiveProviderIdAsync());
        Assert.False(File.Exists(_service.ConfigPath));
        foreach (var path in Directory.GetFiles(_root.FullName))
            Assert.DoesNotContain("fixture-", await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task InvalidKey_PreservesPreviousDefinitionAndSecret()
    {
        await _service.SaveProviderAsync(_provider, null, "fixture-first");
        _provider.DisplayName = "changed";
        var error = await Assert.ThrowsAsync<FormatException>(() =>
            _service.SaveProviderAsync(_provider, "alpha", "fixture-new\nsecond-key"));
        Assert.DoesNotContain("fixture-new", error.Message);
        Assert.Empty(Assert.Single(await _service.LoadProvidersAsync()).DisplayName);
        Assert.Equal("fixture-first", await _secrets.GetAsync("alpha"));
    }

    [Fact]
    public async Task RenamingMovesKey_DeletingRemovesIt_AndPreservesOtherProviders()
    {
        await _service.SaveProviderAsync(_provider, null, "fixture-one");
        var other = new ProviderDefinition { Id = "other", BaseUrl = "https://other.test/v1" };
        await _service.SaveProviderAsync(other, null, "fixture-two");
        _provider.Id = "beta";
        await _service.SaveProviderAsync(_provider, "alpha", "");
        Assert.Null(await _secrets.GetAsync("alpha"));
        Assert.Equal("fixture-one", await _secrets.GetAsync("beta"));
        await _service.DeleteProviderAsync("beta");
        Assert.Null(await _secrets.GetAsync("beta"));
        Assert.Equal("fixture-two", await _secrets.GetAsync("other"));
        Assert.Equal("other", Assert.Single(await _service.LoadProvidersAsync()).Id);
    }

    [Fact]
    public async Task ChangedEndpointOrNewProvider_CannotReuseStoredKeySilently()
    {
        await _service.SaveProviderAsync(_provider, null, "fixture-first");
        Assert.Null(await _service.ResolveApiKeyAsync(null, _provider.BaseUrl, ""));
        Assert.Equal("fixture-first", await _service.ResolveApiKeyAsync("alpha", _provider.BaseUrl + "/", ""));
        _provider.BaseUrl = "https://other.test/v1";
        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.ResolveApiKeyAsync("alpha", _provider.BaseUrl, ""));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.SaveProviderAsync(_provider, "alpha", ""));
        Assert.Equal("fixture-new", await _service.ResolveApiKeyAsync("alpha", _provider.BaseUrl, "fixture-new"));
    }

    [Fact]
    public async Task RetainedCommand_CannotReadAnotherEndpointsReplacementKey()
    {
        await _service.SaveProviderAsync(_provider, null, "fixture-first");
        Directory.CreateDirectory(Path.GetDirectoryName(_service.ConfigPath)!);
        await File.WriteAllTextAsync(_service.ConfigPath, """
            [model_providers.alpha]
            base_url = 'https://example.test/v1'
            auth = { command = 'manager.exe', args = ['--provider-token', 'alpha'] }
            """);
        _provider.BaseUrl = "https://different.test/v1";
        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.SaveProviderAsync(_provider, "alpha", "fixture-new"));
        Assert.Equal("fixture-first", await _secrets.GetAsync("alpha"));
    }

    public void Dispose()
    {
        _service.Dispose();
        _secrets.Dispose();
        _root.Delete(recursive: true);
    }
}
