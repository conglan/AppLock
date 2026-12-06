using System.Security.Cryptography;
using System.Text;

namespace AppLock.Core.Security;

/// <summary>
/// 配置文件的 HMAC-SHA256 完整性签名。
/// 密钥由机器级 DPAPI 保护后存放在 ProgramData，普通用户无法读取。
/// </summary>
public static class ConfigIntegrity
{
    /// <summary>计算内容签名（Base64）。</summary>
    public static string Sign(string content, byte[] key)
    {
        using var hmac = new HMACSHA256(key);
        return Convert.ToBase64String(hmac.ComputeHash(Encoding.UTF8.GetBytes(content)));
    }

    /// <summary>验证签名，固定时间比较。</summary>
    public static bool Verify(string content, string signature, byte[] key)
    {
        if (string.IsNullOrEmpty(signature)) return false;

        byte[] expected;
        try
        {
            expected = Convert.FromBase64String(signature);
        }
        catch (FormatException)
        {
            return false;
        }

        using var hmac = new HMACSHA256(key);
        byte[] actual = hmac.ComputeHash(Encoding.UTF8.GetBytes(content));
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    /// <summary>生成新的 32 字节随机密钥。</summary>
    public static byte[] NewKey() => RandomNumberGenerator.GetBytes(32);
}
