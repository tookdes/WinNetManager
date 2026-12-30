using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Xml;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace WinNetManager.Services;

public static class ProcessRunner
{
    static ProcessRunner()
    {
        // Register legacy Windows code pages once for native console tools.
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    [DllImport("kernel32.dll")]
    private static extern uint GetOEMCP();

    private static Encoding GetNativeConsoleEncoding()
    {
        int? configuredCodePage = null;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Console");
            object? raw = key?.GetValue("CodePage");
            if (raw is int i && i > 0)
                configuredCodePage = i;
            else if (raw != null && int.TryParse(raw.ToString(), out int parsed) && parsed > 0)
                configuredCodePage = parsed;
        }
        catch { }

        int oemCodePage = 0;
        try { oemCodePage = checked((int)GetOEMCP()); }
        catch { }

        return ResolveNativeConsoleEncoding(configuredCodePage, oemCodePage);
    }

    internal static Encoding ResolveNativeConsoleEncoding(int? configuredCodePage, int oemCodePage)
    {
        if (configuredCodePage is > 0)
        {
            try { return Encoding.GetEncoding(configuredCodePage.Value); }
            catch { }
        }

        if (oemCodePage > 0)
        {
            try { return Encoding.GetEncoding(oemCodePage); }
            catch { }
        }

        try { return Console.OutputEncoding; }
        catch { return Encoding.UTF8; }
    }
    /// <summary>
    /// Runs an external process, reading stdout/stderr asynchronously to avoid deadlocks.
    /// Kills the process if it exceeds the timeout.
    /// </summary>
    public static string Run(string fileName, string arguments, out string error, int timeoutMs = 30000, CancellationToken cancellationToken = default)
    {
        return Run(fileName, arguments, out error, out _, timeoutMs, cancellationToken);
    }

    public static string Run(string fileName, IEnumerable<string> arguments, out string error, int timeoutMs = 30000, CancellationToken cancellationToken = default)
    {
        return Run(fileName, arguments, out error, out _, timeoutMs, cancellationToken);
    }

