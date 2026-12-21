using System.ComponentModel;
using System.Security.Cryptography;
using System.Text.Json;
using GptPlusManager.Core.Models;
using GptPlusManager.Core.Security;

namespace GptPlusManager.Core.Persistence;

// 主文件、手动 JSON 备份和导入前快照共用同一格式。只有密文会进入临时文件。
internal static class AccountFile
{
    private const string Format = "gptplus.accounts.dpapi.v1";
    private sealed record Envelope(string Format, byte[] Payload);

    public static List<AccountRecord> Decode(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Array)
            return root.Deserialize<List<AccountRecord>>(JsonDefaults.Compact)!;

        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("Format", out var format)
            || format.ValueKind != JsonValueKind.String || format.GetString() != Format)
            throw new JsonException("无法识别账号文件版本，已停止读取。");

        try
        {
            var envelope = root.Deserialize<Envelope>(JsonDefaults.Compact);
            if (envelope?.Payload is not { Length: > 0 }) throw new JsonException();
            var bytes = WindowsDpapi.Unprotect(envelope.Payload);
            try
            {
                return JsonSerializer.Deserialize<List<AccountRecord>>(bytes, JsonDefaults.Compact)
                    ?? throw new JsonException();
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        catch (Exception ex) when (ex is Win32Exception or JsonException or FormatException)
        {
            throw new InvalidDataException("账号文件无法解密，请确认 Windows 用户和文件完整性。原文件未修改。", ex);
        }
    }

    public static Task WriteAsync<T>(string path, T accounts, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(accounts, JsonDefaults.Compact);
        try
        {
            var payload = WindowsDpapi.Protect(bytes);
            var check = WindowsDpapi.Unprotect(payload);
            try
            {
                if (!check.AsSpan().SequenceEqual(bytes))
                    throw new InvalidDataException("账号加密校验失败，已取消写入。");
            }
            finally { CryptographicOperations.ZeroMemory(check); }
            return AtomicJsonFile.WriteAsync(path, new Envelope(Format, payload), cancellationToken);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
}
