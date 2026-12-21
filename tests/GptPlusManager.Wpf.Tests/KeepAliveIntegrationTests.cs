using System.Net;
using GptPlusManager.Core.Models;
using GptPlusManager.Core.Network;
using GptPlusManager.Core.Persistence;
using GptPlusManager.Core.Security;
using GptPlusManager.Core.Services;
using GptPlusManager.Wpf.Infrastructure;
using GptPlusManager.Wpf.Services;
using GptPlusManager.Wpf.ViewModels;
using Xunit;

namespace GptPlusManager.Wpf.Tests;

public sealed class KeepAliveIntegrationTests
{
    private sealed class UsageHandler : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request.RequestUri!.AbsoluteUri);
            var body = request.RequestUri.AbsoluteUri == OpenAiEndpoints.UsageApiUrl
                ? """{"plan_type":"plus","primary_window":{"used_percent":31,"limit_window_seconds":18000}}"""
                : "{}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }

    [Fact]
    public async Task OverdueRun_SilentlyUpdatesEligibleCardAndEncryptedFile()
    {
        var root = Directory.CreateTempSubdirectory("GptPlusManager.Refresh-");
        try
        {
            var paths = new AppPaths(root.FullName);
            using var settings = new SettingsRepository(paths);
            await settings.SaveAsync(new SettingsRecord { Enabled = true, NextKeepAlive = 1 });
            using var tokens = new LegacyTokenStore(paths);
            const string email = "fixture@example.test";
            await tokens.SaveAsync(email, new TokenSet { Email = email, AccessToken = "fixture" });
            var handler = new UsageHandler();
            using var service = new CoreAccountManagerService(root.FullName, root.FullName, handler);
            await service.LoadAccountsAsync();
            var snapshot = await service.AddAccountAsync(new(email, "fixture-password", "", null, ""));
            var toasts = new List<string>();
            var card = new AccountViewModel(snapshot, service, new WpfUiService(),
                _ => Task.CompletedTask, _ => Task.CompletedTask, _ => { }, _ => { }, _ => { }, (text, _) => toasts.Add(text));
            await service.KeepAlive.InitializeAsync();
            card.IsInvalid = true;
            Assert.Null(await card.RefreshForKeepAliveAsync(default));
            card.IsInvalid = false;
            card.IsAuthorizing = true;
            Assert.Null(await card.RefreshForKeepAliveAsync(default));
            card.IsAuthorizing = false;
            card.IsAuthorized = false;
            Assert.Null(await card.RefreshForKeepAliveAsync(default));
            Assert.Empty(handler.Requests);
            card.IsAuthorized = true;
            var result = await service.KeepAlive.RunIfDueAsync(async ct =>
            {
                Assert.True(await card.RefreshForKeepAliveAsync(ct));
                return new KeepAliveRunResult(1, 0);
            });
            Assert.Equal(1, result!.Succeeded);
            Assert.Equal(new[] { OpenAiEndpoints.UsageApiUrl, OpenAiEndpoints.AccountCheckUrl }, handler.Requests);
            Assert.Equal(31, card.PrimaryUsagePercent);
            Assert.Equal("plus", Assert.Single(await service.LoadAccountsAsync()).PlanName);
            Assert.DoesNotContain("fixture-password", await File.ReadAllTextAsync(paths.AccountsFile));
            Assert.False(card.IsBusy);
            Assert.Empty(toasts);
        }
        finally { root.Delete(recursive: true); }
    }
}
