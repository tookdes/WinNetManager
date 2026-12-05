using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Text;
using WinNetManager.Models;

namespace WinNetManager.Services;

public class DnsNrptManager
{
    private static string RunPowerShell(string script, out string error, int timeoutMs = 15000)
        => ProcessRunner.RunPowerShell(script, out error, timeoutMs);

    private static string RunPowerShell(string script, out string error, out int exitCode, int timeoutMs = 15000)
        => ProcessRunner.RunPowerShell(script, out error, out exitCode, timeoutMs);

    public List<NrptRule> GetRules()
    {
        var rules = new List<NrptRule>();

        string script =
            "Get-DnsClientNrptRule | " +
            "Select-Object Name, Namespace, @{Name='NameServers';Expression={[string]::Join(',', $_.NameServers)}}, Comment, GpoName | " +
            "ConvertTo-Csv -NoTypeInformation";

        string error;
        string output = RunPowerShell(script, out error);

        if (!string.IsNullOrEmpty(error) && !CI(error, "警告") && !CI(error, "Warning"))
            return rules;

        var lines = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length < 2) return rules;

        string[] headers = ParseCsvLine(lines[0]);
        int idxName = Array.IndexOf(headers, "Name");
        int idxNs = Array.IndexOf(headers, "Namespace");
        int idxServers = Array.IndexOf(headers, "NameServers");
        int idxComment = Array.IndexOf(headers, "Comment");
        int idxGpo = Array.IndexOf(headers, "GpoName");

        for (int i = 1; i < lines.Length; i++)
        {
            string[] values = ParseCsvLine(lines[i]);
            if (values.Length < 2) continue;

            string ns = idxNs >= 0 && idxNs < values.Length ? values[idxNs] : "";
            if (string.IsNullOrEmpty(ns)) continue;

            rules.Add(new NrptRule
            {
                Name = idxName >= 0 && idxName < values.Length ? values[idxName] : "",
                Namespace = ns,
                NameServers = idxServers >= 0 && idxServers < values.Length ? values[idxServers] : "",
                Comment = idxComment >= 0 && idxComment < values.Length ? values[idxComment] : "",
                GpoName = idxGpo >= 0 && idxGpo < values.Length ? values[idxGpo] : "",
            });
        }

