namespace GptPlusManager.Core.Models;

/// <summary>账号状态：有效 / 401 授权失效 / 过期 / 封号 / 无效。</summary>
public enum AccountStatus
{
    Active = 0,
    Unauthorized401 = 1,
    Expired = 2,
    Banned = 3,
    Invalid = 4
}

/// <summary>账号状态与持久化字符串、旧版 <see cref="AccountRecord.IsInvalid"/> 的双向兼容转换。</summary>
public static class AccountStatusCodec
{
    public const string ActiveValue = "active";
    public const string Unauthorized401Value = "401";
    public const string ExpiredValue = "expired";
    public const string BannedValue = "banned";
    public const string InvalidValue = "invalid";

    public static AccountStatus Resolve(string? status, bool isInvalid)
    {
        if (!string.IsNullOrWhiteSpace(status))
        {
            return status.Trim().ToLowerInvariant() switch
            {
                ActiveValue or "valid" or "ok" => AccountStatus.Active,
                Unauthorized401Value or "unauthorized" or "unauthorized401" => AccountStatus.Unauthorized401,
                ExpiredValue => AccountStatus.Expired,
                BannedValue or "deactivated" or "suspended" => AccountStatus.Banned,
                InvalidValue => AccountStatus.Invalid,
                _ => isInvalid ? AccountStatus.Invalid : AccountStatus.Active
            };
        }

        return isInvalid ? AccountStatus.Invalid : AccountStatus.Active;
    }

    public static string ToStorageValue(AccountStatus status) => status switch
    {
        AccountStatus.Active => ActiveValue,
        AccountStatus.Unauthorized401 => Unauthorized401Value,
        AccountStatus.Expired => ExpiredValue,
        AccountStatus.Banned => BannedValue,
        AccountStatus.Invalid => InvalidValue,
        _ => ActiveValue
    };

    public static string ToDisplayText(AccountStatus status) => status switch
    {
        AccountStatus.Active => "有效",
        AccountStatus.Unauthorized401 => "401",
        AccountStatus.Expired => "过期",
        AccountStatus.Banned => "封号",
        AccountStatus.Invalid => "无效",
        _ => "有效"
    };

    public static bool IsAbnormal(AccountStatus status) => status != AccountStatus.Active;
}
