using System.Security.Cryptography;
using System.Text;
using Konscious.Security.Cryptography;

namespace AppLock.Core.Security;

/// <summary>
/// Argon2id 密码哈希。存储格式：{iterations}.{memoryKB}.{parallelism}.{saltB64}.{hashB64}
/// 验证使用固定时间比较，防时序攻击。
/// </summary>
public static class PasswordHasher
{
    private const int SaltSize = 16;
    private const int HashSize = 32;
    private const int MemoryKb = 65536;   // 64 MB
    private const int Iterations = 3;
    private const int Parallelism = 4;

    /// <summary>生成新的密码哈希字符串。</summary>
    public static string Hash(string password)
    {
        ArgumentException.ThrowIfNullOrEmpty(password);

        byte[] salt = RandomNumberGenerator.GetBytes(SaltSize);
        byte[] hash = ComputeHash(password, salt, MemoryKb, Iterations, Parallelism);

        return string.Join('.',
            Iterations,
            MemoryKb,
            Parallelism,
            Convert.ToBase64String(salt),
            Convert.ToBase64String(hash));
    }

    /// <summary>验证密码。任何格式错误均返回 false，不抛异常。</summary>
    public static bool Verify(string password, string? stored)
    {
        if (string.IsNullOrEmpty(password) || string.IsNullOrEmpty(stored))
            return false;

        string[] parts = stored.Split('.');
        if (parts.Length != 5)
            return false;

        if (!int.TryParse(parts[0], out int iterations) ||
            !int.TryParse(parts[1], out int memoryKb) ||
            !int.TryParse(parts[2], out int parallelism))
            return false;

        // 防御性上限，避免恶意配置导致内存耗尽
        if (iterations is < 1 or > 10 ||
            memoryKb is < 8192 or > 262144 ||
            parallelism is < 1 or > 16)
            return false;

        byte[] salt, expected;
        try
        {
            salt = Convert.FromBase64String(parts[3]);
            expected = Convert.FromBase64String(parts[4]);
        }
        catch (FormatException)
        {
            return false;
        }

        if (salt.Length < 8 || expected.Length < 16)
            return false;

        byte[] actual = ComputeHash(password, salt, memoryKb, iterations, parallelism);
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    /// <summary>判断存储的哈希是否使用了当前推荐的参数（用于提示用户升级）。</summary>
    public static bool NeedsRehash(string? stored)
    {
        if (string.IsNullOrEmpty(stored)) return true;
        string[] parts = stored.Split('.');
        if (parts.Length != 5) return true;
        return parts[0] != Iterations.ToString()
            || parts[1] != MemoryKb.ToString()
            || parts[2] != Parallelism.ToString();
    }

    private static byte[] ComputeHash(string password, byte[] salt, int memoryKb, int iterations, int parallelism)
    {
        using var argon2 = new Argon2id(Encoding.UTF8.GetBytes(password))
        {
            Salt = salt,
            MemorySize = memoryKb,
            Iterations = iterations,
            DegreeOfParallelism = parallelism
        };
        return argon2.GetBytes(HashSize);
    }
}
