namespace GptPlusManager.Core.Codex;

public static class ProviderApiKey
{
    // 粘贴请求头时去掉 Bearer 前缀，拒绝多行或多把密钥，错误信息不回显输入。
    public static string Normalize(string? value)
    {
        var key = value?.Trim() ?? string.Empty;
        if (key.Length == 0) return string.Empty;
        if (key.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            || key.StartsWith("Bearer\t", StringComparison.OrdinalIgnoreCase))
            key = key[7..].TrimStart();

        if (key.Equals("Bearer", StringComparison.OrdinalIgnoreCase)
            || key.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            throw new FormatException("请填写一行有效的 API Key，不能包含空格或换行。");
        return key;
    }

    internal static string Redact(string text, string? key)
    {
        if (string.IsNullOrEmpty(key)) return text;
        if (key.Length >= 6) return text.Replace(key, "[已隐藏]", StringComparison.Ordinal);
        // 极短的本地测试密钥可能恰好是普通单词的一部分。
        return System.Text.RegularExpressions.Regex.Replace(text,
            $@"(?<!\w){System.Text.RegularExpressions.Regex.Escape(key)}(?!\w)", "[已隐藏]");
    }
}
