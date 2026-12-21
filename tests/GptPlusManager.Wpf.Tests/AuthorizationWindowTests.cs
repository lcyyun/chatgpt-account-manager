using System.Reflection;
using GptPlusManager.Wpf.Infrastructure;
using GptPlusManager.Wpf.Services;
using GptPlusManager.Wpf.ViewModels;
using Xunit;

namespace GptPlusManager.Wpf.Tests;

public sealed class AuthorizationWindowTests
{
    [Fact]
    public async Task InitialLaunchAndRetry_UseSamePrivateSession_AndKeepManualOptionOnFailure()
    {
        var service = DispatchProxy.Create<IAccountManagerService, AuthorizationProxy>();
        var session = ((AuthorizationProxy)service).Session;
        var snapshot = new AccountSnapshot(Guid.NewGuid(), "fixture@example.test", "", "", null, "", "",
            null, false, false, false, false, false, 0, 0, "", "", null, null, 0, "");
        var card = new AccountViewModel(snapshot, service, new WpfUiService(),
            _ => Task.CompletedTask, _ => Task.CompletedTask, _ => { }, _ => { }, _ => { }, (_, _) => { });

        var login = card.AuthorizeCommand.ExecuteAsync(null);
        Assert.Equal(1, session.Attempts);
        Assert.Contains("复制登录链接", card.AuthorizationStatus);
        Assert.True(card.CopyAuthorizationUrlCommand.CanExecute(null));
        Assert.False(card.EditCommand.CanExecute(null));
        Assert.False(card.DeleteCommand.CanExecute(null));
        card.ReopenAuthorizationCommand.Execute(null);
        Assert.Equal(2, session.Attempts);
        Assert.Equal(session.AuthorizationUri.AbsoluteUri, card.AuthorizationUrl);
        Assert.Equal("请在隐私窗口中完成登录", card.AuthorizationStatus);
        card.CancelAuthorizationCommand.Execute(null);
        await login;
        Assert.Empty(card.AuthorizationUrl);
        Assert.False(card.ReopenAuthorizationCommand.CanExecute(null));
        Assert.True(card.EditCommand.CanExecute(null));
    }

    public class AuthorizationProxy : DispatchProxy
    {
        public FakeSession Session { get; } = new();

        protected override object Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod?.Name switch
        {
            nameof(IAccountManagerService.GenerateTotp) => "------",
            nameof(IAccountManagerService.StartAuthorization) => Session,
            _ => throw new NotSupportedException()
        };
    }

    public sealed class FakeSession : IAccountAuthorizationSession
    {
        private readonly TaskCompletionSource<AuthResult> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Attempts { get; private set; }
        public Uri AuthorizationUri => new("https://example.test/authorize?state=fixture");
        public Task<AuthResult> Completion => _completion.Task;
        public bool OpenPrivateWindow() => ++Attempts > 1;
        public void Cancel() => _completion.TrySetCanceled();
        public void Dispose() => Cancel();
    }
}