        return rules;
    }

    public List<InterfaceDnsInfo> GetInterfaceDnsServers()
    {
        var list = new List<InterfaceDnsInfo>();

        string script =
            "Get-DnsClientServerAddress | " +
            "Select-Object InterfaceAlias, InterfaceIndex, AddressFamily, @{Name='ServerAddresses';Expression={[string]::Join(',', $_.ServerAddresses)}} | " +
            "ConvertTo-Csv -NoTypeInformation";

        string error;
        string output = RunPowerShell(script, out error);

        if (!string.IsNullOrEmpty(error) && !CI(error, "警告") && !CI(error, "Warning"))
            return list;

        var lines = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length < 2) return list;

        string[] headers = ParseCsvLine(lines[0]);
        int idxAlias = Array.IndexOf(headers, "InterfaceAlias");
        int idxIndex = Array.IndexOf(headers, "InterfaceIndex");
        int idxFamily = Array.IndexOf(headers, "AddressFamily");
        int idxServers = Array.IndexOf(headers, "ServerAddresses");

        for (int i = 1; i < lines.Length; i++)
        {
            string[] values = ParseCsvLine(lines[i]);
            if (values.Length < 2) continue;

            string alias = idxAlias >= 0 && idxAlias < values.Length ? values[idxAlias] : "";
            if (string.IsNullOrEmpty(alias)) continue;

            string family = idxFamily >= 0 && idxFamily < values.Length ? values[idxFamily] : "";
            if (family == "2") family = "IPv4";
            else if (family == "23") family = "IPv6";

            string servers = idxServers >= 0 && idxServers < values.Length ? values[idxServers] : "";

            list.Add(new InterfaceDnsInfo
            {
                InterfaceAlias = alias,
                InterfaceIndex = idxIndex >= 0 && idxIndex < values.Length ? values[idxIndex] : "",
                AddressFamily = family,
                ServerAddresses = servers
            });
        }

        return list;
    }

    public DnsResult SetInterfaceDns(string alias, string family, string servers)
    {
        var familyArg = family == "IPv6" ? "IPv6" : "IPv4";
        var safeAlias = ProcessRunner.EscapePsSingleQuoted(alias);
        var targetObject = $"Get-DnsClientServerAddress -InterfaceAlias '{safeAlias}' -AddressFamily {familyArg}";

        if (string.IsNullOrWhiteSpace(servers))
        {
            string resetScript = $"{targetObject} | Set-DnsClientServerAddress -ResetServerAddresses";
            return ExecuteDnsPowerShell(resetScript);
        }

        var serverParts = servers.Split(new[] { ',', ' ', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (serverParts.Length == 0)
            return new DnsResult { Success = false, Message = "至少输入一个 DNS 服务器地址。" };

        var escapedServers = new List<string>();
        foreach (var part in serverParts)
        {
            if (!IPAddress.TryParse(part, out var ip))
                return new DnsResult { Success = false, Message = $"无效的 DNS 服务器地址：{part}" };

            bool familyMatches = familyArg == "IPv6"
                ? ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
                : ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork;
            if (!familyMatches)
                return new DnsResult { Success = false, Message = $"DNS 服务器地址与地址族 {familyArg} 不匹配：{part}" };

            escapedServers.Add($"'{ProcessRunner.EscapePsSingleQuoted(part)}'");
        }

        string script = $"{targetObject} | Set-DnsClientServerAddress -ServerAddresses {string.Join(",", escapedServers)}";
        return ExecuteDnsPowerShell(script);
    }

    private static DnsResult ExecuteDnsPowerShell(string script)
    {
        RunPowerShell(script, out string error, out int exitCode);

        if (exitCode != 0 || (!string.IsNullOrEmpty(error) && !CI(error, "警告") && !CI(error, "Warning")))
            return new DnsResult { Success = false, Message = TranslateError(string.IsNullOrWhiteSpace(error) ? $"命令执行失败（退出码 {exitCode}）。" : error.Trim()) };

        return new DnsResult { Success = true };
    }

    public DnsResult AddRule(string ns, string dnsServers, string? comment = null)
    {
        if (string.IsNullOrWhiteSpace(ns))
            return new DnsResult { Success = false, Message = "域名规则不能为空。" };

        // Validate and escape each DNS server address
        var serverParts = dnsServers.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (serverParts.Length == 0)
            return new DnsResult { Success = false, Message = "至少输入一个 DNS 服务器地址。" };
        var escapedServers = new List<string>();
        foreach (var part in serverParts)
        {
            if (!System.Net.IPAddress.TryParse(part, out _))
                return new DnsResult { Success = false, Message = $"无效的 DNS 服务器地址：{part}" };
            escapedServers.Add($"'{ProcessRunner.EscapePsSingleQuoted(part)}'");
        }

        var sb = new StringBuilder();
        sb.Append($"Add-DnsClientNrptRule -Namespace '{ProcessRunner.EscapePsSingleQuoted(ns)}' -NameServers {string.Join(",", escapedServers)}");
        if (!string.IsNullOrEmpty(comment))
            sb.Append($" -Comment '{ProcessRunner.EscapePsSingleQuoted(comment)}'");

        RunPowerShell(sb.ToString(), out string error, out int exitCode);

        if (exitCode != 0 || (!string.IsNullOrEmpty(error) && !CI(error, "警告") && !CI(error, "Warning")))
            return new DnsResult { Success = false, Message = TranslateError(string.IsNullOrWhiteSpace(error) ? $"命令执行失败（退出码 {exitCode}）。" : error.Trim()) };

        return new DnsResult { Success = true };
    }

    public DnsResult DeleteRule(string name, string gpoName)
    {
        var sb = new StringBuilder();
        sb.Append($"Remove-DnsClientNrptRule -Name '{ProcessRunner.EscapePsSingleQuoted(name)}' -Confirm:$false");
        if (!string.IsNullOrEmpty(gpoName))
            sb.Append($" -GpoName '{ProcessRunner.EscapePsSingleQuoted(gpoName)}'");

        RunPowerShell(sb.ToString(), out string error, out int exitCode);

        if (exitCode != 0 || (!string.IsNullOrEmpty(error) && !CI(error, "警告") && !CI(error, "Warning")))
            return new DnsResult { Success = false, Message = TranslateError(string.IsNullOrWhiteSpace(error) ? $"命令执行失败（退出码 {exitCode}）。" : error.Trim()) };

        return new DnsResult { Success = true };
    }

    public DnsResult FlushCache()
    {
        RunPowerShell("Clear-DnsClientCache", out string error, out int exitCode, 10000);

        if (exitCode != 0 || (!string.IsNullOrEmpty(error) && !CI(error, "警告") && !CI(error, "Warning")))
            return new DnsResult { Success = false, Message = string.IsNullOrWhiteSpace(error) ? $"命令执行失败（退出码 {exitCode}）。" : error.Trim() };

        return new DnsResult { Success = true };
    }

    public DnsResolveResult ResolveDomain(string domain)
    {
        string script = $"Resolve-DnsName '{ProcessRunner.EscapePsSingleQuoted(domain)}' | Select-Object Type, IPAddress, NameHost | ConvertTo-Csv -NoTypeInformation";

        string error;
        string output = RunPowerShell(script, out error, 15000);

        if (!string.IsNullOrEmpty(error) && !CI(error, "警告") && !CI(error, "Warning"))
            return new DnsResolveResult { Success = false, Message = error.Trim() };

        var records = new List<string>();
        var lines = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length >= 2)
        {
            string[] headers = ParseCsvLine(lines[0]);
            int idxType = Array.IndexOf(headers, "Type");
            int idxIp = Array.IndexOf(headers, "IPAddress");
            int idxHost = Array.IndexOf(headers, "NameHost");

            for (int i = 1; i < lines.Length; i++)
            {
                string[] values = ParseCsvLine(lines[i]);
                if (values.Length < 2) continue;

                string type = idxType >= 0 && idxType < values.Length ? values[idxType] : "";
                string ip = idxIp >= 0 && idxIp < values.Length ? values[idxIp] : "";
                string host = idxHost >= 0 && idxHost < values.Length ? values[idxHost] : "";

                if (!string.IsNullOrEmpty(ip))
                    records.Add($"[{type}] {ip}");
                else if (!string.IsNullOrEmpty(host))
                    records.Add($"[{type}] {host}");
            }
        }

        return new DnsResolveResult
        {
            Success = true,
            Records = records,
            Message = $"解析到 {records.Count} 条记录",
        };
    }

    public static string GetAddRuleCommandPreview(string ns, string dnsServers, string? comment = null)
    {
        var serverParts = dnsServers.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var escapedServers = string.Join(",", serverParts.Select(s => $"'{ProcessRunner.EscapePsSingleQuoted(s)}'"));
        var sb = new StringBuilder();
        sb.Append($"Add-DnsClientNrptRule -Namespace '{ProcessRunner.EscapePsSingleQuoted(ns)}' -NameServers {escapedServers}");
        if (!string.IsNullOrEmpty(comment))
            sb.Append($" -Comment '{ProcessRunner.EscapePsSingleQuoted(comment)}'");
        return sb.ToString();
    }

    public static string GetDeleteRuleCommandPreview(string name, string gpoName)
    {
        var sb = new StringBuilder();
        sb.Append($"Remove-DnsClientNrptRule -Name '{ProcessRunner.EscapePsSingleQuoted(name)}' -Confirm:$false");
        if (!string.IsNullOrEmpty(gpoName))
            sb.Append($" -GpoName '{ProcessRunner.EscapePsSingleQuoted(gpoName)}'");
        return sb.ToString();
    }

    private static string TranslateError(string error)
    {
        if (CI(error, "Access is denied") || CI(error, "拒绝访问") || CI(error, "requires elevation"))
            return "权限不足，需要以管理员身份运行。";
        if (CI(error, "already exists") || CI(error, "已存在"))
            return "该 NRPT 规则已存在。";
        if (CI(error, "not found") || CI(error, "找不到"))
            return "找不到指定的 NRPT 规则。";
        return error;
    }

    private static bool CI(string source, string value)
        => source?.IndexOf(value, StringComparison.OrdinalIgnoreCase) >= 0;

    private static string[] ParseCsvLine(string line) => CsvParser.ParseLine(line);
}

public class DnsResult
{
    public bool Success { get; set; }
    public string Message { get; set; } = "";
}

public class DnsResolveResult
{
    public bool Success { get; set; }
    public string Message { get; set; } = "";
    public List<string> Records { get; set; } = new();
}