    /// <summary>
    /// Runs an external process, reading stdout/stderr asynchronously to avoid deadlocks.
    /// Kills the process if it exceeds the timeout. Returns the process exit code.
    /// </summary>
    public static string Run(string fileName, string arguments, out string error, out int exitCode, int timeoutMs = 30000, CancellationToken cancellationToken = default)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        return Run(psi, out error, out exitCode, timeoutMs, cancellationToken);
    }

    public static string Run(string fileName, IEnumerable<string> arguments, out string error, out int exitCode, int timeoutMs = 30000, CancellationToken cancellationToken = default)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        foreach (var arg in arguments)
            psi.ArgumentList.Add(arg);

        return Run(psi, out error, out exitCode, timeoutMs, cancellationToken);
    }

    /// <summary>
    /// Runs a native Windows console tool using the effective console code page.
    /// HKCU\Console\CodePage takes precedence because Windows console tools can be
    /// configured to emit UTF-8 even when GetOEMCP() still reports a legacy OEM page.
    /// Falls back to GetOEMCP(), then Console.OutputEncoding.
    /// </summary>
    public static string RunNative(string fileName, string arguments, out string error, int timeoutMs = 30000, CancellationToken cancellationToken = default)
        => RunNative(fileName, arguments, out error, out _, timeoutMs, cancellationToken);

    public static string RunNative(string fileName, string arguments, out string error, out int exitCode, int timeoutMs = 30000, CancellationToken cancellationToken = default)
    {
        Encoding encoding = GetNativeConsoleEncoding();

        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = encoding,
            StandardErrorEncoding = encoding,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        return Run(psi, out error, out exitCode, timeoutMs, cancellationToken);
    }

    public static string RunNative(string fileName, IEnumerable<string> arguments, out string error, int timeoutMs = 30000, CancellationToken cancellationToken = default)
        => RunNative(fileName, arguments, out error, out _, timeoutMs, cancellationToken);

    public static string RunNative(string fileName, IEnumerable<string> arguments, out string error, out int exitCode, int timeoutMs = 30000, CancellationToken cancellationToken = default)
    {
        Encoding encoding = GetNativeConsoleEncoding();
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = encoding,
            StandardErrorEncoding = encoding,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in arguments)
            psi.ArgumentList.Add(arg);

        return Run(psi, out error, out exitCode, timeoutMs, cancellationToken);
    }

    private static string Run(ProcessStartInfo psi, out string error, out int exitCode, int timeoutMs, CancellationToken cancellationToken)
    {
        error = "";
        exitCode = -1;
        try
        {
            using var p = Process.Start(psi);
            if (p == null) return "";

            var outputBuilder = new StringBuilder();
            var errorBuilder = new StringBuilder();
            object outputLock = new();
            object errorLock = new();

            p.OutputDataReceived += (_, e) =>
            {
                if (e.Data == null) return;
                lock (outputLock) outputBuilder.AppendLine(e.Data);
            };
            p.ErrorDataReceived += (_, e) =>
            {
                if (e.Data == null) return;
                lock (errorLock) errorBuilder.AppendLine(e.Data);
            };

            p.BeginOutputReadLine();
            p.BeginErrorReadLine();

            var waitSw = Stopwatch.StartNew();
            while (!p.WaitForExit(200))
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    try { p.Kill(entireProcessTree: true); p.WaitForExit(5000); } catch { }
                    throw new OperationCanceledException(cancellationToken);
                }

                if (waitSw.ElapsedMilliseconds >= timeoutMs)
                {
                    try { p.Kill(entireProcessTree: true); p.WaitForExit(5000); } catch { }
                    exitCode = -2;
                    error = $"Process timed out after {timeoutMs} ms.";
                    string timeoutError;
                    string timeoutOutput;
                    lock (errorLock) timeoutError = errorBuilder.ToString();
                    lock (outputLock) timeoutOutput = outputBuilder.ToString();
                    if (!string.IsNullOrWhiteSpace(timeoutError))
                        error += Environment.NewLine + CleanCliXml(timeoutError).Trim();
                    return timeoutOutput;
                }
            }

            p.WaitForExit(); // Ensure async stream reads complete
            cancellationToken.ThrowIfCancellationRequested();

            exitCode = p.ExitCode;
            string finalError;
            string finalOutput;
            lock (errorLock) finalError = errorBuilder.ToString();
            lock (outputLock) finalOutput = outputBuilder.ToString();
            error = CleanCliXml(finalError);
            return finalOutput;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return "";
        }
    }

    /// <summary>
    /// Runs a PowerShell script with UTF-8 encoding, asynchronously reading output.
    /// Uses -EncodedCommand to avoid shell quoting issues entirely.
    /// Kills the process if it exceeds the timeout.
    /// </summary>
    public static string RunPowerShell(string script, out string error, int timeoutMs = 30000, CancellationToken cancellationToken = default)
        => RunPowerShell(script, out error, out _, timeoutMs, cancellationToken);

    public static string RunPowerShell(string script, out string error, out int exitCode, int timeoutMs = 30000, CancellationToken cancellationToken = default)
    {
        string wrapped =
            "[Console]::OutputEncoding = [System.Text.Encoding]::UTF8; " +
            "$OutputEncoding = [System.Text.Encoding]::UTF8; " +
            "$ProgressPreference = 'SilentlyContinue'; " +
            script;

        byte[] bytes = Encoding.Unicode.GetBytes(wrapped);
        string encoded = Convert.ToBase64String(bytes);
        string args = $"-NoProfile -ExecutionPolicy Bypass -EncodedCommand {encoded}";
        return Run("powershell.exe", args, out error, out exitCode, timeoutMs, cancellationToken);
    }

    /// <summary>
    /// Starts PowerShell in a visible window with the given script, using -EncodedCommand
    /// to avoid all shell quoting issues. Useful for interactive commands (tracert, etc.).
    /// </summary>
    public static void StartPowerShellWindow(string script)
    {
        byte[] bytes = Encoding.Unicode.GetBytes(script);
        string encoded = Convert.ToBase64String(bytes);
        Process.Start(new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoExit -EncodedCommand {encoded}",
            UseShellExecute = true,
        });
    }

    /// <summary>
    /// Escapes a string for safe use inside single quotes in PowerShell,
    /// doubling all five PowerShell single-quote delimiters without changing other data.
    /// Returns the escaped string (without surrounding quotes).
    /// </summary>
    public static string EscapePsSingleQuoted(string? input)
        => WinNetManager.Core.PowerShellEscaping.EscapeSingleQuoted(input);

    /// <summary>
    /// Cleans PowerShell CLIXML error output into readable text.
    /// PowerShell writes CLIXML to stderr when -EncodedCommand is used.
    /// Extracts S[@S='Error'] nodes and decodes _x000D_x000A_ sequences.
    /// Falls back to regex extraction if XML parsing fails.
    /// </summary>
    internal static string CleanCliXml(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";

        // Strip leading "#< CLIXML" line that PowerShell 5.1 prepends
        raw = Regex.Replace(raw, @"^#\<\s*CLIXML\s*", "", RegexOptions.Multiline).TrimStart();

        if (!raw.Contains("<Objs")) return raw;

        // Try regex extract Error nodes directly (fast and namespace-agnostic)
        var matches = Regex.Matches(raw, @"<S\s+S=""Error"">([^<]+)</S>");
        if (matches.Count > 0)
        {
            var sb = new StringBuilder();
            foreach (Match m in matches)
                sb.AppendLine(DecodeCliXmlChars(WebUtility.HtmlDecode(m.Groups[1].Value)));
            return sb.ToString().Trim();
        }

        // Try XML parsing as fallback
        try
        {
            var doc = new XmlDocument();
            doc.LoadXml(raw);
            var sb = new StringBuilder();
            var nsmgr = new XmlNamespaceManager(doc.NameTable);
            nsmgr.AddNamespace("ps", "http://schemas.microsoft.com/powershell/2004/04");
            var nodes = doc.SelectNodes("//ps:S[@S='Error']", nsmgr);
            if (nodes != null)
            {
                foreach (XmlNode node in nodes)
                {
                    string text = node.InnerText ?? "";
                    sb.AppendLine(DecodeCliXmlChars(text));
                }
            }
            if (sb.Length > 0) return sb.ToString().Trim();
        }
        catch { }

        // Last resort: strip all XML tags
        return Regex.Replace(raw, @"<[^>]+>", "").Trim();
    }

    private static string DecodeCliXmlChars(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        // 逐个匹配 _xHHHH_ 并解码为对应 Unicode 字符
        return Regex.Replace(text, @"_x([0-9A-Fa-f]{4})_", m =>
        {
            int code = Convert.ToInt32(m.Groups[1].Value, 16);
            return code == 0x5F ? "_" : ((char)code).ToString();
        });
    }
}
