using GptPlusManager.Core.Network;

namespace GptPlusManager.Core.Tests;

public sealed class PrivateBrowserTests
{
    private static readonly Uri Login = new("https://example.test/authorize?state=fixture&redirect_uri=http%3A%2F%2Flocalhost");

    [Theory]
    [InlineData("msedge.exe", "--inprivate")]
    [InlineData("CHROME.EXE", "--incognito")]
    [InlineData("brave.exe", "--incognito")]
    [InlineData("firefox.exe", "-private-window")]
    public void Launch_UsesSeparatePrivateFlagAndIntactUrl(string executable, string flag)
    {
        var path = Path.GetFullPath(Path.Combine("Browser Dir", executable));
        var start = PrivateBrowser.CreateStartInfo(path, Login, (_, _) => false);
        Assert.NotNull(start);
        Assert.False(start.UseShellExecute);
        Assert.Equal(path, start.FileName);
        Assert.Equal(new[] { flag, Login.AbsoluteUri }, start.ArgumentList);
        Assert.Null(PrivateBrowser.CreateStartInfo(path, Login, (_, _) => true));
    }

    [Fact]
    public void UnknownOrMissingBrowser_NeverFallsBackToNormalWindow()
    {
        foreach (var path in new[] { null, "chrome.exe", Path.GetFullPath("unknown.exe") })
            Assert.Null(PrivateBrowser.CreateStartInfo(path, Login, (_, _) => false));
    }
}
