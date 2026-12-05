using System;
using System.IO;

namespace WinNetManager.Services;

public static class RegistryBackupService
{
    /// <summary>
    /// 将注册表键导出到 .reg 文件。失败时抛出异常（包含 reg.exe 的错误信息）。
    /// </summary>
    public static string BackupKeyToPath(string registryPath, string filePath)
    {
        string? dir = Path.GetDirectoryName(filePath);
        if (dir != null && !Directory.Exists(dir))
            Directory.CreateDirectory(dir);

        string output = ProcessRunner.RunNative(
            "reg.exe",
            new[] { "export", registryPath, filePath, "/y" },
            out string error,
            out int exitCode,
            30000);

        if (exitCode != 0)
        {
            string detail = string.IsNullOrWhiteSpace(error) ? output : error;
            throw new InvalidOperationException(
                $"导出失败（退出码 {exitCode}）：{registryPath}\n{detail.Trim()}");
        }

        return filePath;
    }

    /// <summary>
    /// 将任意原生命令（netsh 等）的输出保存到文件。失败时抛出异常。
    /// </summary>
    public static string BackupCommandToPath(string fileName, string arguments, string filePath)
    {
        string? dir = Path.GetDirectoryName(filePath);
        if (dir != null && !Directory.Exists(dir))
            Directory.CreateDirectory(dir);

        string output = ProcessRunner.RunNative(
            fileName,
            arguments,
            out string error,
            out int exitCode,
            30000);

        if (exitCode != 0)
        {
            string detail = string.IsNullOrWhiteSpace(error) ? output : error;
            throw new InvalidOperationException(
                $"命令失败（退出码 {exitCode}）：{fileName} {arguments}\n{detail.Trim()}");
        }

        File.WriteAllText(filePath, output);
        return filePath;
    }
}
