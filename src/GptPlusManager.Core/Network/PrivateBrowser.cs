using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32;

namespace GptPlusManager.Core.Network;

internal static class PrivateBrowser
{
    // 仅查询 HTTPS 关联的可执行文件。不能复用系统的 URL 打开命令，它会进入普通窗口。
    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int AssocQueryStringW(uint flags, uint associationString, string association,
        string verb, StringBuilder output, ref uint length);

    [SupportedOSPlatform("windows")]
    internal static string? DefaultBrowserPath()
    {
        const uint isProtocol = 0x1000, executable = 2;
        var path = new StringBuilder(32768);
        var length = (uint)path.Capacity;
        return AssocQueryStringW(isProtocol, executable, "https", "open", path, ref length) == 0
            ? path.ToString() : null;
    }

    internal static ProcessStartInfo? CreateStartInfo(string? path, Uri url, Func<string, string, bool> disabled)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) return null;
        var (flag, policy, name) = Path.GetFileName(path).ToLowerInvariant() switch
        {
            "msedge.exe" => ("--inprivate", @"Microsoft\Edge", "InPrivateModeAvailability"),
            "chrome.exe" => ("--incognito", @"Google\Chrome", "IncognitoModeAvailability"),
            "brave.exe" => ("--incognito", @"BraveSoftware\Brave", "IncognitoModeAvailability"),
            "firefox.exe" => ("-private-window", @"Mozilla\Firefox", "DisablePrivateBrowsing"),
            _ => (null, null, null)
        };
        if (flag is null || disabled(policy!, name!)) return null;
        return new ProcessStartInfo(path) { UseShellExecute = false, ArgumentList = { flag, url.AbsoluteUri } };
    }

    [SupportedOSPlatform("windows")]
    private static bool DisabledByPolicy(string policy, string name)
    {
        var key = @"\SOFTWARE\Policies\" + policy;
        return Registry.GetValue("HKEY_LOCAL_MACHINE" + key, name, null) is 1
            || Registry.GetValue("HKEY_CURRENT_USER" + key, name, null) is 1;
    }

    public static bool TryOpen(Uri url)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            var start = CreateStartInfo(DefaultBrowserPath(), url, DisabledByPolicy);
            if (start is null || !File.Exists(start.FileName)) return false;
            using var process = Process.Start(start);
            return process is not null;
        }
        catch (Exception)
        {
            // 保留回调监听和复制链接入口，绝不降级为普通窗口。
            return false;
        }
    }
}
