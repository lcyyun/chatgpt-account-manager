using System.Net;
using System.Reflection;
using System.Windows;
using System.Windows.Threading;
using GptPlusManager.Core.Codex;
using GptPlusManager.Core.Models;
using GptPlusManager.Core.Network;
using GptPlusManager.Core.Persistence;
using GptPlusManager.Core.Security;
using GptPlusManager.Core.Services;
using GptPlusManager.Wpf.Infrastructure;
using GptPlusManager.Wpf.Services;
using GptPlusManager.Wpf.ViewModels;
using UsageSnapshot = GptPlusManager.Wpf.Services.UsageSnapshot;
using Xunit;

namespace GptPlusManager.Wpf.Tests;

public sealed class UxRedesignViewModelTests
{
    private static AccountSnapshot Snapshot(
        string email,
        bool isAuthorized = false,
        bool isInvalid = false,
        bool isCurrentCodex = false,
        bool hasPrimary = false,
        double primaryUsed = 0,
        bool hasSecondary = false,
        double secondaryUsed = 0,
        string plan = "",
        int resetCredits = 0,
        AccountStatus status = AccountStatus.Active) =>
        new(Guid.NewGuid(), email, "pw", "JBSWY3DPEHPK3PXP", null, "", plan,
            null, isAuthorized, isInvalid || status != AccountStatus.Active, isCurrentCodex, hasPrimary, hasSecondary,
            primaryUsed, secondaryUsed, "5小时窗口", "每周窗口", null, null, resetCredits, "", status);

    [Fact]
    public void AccountViewModel_DynamicPrimaryStates_TransitionCorrectly()
    {
        var state = new FakeAccountService();
        var card = new AccountViewModel(
            Snapshot("user@example.test"),
            state.CreateProxy(),
            new NoOpUiService(),
            _ => Task.CompletedTask, _ => Task.CompletedTask, _ => { }, _ => { }, _ => { }, (_, _) => { });

        Assert.True(card.ShowAuthorizePrimary);
        Assert.False(card.ShowSwitchPrimary);
        Assert.False(card.ShowCurrentQueryPrimary);
        Assert.Equal("未授权", card.StatusBadgeText);

        card.IsAuthorized = true;
        Assert.False(card.ShowAuthorizePrimary);
        Assert.True(card.ShowSwitchPrimary);
        Assert.False(card.ShowCurrentQueryPrimary);
        Assert.Equal("已授权", card.StatusBadgeText);

        card.IsCurrentCodex = true;
        Assert.False(card.ShowSwitchPrimary);
        Assert.True(card.ShowCurrentQueryPrimary);
        Assert.Equal("● 使用中", card.StatusBadgeText);

        card.ResetCreditsAvailable = 2;
        Assert.True(card.HasResetCredits);
        Assert.Equal("兑换重置卡 (2)", card.CompactResetCreditLabel);

        card.IsInvalid = true;
        Assert.False(card.ShowAuthorizePrimary);
        Assert.False(card.ShowSwitchPrimary);
        Assert.False(card.ShowCurrentQueryPrimary);
        Assert.Equal("无效", card.StatusBadgeText);

        card.Status = AccountStatus.Unauthorized401;
        Assert.True(card.ShowAuthorizePrimary);
        Assert.Equal("重新授权", card.AuthorizeButtonLabel);
        Assert.Equal("401", card.StatusBadgeText);
        Assert.True(card.IsWarningStatus);
        Assert.False(card.IsHardInvalid);

        card.Status = AccountStatus.Expired;
        Assert.True(card.ShowExpiredActions);
        Assert.Equal("过期", card.StatusBadgeText);
        Assert.True(card.IsWarningStatus);

        card.Status = AccountStatus.Banned;
        Assert.True(card.ShowHardInvalidActions);
        Assert.Equal("封号", card.StatusBadgeText);
        Assert.True(card.IsHardInvalid);
    }

