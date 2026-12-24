using System.Diagnostics;
using System.Security.Cryptography;
using AppLock.Core.Models;

namespace AppLock.Core.Apps;

/// <summary>
/// 从可执行文件提取匹配所需的元数据：SHA-256、原始文件名、产品名、发布者。
/// </summary>
public static class AppMetadataReader
{
    /// <summary>读取 exe 的完整元数据，用于创建保护条目。</summary>
    public static ProtectedApp Read(string exePath)
    {
        var info = new FileInfo(exePath);
        if (!info.Exists)
            throw new FileNotFoundException("找不到可执行文件", exePath);

        var app = new ProtectedApp
        {
            ExecutablePath = info.FullName,
            FileName = info.Name,
            DisplayName = Path.GetFileNameWithoutExtension(info.Name),
            Sha256 = ComputeSha256(info.FullName)
        };

        try
        {
            var version = FileVersionInfo.GetVersionInfo(info.FullName);

            if (!string.IsNullOrWhiteSpace(version.OriginalFilename))
                app.OriginalFileName = version.OriginalFilename;

            if (!string.IsNullOrWhiteSpace(version.ProductName))
                app.DisplayName = version.ProductName;

            if (!string.IsNullOrWhiteSpace(version.CompanyName))
                app.Publisher = version.CompanyName;
        }
        catch
        {
            // 无版本信息（如部分绿色软件）时忽略
        }

        return app;
    }

    /// <summary>计算文件 SHA-256（大写十六进制）。</summary>
    public static string ComputeSha256(string filePath)
    {
        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 81920, FileOptions.SequentialScan);
        using var sha = SHA256.Create();
        return Convert.ToHexString(sha.ComputeHash(stream));
    }

    /// <summary>
    /// 判断运行中的进程是否匹配某个保护条目。
    /// 匹配优先级：
    ///   1. 进程名 / 文件名（快速路径）
    ///   2. SHA-256 哈希（最强，改名+改元数据也无法绕过）
    ///   3. 原始文件名（防改名）
    ///
    /// 注意：**不使用 CompanyName 作为判据**。
    /// 几乎所有微软自带程序的 CompanyName 都是 "Microsoft Corporation"，
    /// 若按发布者匹配，添加 notepad.exe 一条规则会拦掉所有微软签名的可执行文件。
    /// 防改名应依赖 SHA-256 或 OriginalFilename。
    /// </summary>
    public static bool Matches(ProtectedApp rule, string processName, string? filePath)
    {
        if (!rule.Enabled) return false;

        // 1. 进程名直接匹配（最快路径，无需读文件）
        string nameWithoutExt = Path.GetFileNameWithoutExtension(rule.FileName);
        if (processName.Equals(nameWithoutExt, StringComparison.OrdinalIgnoreCase))
            return true;

        if (string.IsNullOrEmpty(filePath)) return false;

        // 2. 文件名匹配
        string fileName = Path.GetFileName(filePath);
        if (fileName.Equals(rule.FileName, StringComparison.OrdinalIgnoreCase))
            return true;

        // 3. SHA-256 哈希匹配（最强，防改名 + 防篡改元数据）
        if (!string.IsNullOrWhiteSpace(rule.Sha256) &&
            FileHashCache.MatchesHash(filePath, rule.Sha256))
            return true;

        // 4. 原始文件名匹配（防改名，但不使用 CompanyName）
        try
        {
            var version = FileVersionInfo.GetVersionInfo(filePath);

            if (!string.IsNullOrWhiteSpace(rule.OriginalFileName) &&
                !string.IsNullOrWhiteSpace(version.OriginalFilename) &&
                version.OriginalFilename.Equals(rule.OriginalFileName, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        catch
        {
            // 无法读取版本信息时忽略
        }

        return false;
    }
}