    [Fact]
    public async Task CoreService_AutoMarks401_Banned_AndExpired_AndPersists()
    {
        var root = Directory.CreateTempSubdirectory("GptPlusManager.Status-");
        try
        {
            var paths = new AppPaths(root.FullName);
            using var tokens = new LegacyTokenStore(paths);
            var emails = new[] { "u401@example.test", "ubanned@example.test", "uexp@example.test" };
            foreach (var email in emails)
                await tokens.SaveAsync(email, new TokenSet { Email = email, AccessToken = "tok", RefreshToken = "ref" });

            var mode = "401";
            var handler = new StubHttpHandler(req =>
            {
                if (req.RequestUri!.AbsoluteUri == OpenAiEndpoints.OAuthTokenUrl)
                {
                    return mode == "401"
                        ? new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("""{"error":"invalid_grant"}""") }
                        : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"access_token":"tok2","refresh_token":"ref2"}""") };
                }
                if (mode == "401")
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("{}") };
                if (mode == "banned")
                    return new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("""{"detail":{"code":"account_deactivated"}}""") };
                if (mode == "expired")
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"plan_type":"free","primary_window":{"used_percent":0,"limit_window_seconds":18000}}""") };
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"plan_type":"plus","primary_window":{"used_percent":10,"limit_window_seconds":18000}}""") };
            });

            using var service = new CoreAccountManagerService(root.FullName, root.FullName, handler);
            await service.LoadAccountsAsync();
            var a401 = await service.AddAccountAsync(new(emails[0], "pw", "", null, ""));
            var aBanned = await service.AddAccountAsync(new(emails[1], "pw", "", null, ""));
            var aExp = await service.AddAccountAsync(new(emails[2], "pw", "", null, ""));

            // 401 自动标记
            mode = "401";
            var ex401 = await Assert.ThrowsAsync<AccountStatusAutoUpdatedException>(() => service.QueryUsageAsync(a401.Id));
            Assert.Equal(AccountStatus.Unauthorized401, ex401.NewStatus);

            // account_deactivated 自动标记封号
            mode = "banned";
            var exBanned = await Assert.ThrowsAsync<AccountStatusAutoUpdatedException>(() => service.QueryUsageAsync(aBanned.Id));
            Assert.Equal(AccountStatus.Banned, exBanned.NewStatus);

            // 先查询为 plus，再降级为 free 自动标记过期
            mode = "plus";
            var plusSnap = await service.QueryUsageAsync(aExp.Id);
            Assert.Equal(AccountStatus.Active, plusSnap.Status);
            mode = "expired";
            var expSnap = await service.QueryUsageAsync(aExp.Id);
            Assert.Equal(AccountStatus.Expired, expSnap.Status);

            // 持久化验证
            var reloaded = await service.LoadAccountsAsync();
            Assert.Equal(AccountStatus.Unauthorized401, reloaded.Single(x => x.Email == emails[0]).Status);
            Assert.Equal(AccountStatus.Banned, reloaded.Single(x => x.Email == emails[1]).Status);
            Assert.Equal(AccountStatus.Expired, reloaded.Single(x => x.Email == emails[2]).Status);

            // 手动设为有效
            var restored = await service.SetStatusAsync(aBanned.Id, AccountStatus.Active);
            Assert.Equal(AccountStatus.Active, restored.Status);
            Assert.False(restored.IsInvalid);
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task StatusFilter_And_CountsSummary_FilterAccurately()
    {
        var fake = new FakeAccountService
        {
            Accounts =
            [
                Snapshot("ok@example.test", isAuthorized: true, plan: "plus"),
                Snapshot("s401@example.test", isAuthorized: true, status: AccountStatus.Unauthorized401),
                Snapshot("sexp@example.test", isAuthorized: true, status: AccountStatus.Expired),
                Snapshot("sban@example.test", isAuthorized: true, status: AccountStatus.Banned),
            ]
        };
        using var vm = new MainViewModel(fake.CreateProxy(), new FakeProviderService().CreateProxy(), new NoOpUiService());
        await vm.InitializeCommand.ExecuteAsync(null);

        Assert.Contains("有效 1", vm.AccountCountsSummary);
        Assert.Contains("401 1", vm.AccountCountsSummary);
        Assert.Contains("过期 1", vm.AccountCountsSummary);
        Assert.Contains("封号 1", vm.AccountCountsSummary);

        vm.SelectedStatusFilter = "401";
        Assert.Equal(1, vm.VisibleAccountCount);
        Assert.Equal("s401@example.test", vm.AccountsView.Cast<AccountViewModel>().Single().Email);

        vm.SelectedStatusFilter = "封号";
        Assert.Equal(1, vm.VisibleAccountCount);
        Assert.Equal("sban@example.test", vm.AccountsView.Cast<AccountViewModel>().Single().Email);

        vm.SelectedStatusFilter = "过期";
        Assert.Equal(1, vm.VisibleAccountCount);
        Assert.Equal("sexp@example.test", vm.AccountsView.Cast<AccountViewModel>().Single().Email);

        // 手动通过 SetStatusCommand 切换状态
        var target = vm.Accounts.Single(a => a.Email == "ok@example.test");
        await target.SetStatusCommand.ExecuteAsync("Unauthorized401");
        Assert.Equal(AccountStatus.Unauthorized401, target.Status);
        Assert.True(target.IsInvalid);
    }

    [Fact]
    public async Task AuthorizationSuccess_AutoQueriesUsage_AndFailureDoesNotBreakAuth()
    {
        var fake = new FakeAccountService
        {
            AuthCompletionResult = new AuthResult(true, false, "授权成功", false),
            UsageToReturn = new UsageSnapshot("plus", true, true, 25, 40, "5小时窗口", "每周窗口", null, null, null, 1, false)
        };
        var toasts = new List<string>();
        var card = new AccountViewModel(
            Snapshot("auto@example.test"),
            fake.CreateProxy(),
            new NoOpUiService(),
            _ => Task.CompletedTask, _ => Task.CompletedTask, _ => { }, _ => { }, _ => { }, (msg, _) => toasts.Add(msg));

        await card.AuthorizeCommand.ExecuteAsync(null);
        Assert.True(card.IsAuthorized);
        Assert.Equal(1, fake.QueryUsageCalls);
        Assert.Equal("plus", card.PlanName);
        Assert.Equal(75, card.PrimaryRemaining);
        Assert.Equal(1, card.ResetCreditsAvailable);
        Assert.Contains(toasts, t => t.Contains("已自动更新用量"));

        // 查用量失败不应破坏授权成功状态
        var failingFake = new FakeAccountService
        {
            AuthCompletionResult = new AuthResult(true, false, "授权成功", false),
            QueryUsageError = new InvalidOperationException("网络抖动")
        };
        var card2 = new AccountViewModel(
            Snapshot("auto2@example.test"),
            failingFake.CreateProxy(),
            new NoOpUiService(),
            _ => Task.CompletedTask, _ => Task.CompletedTask, _ => { }, _ => { }, _ => { }, (_, _) => { });

        await card2.AuthorizeCommand.ExecuteAsync(null);
        Assert.True(card2.IsAuthorized);
        Assert.Equal(1, failingFake.QueryUsageCalls);
    }

    [Fact]
    public async Task SmartSwitch_SelectsHighestRemaining_SwitchesBackFromThirdParty_AndRespectsAutoRestart()
    {
        var low = Snapshot("low@example.test", isAuthorized: true, isCurrentCodex: true, hasPrimary: true, primaryUsed: 80, plan: "plus");
        var best = Snapshot("best@example.test", isAuthorized: true, isCurrentCodex: false, hasPrimary: true, primaryUsed: 10, plan: "pro");
        var accountFake = new FakeAccountService { Accounts = [low, best] };
        var providerFake = new FakeProviderService { Mode = CodexRoutingMode.ThirdParty };

        using var vm = new MainViewModel(accountFake.CreateProxy(), providerFake.CreateProxy(), new NoOpUiService());
        vm.AutoRestartCodex = true;
        await vm.InitializeCommand.ExecuteAsync(null);
        vm.UpdateRoutingStatus(CodexRoutingMode.ThirdParty, "OpenRouter", "gpt-5.4");
        Assert.True(vm.IsThirdPartyMode);
        Assert.Contains("OpenRouter", vm.CodexStatusText);

        await vm.SmartSwitchCommand.ExecuteAsync(null);

        Assert.Equal(best.Id, accountFake.SwitchedAccountId);
        Assert.Equal(1, providerFake.ApplyOfficialCalls);
        Assert.Equal(1, accountFake.RestartCodexCalls);
        Assert.True(vm.IsOfficialMode);
        Assert.Contains("best@example.test", vm.CodexStatusText);

        // 关闭自动重启后切换不再调用 RestartCodexAsync
        vm.AutoRestartCodex = false;
        var lowVm = vm.Accounts.Single(a => a.Id == low.Id);
        await lowVm.SwitchCodexCommand.ExecuteAsync(null);
        Assert.Equal(low.Id, accountFake.SwitchedAccountId);
        Assert.Equal(1, accountFake.RestartCodexCalls);
    }

    [Fact]
    public async Task QueryAll_IsNonBlocking_SetsIsQueryingAllWithoutGlobalBusy()
    {
        var gate = new TaskCompletionSource<UsageSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fake = new FakeAccountService
        {
            Accounts = [Snapshot("a@example.test", isAuthorized: true, hasPrimary: true, primaryUsed: 50, plan: "plus")],
            PendingUsage = gate
        };
        var providerFake = new FakeProviderService();
        using var vm = new MainViewModel(fake.CreateProxy(), providerFake.CreateProxy(), new NoOpUiService());
        await vm.InitializeCommand.ExecuteAsync(null);

        var run = vm.QueryAllCommand.ExecuteAsync(null);
        Assert.True(vm.IsQueryingAll);
        Assert.False(vm.IsBusy);

        gate.SetResult(new UsageSnapshot("plus", true, false, 20, 0, "5小时窗口", "每周窗口", null, null, null, 0, false));
        await run;

        Assert.False(vm.IsQueryingAll);
        Assert.False(vm.IsBusy);
        Assert.Equal(80, vm.Accounts[0].PrimaryRemaining);
    }

    [Fact]
    public void MainWindow_And_ProviderPage_TemplatesRenderWithoutBindingErrors()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                if (Application.Current is null)
                {
                    var app = new App();
                    app.InitializeComponent();
                }

                var accFake = new FakeAccountService
                {
                    Accounts =
                    [
                        Snapshot("cur@example.test", isAuthorized: true, isCurrentCodex: true, hasPrimary: true, primaryUsed: 18, hasSecondary: true, secondaryUsed: 36, plan: "Plus", resetCredits: 1),
                        Snapshot("alt@example.test", isAuthorized: true, hasPrimary: true, primaryUsed: 0, hasSecondary: true, secondaryUsed: 9, plan: "Pro"),
                        Snapshot("new@example.test"),
                        Snapshot("u401@example.test", isAuthorized: true, status: AccountStatus.Unauthorized401),
                        Snapshot("exp@example.test", isAuthorized: true, status: AccountStatus.Expired, plan: "Free"),
                        Snapshot("ban@example.test", status: AccountStatus.Banned, plan: "Plus"),
                        Snapshot("bad@example.test", status: AccountStatus.Invalid, plan: "Free")
                    ]
                };
                var provFake = new FakeProviderService { Mode = CodexRoutingMode.Official };
                using var vm = new MainViewModel(accFake.CreateProxy(), provFake.CreateProxy(), new NoOpUiService());
                vm.InitializeCommand.ExecuteAsync(null).GetAwaiter().GetResult();

                // 验证卡片视图与紧凑列表视图都能完整实例化并完成布局（捕获 ProgressBar TwoWay 等 XAML 崩溃）
                var window = new MainWindow();
                var oldVm = window.DataContext as IDisposable;
                window.DataContext = vm;
                oldVm?.Dispose();
                window.Width = 1320;
                window.Height = 820;

                vm.IsCompactListView = false;
                if (window.Content is FrameworkElement rootCard)
                {
                    rootCard.Measure(new Size(1320, 820));
                    rootCard.Arrange(new Rect(0, 0, 1320, 820));
                    rootCard.UpdateLayout();
                }

                vm.IsCompactListView = true;
                if (window.Content is FrameworkElement rootList)
                {
                    rootList.Measure(new Size(1320, 820));
                    rootList.Arrange(new Rect(0, 0, 1320, 820));
                    rootList.UpdateLayout();
                }

                // 验证深色主题下 MainWindow 与普通 TextBlock 正确继承 TextBrush（不再发黑）
                var darkText = (System.Windows.Media.SolidColorBrush)Application.Current!.FindResource("TextBrush");
                Assert.Equal(darkText.Color, ((System.Windows.Media.SolidColorBrush)window.Foreground).Color);
                if (window.Content is FrameworkElement rootDark)
                {
                    Assert.Equal(darkText.Color, ((System.Windows.Media.SolidColorBrush)System.Windows.Documents.TextElement.GetForeground(rootDark)).Color);
                    var darkStatusText = FindTextBlockByText(rootDark, "Codex：");
                    Assert.NotNull(darkStatusText);
                    Assert.Equal(darkText.Color, ((System.Windows.Media.SolidColorBrush)darkStatusText!.Foreground).Color);
                }

                // 验证深色主题下 PrimaryButton 及其嵌套 TextBlock 保持 AccentTextBrush（纯白）
                AssertPrimaryButtonForeground();

                // 切换浅色主题验证主按钮前景保持 AccentTextBrush（纯白）、窗口前景切换为浅色 TextBrush
                var dicts = Application.Current.Resources.MergedDictionaries;
                dicts.Clear();
                dicts.Add(new ResourceDictionary
                {
                    Source = new Uri("/ChatGptAccountManager;component/Themes/Light.xaml", UriKind.Relative)
                });
                var lightText = (System.Windows.Media.SolidColorBrush)Application.Current.FindResource("TextBrush");
                Assert.Equal(lightText.Color, ((System.Windows.Media.SolidColorBrush)window.Foreground).Color);
                AssertPrimaryButtonForeground();

                void AssertPrimaryButtonForeground()
                {
                    var primaryBtn = new System.Windows.Controls.Button
                    {
                        Style = (Style)Application.Current.FindResource("PrimaryButton"),
                        Content = new System.Windows.Controls.TextBlock { Text = "添加账号" }
                    };
                    primaryBtn.ApplyTemplate();
                    primaryBtn.Measure(new Size(140, 40));
                    var fg = primaryBtn.Foreground as System.Windows.Media.SolidColorBrush;
                    var accentText = Application.Current.FindResource("AccentTextBrush") as System.Windows.Media.SolidColorBrush;
                    Assert.NotNull(fg);
                    Assert.NotNull(accentText);
                    Assert.Equal(accentText!.Color, fg!.Color);

                    var innerText = (System.Windows.Controls.TextBlock)primaryBtn.Content;
                    Assert.Equal(accentText.Color, ((System.Windows.Media.SolidColorBrush)innerText.Foreground).Color);
                }

                vm.IsCompactListView = false;
                if (window.Content is FrameworkElement rootLightCard)
                {
                    rootLightCard.Measure(new Size(1320, 820));
                    rootLightCard.Arrange(new Rect(0, 0, 1320, 820));
                    rootLightCard.UpdateLayout();
                }
                vm.IsCompactListView = true;
                if (window.Content is FrameworkElement rootLightList)
                {
                    rootLightList.Measure(new Size(1320, 820));
                    rootLightList.Arrange(new Rect(0, 0, 1320, 820));
                    rootLightList.UpdateLayout();
                }

                // 验证 ProviderPage 完整实例化并完成布局
                var page = new ProviderPage(provFake.CreateProxy());
                page.Measure(new Size(1260, 700));
                page.Arrange(new Rect(0, 0, 1260, 700));
                page.UpdateLayout();

                window.Close();
                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        Assert.Null(failure);
    }

    private static System.Windows.Controls.TextBlock? FindTextBlockByText(DependencyObject root, string prefix)
    {
        if (root is System.Windows.Controls.TextBlock tb && tb.Text.StartsWith(prefix, StringComparison.Ordinal))
            return tb;
        var count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var found = FindTextBlockByText(System.Windows.Media.VisualTreeHelper.GetChild(root, i), prefix);
            if (found is not null) return found;
        }
        return null;
    }

    private sealed class NoOpUiService : IUiService
    {
        public void CopyText(string text) { }
        public bool Confirm(string title, string message) => true;
        public bool Ask(string title, string message) => false;
        public void Info(string title, string message) { }
        public string? PickImportFile(string initialDirectory, IReadOnlyList<string> suggestedFiles) => null;
        public void RevealInExplorer(string path) { }
        public void OpenUrl(string url) { }
    }

    private sealed class FakeSession(AuthResult result) : IAccountAuthorizationSession
    {
        public Uri AuthorizationUri => new("https://example.test/authorize");
        public Task<AuthResult> Completion => Task.FromResult(result);
        public bool OpenPrivateWindow() => true;
        public void Cancel() { }
        public void Dispose() { }
    }

    public class AccountServiceProxy : DispatchProxy
    {
        internal FakeAccountService Owner { get; set; } = null!;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod?.Name switch
        {
            nameof(IAccountManagerService.GenerateTotp) => "123456",
            nameof(IAccountManagerService.LoadAccountsAsync) => Task.FromResult<IReadOnlyList<AccountSnapshot>>(Owner.Accounts),
            nameof(IAccountManagerService.GetCurrentCodexEmailAsync) => Task.FromResult<string?>(Owner.Accounts.FirstOrDefault(x => x.IsCurrentCodex)?.Email),
            nameof(IAccountManagerService.StartAuthorization) => new FakeSession(Owner.AuthCompletionResult),
            nameof(IAccountManagerService.QueryUsageAsync) => Owner.HandleQueryUsage(),
            nameof(IAccountManagerService.SwitchCodexAsync) => Owner.HandleSwitch((Guid)args![0]!),
            nameof(IAccountManagerService.SetStatusAsync) => Owner.HandleSetStatus((Guid)args![0]!, (AccountStatus)args![1]!),
            nameof(IAccountManagerService.RestartCodexAsync) => Owner.HandleRestart(),
            "get_" + nameof(IAccountManagerService.KeepAlive) => Owner.KeepAlive,
            "get_" + nameof(IAccountManagerService.ExportsDirectory) => Path.GetTempPath(),
            nameof(IDisposable.Dispose) => null,
            _ => throw new NotSupportedException(targetMethod?.Name)
        };
    }

    internal sealed class FakeAccountService
    {
        public IReadOnlyList<AccountSnapshot> Accounts { get; set; } = [];
        public AuthResult AuthCompletionResult { get; set; } = new(true, false, "授权成功", false);
        public UsageSnapshot UsageToReturn { get; set; } = new("plus", true, false, 10, 0, "5小时窗口", "每周窗口", null, null, null, 0, false);
        public Exception? QueryUsageError { get; set; }
        public TaskCompletionSource<UsageSnapshot>? PendingUsage { get; set; }
        public int QueryUsageCalls { get; private set; }
        public Guid? SwitchedAccountId { get; private set; }
        public int RestartCodexCalls { get; private set; }
        public KeepAliveService KeepAlive { get; }

        public FakeAccountService()
        {
            var dir = Directory.CreateTempSubdirectory("GptPlusManager.UxTest-");
            KeepAlive = new KeepAliveService(new GptPlusManager.Core.Persistence.SettingsRepository(new GptPlusManager.Core.Persistence.AppPaths(dir.FullName)));
        }

        public IAccountManagerService CreateProxy()
        {
            var proxy = DispatchProxy.Create<IAccountManagerService, AccountServiceProxy>();
            ((AccountServiceProxy)proxy).Owner = this;
            return proxy;
        }

        public Task<UsageSnapshot> HandleQueryUsage()
        {
            QueryUsageCalls++;
            if (QueryUsageError is not null) return Task.FromException<UsageSnapshot>(QueryUsageError);
            if (PendingUsage is not null) return PendingUsage.Task;
            return Task.FromResult(UsageToReturn);
        }

        public Task HandleSwitch(Guid id)
        {
            SwitchedAccountId = id;
            return Task.CompletedTask;
        }

        public Task HandleRestart()
        {
            RestartCodexCalls++;
            return Task.CompletedTask;
        }

        public Task<AccountSnapshot> HandleSetStatus(Guid id, AccountStatus status)
        {
            var found = Accounts.First(a => a.Id == id);
            var updated = found with { Status = status, IsInvalid = AccountStatusCodec.IsAbnormal(status) };
            Accounts = Accounts.Select(a => a.Id == id ? updated : a).ToArray();
            return Task.FromResult(updated);
        }
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    public class ProviderServiceProxy : DispatchProxy
    {
        internal FakeProviderService Owner { get; set; } = null!;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod?.Name switch
        {
            "get_" + nameof(IProviderManagerService.ConfigPath) => Path.Combine(Path.GetTempPath(), "config.toml"),
            "get_" + nameof(IProviderManagerService.CatalogDirectory) => Path.GetTempPath(),
            nameof(IProviderManagerService.GetStatusAsync) => Task.FromResult(new CodexConfigSnapshot { Mode = Owner.Mode }),
            nameof(IProviderManagerService.ApplyOfficialAsync) => Owner.HandleApplyOfficial(),
            nameof(IDisposable.Dispose) => null,
            _ => throw new NotSupportedException(targetMethod?.Name)
        };
    }

    internal sealed class FakeProviderService
    {
        public CodexRoutingMode Mode { get; set; } = CodexRoutingMode.Official;
        public int ApplyOfficialCalls { get; private set; }

        public IProviderManagerService CreateProxy()
        {
            var proxy = DispatchProxy.Create<IProviderManagerService, ProviderServiceProxy>();
            ((ProviderServiceProxy)proxy).Owner = this;
            return proxy;
        }

        public Task<string?> HandleApplyOfficial()
        {
            ApplyOfficialCalls++;
            Mode = CodexRoutingMode.Official;
            return Task.FromResult<string?>(null);
        }
    }
}
