using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.RegularExpressions;
using WinNetManager.Models;

namespace WinNetManager.Services;

public class PortProxyResult
{
    public bool Success { get; set; }
    public string Message { get; set; } = "";
}

public class PortProxyManager
{
    private static readonly string[] Directions = { "v4tov4", "v6tov4", "v4tov6", "v6tov6" };

    private static string RunCommand(string fileName, string arguments, out string error, int timeoutMs = 15000)
        => ProcessRunner.RunNative(fileName, arguments, out error, timeoutMs);

    private static string RunCommand(string fileName, string arguments, out string error, out int exitCode, int timeoutMs = 15000)
        => ProcessRunner.RunNative(fileName, arguments, out error, out exitCode, timeoutMs);

    public List<PortProxyRule> GetRules()
    {
        var rules = new List<PortProxyRule>();
        var dataRegex = new Regex(@"^(\S+)\s+(\d+)\s+(\S+)\s+(\d+)\s*$");

        foreach (var direction in Directions)
        {
            string error;
            string output = RunCommand("netsh", $"interface portproxy show {direction}", out error);

            if (!string.IsNullOrEmpty(error) && !CI(error, "警告") && !CI(error, "Warning"))
                continue;

            var lines = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            bool inDataSection = false;

            foreach (var line in lines)
            {
                var trimmed = line.Trim();
                if (string.IsNullOrEmpty(trimmed)) continue;

                // 分隔线标志着数据区域开始
                if (trimmed.StartsWith("---") || trimmed.StartsWith("==="))
                {
                    inDataSection = true;
                    continue;
                }

                if (!inDataSection) continue;

                var match = dataRegex.Match(trimmed);
                if (match.Success)
                {
                    rules.Add(new PortProxyRule
                    {
                        Direction = direction,
                        ListenAddress = match.Groups[1].Value,
                        ListenPort = match.Groups[2].Value,
                        ConnectAddress = match.Groups[3].Value,
                        ConnectPort = match.Groups[4].Value,
                        Protocol = "tcp"
                    });
                }
            }
        }

        return rules;
    }

    public PortProxyResult AddRule(PortProxyRule rule)
    {
        if (!ValidateRule(rule, out string valErr))
            return new PortProxyResult { Success = false, Message = valErr };

        string args = $"interface portproxy add {rule.Direction} " +
            $"listenaddress=\"{rule.ListenAddress}\" listenport=\"{rule.ListenPort}\" " +
            $"connectaddress=\"{rule.ConnectAddress}\" connectport=\"{rule.ConnectPort}\" " +
            $"protocol=\"{rule.Protocol}\"";

        string output = RunCommand("netsh", args, out string error, out int exitCode);

        if (exitCode != 0)
            return new PortProxyResult { Success = false, Message = TranslateError(CombineCommandOutput(output, error, exitCode)) };

        return new PortProxyResult { Success = true, Message = output.Trim() };
    }

    public PortProxyResult SetRule(PortProxyRule rule)
    {
        if (!ValidateRule(rule, out string valErr))
            return new PortProxyResult { Success = false, Message = valErr };

        string args = $"interface portproxy set {rule.Direction} " +
            $"listenaddress=\"{rule.ListenAddress}\" listenport=\"{rule.ListenPort}\" " +
            $"connectaddress=\"{rule.ConnectAddress}\" connectport=\"{rule.ConnectPort}\" " +
            $"protocol=\"{rule.Protocol}\"";

        string output = RunCommand("netsh", args, out string error, out int exitCode);

        if (exitCode != 0)
            return new PortProxyResult { Success = false, Message = TranslateError(CombineCommandOutput(output, error, exitCode)) };

        return new PortProxyResult { Success = true, Message = output.Trim() };
    }

    public PortProxyResult DeleteRule(PortProxyRule rule)
    {
        if (!ValidateDeleteKey(rule, out string valErr))
            return new PortProxyResult { Success = false, Message = valErr };

        string args = $"interface portproxy delete {rule.Direction} " +
            $"listenaddress=\"{rule.ListenAddress}\" listenport=\"{rule.ListenPort}\"";

        string output = RunCommand("netsh", args, out string error, out int exitCode);
        if (exitCode != 0)
            return new PortProxyResult { Success = false, Message = TranslateError(CombineCommandOutput(output, error, exitCode)) };

        return new PortProxyResult { Success = true, Message = output.Trim() };
    }

    public PortProxyResult ResetAll()
    {
        // 先清理本工具创建的防火墙规则
        CleanupFirewallRules();

        string output = RunCommand("netsh", "interface portproxy reset", out string error, out int exitCode);

        if (exitCode != 0)
            return new PortProxyResult { Success = false, Message = TranslateError(CombineCommandOutput(output, error, exitCode)) };

        return new PortProxyResult { Success = true, Message = output.Trim() };
    }

    private void CleanupFirewallRules()
    {
        // 通过 PowerShell 删除所有 WinNetManager_PortProxy_ 前缀的防火墙规则
        string script = "Get-NetFirewallRule -DisplayName 'WinNetManager_PortProxy_*' -ErrorAction SilentlyContinue | Remove-NetFirewallRule -ErrorAction SilentlyContinue";
        ProcessRunner.RunPowerShell(script, out _, 10000);
    }

    // --- 防火墙联动 ---

    public static string GetFirewallRuleName(PortProxyRule rule)
    {
        // IP 地址已经过 IsValidAddress 验证，但仍需过滤可能的注入字符
        var safeAddr = (rule.ListenAddress ?? "").Replace("\"", "").Replace("\\", "");
        var safePort = (rule.ListenPort ?? "").Replace("\"", "").Replace("\\", "");
        return $"WinNetManager_PortProxy_{safeAddr}_{safePort}";
    }

    /// <summary>
    /// Validates a port proxy rule for injection-safety and basic format correctness.
    /// </summary>
    private static readonly string[] ValidDirections = { "v4tov4", "v4tov6", "v6tov4", "v6tov6" };

    public static bool ValidateRule(PortProxyRule rule, out string error)
    {
        error = "";
        if (!ValidDirections.Contains(rule.Direction))
        {
            error = $"方向无效：{rule.Direction}";
            return false;
        }
        if (rule.Protocol != "tcp")
        {
            error = $"协议无效：{rule.Protocol}（仅支持 tcp）";
            return false;
        }
        if (string.IsNullOrEmpty(rule.ListenAddress) || !IsValidAddress(rule.ListenAddress, allowWildcard: true))
        {
            error = $"监听地址无效：{rule.ListenAddress}";
            return false;
        }
        if (string.IsNullOrEmpty(rule.ConnectAddress) || !IsValidAddress(rule.ConnectAddress))
        {
            error = $"目标地址无效：{rule.ConnectAddress}";
            return false;
        }
        if (!int.TryParse(rule.ListenPort, out int lp) || lp <= 0 || lp > 65535)
        {
            error = $"监听端口无效：{rule.ListenPort}";
            return false;
        }
        if (!int.TryParse(rule.ConnectPort, out int cp) || cp <= 0 || cp > 65535)
        {
            error = $"目标端口无效：{rule.ConnectPort}";
            return false;
        }
        if (System.Net.IPAddress.TryParse(rule.ListenAddress, out System.Net.IPAddress? listenIp)
            && System.Net.IPAddress.TryParse(rule.ConnectAddress, out System.Net.IPAddress? connectIp)
            && listenIp?.Equals(connectIp) == true
            && lp == cp)
        {
            error = "监听地址和端口不能与目标地址和端口相同";
            return false;
        }
        return true;
    }

    private static bool IsValidAddress(string address, bool allowWildcard = false)
    {
        if (string.IsNullOrEmpty(address)) return false;
        if (allowWildcard && address == "*") return true;
        if (address.IndexOfAny(new[] { '\"', ';', '&', '|', '<', '>', '(', ')' }) >= 0)
            return false;
        return System.Net.IPAddress.TryParse(address, out _);
    }

    private static bool ValidateDeleteKey(PortProxyRule rule, out string error)
    {
        error = "";
        if (!ValidDirections.Contains(rule.Direction))
        {
            error = $"方向无效：{rule.Direction}";
            return false;
        }
        if (!IsValidAddress(rule.ListenAddress, allowWildcard: true))
        {
            error = $"监听地址无效：{rule.ListenAddress}";
            return false;
        }
        if (!int.TryParse(rule.ListenPort, out int port) || port <= 0 || port > 65535)
        {
            error = $"监听端口无效：{rule.ListenPort}";
            return false;
        }
        return true;
    }

    public PortProxyResult AddFirewallRule(PortProxyRule rule)
    {
        string name = GetFirewallRuleName(rule);
        string args = $"advfirewall firewall add rule name=\"{name}\" " +
            $"dir=in action=allow protocol={rule.Protocol} localport={rule.ListenPort}";
        if (rule.ListenAddress != "*" && rule.ListenAddress != "0.0.0.0" && rule.ListenAddress != "::")
            args += $" localip={rule.ListenAddress}";

        string output = RunCommand("netsh", args, out string error, out int exitCode);
        if (exitCode != 0)
            return new PortProxyResult { Success = false, Message = TranslateFirewallError(CombineCommandOutput(output, error, exitCode)) };

        return new PortProxyResult { Success = true, Message = output.Trim() };
    }

    public PortProxyResult DeleteFirewallRule(PortProxyRule rule)
    {
        string name = GetFirewallRuleName(rule);
        string args = $"advfirewall firewall delete rule name=\"{name}\"";

        string output = RunCommand("netsh", args, out string error, out int exitCode);
        if (exitCode != 0)
            return new PortProxyResult { Success = false, Message = TranslateFirewallError(CombineCommandOutput(output, error, exitCode)) };

        return new PortProxyResult { Success = true, Message = output.Trim() };
    }

    public PortProxyResult UpdateFirewallRule(PortProxyRule oldRule, PortProxyRule newRule)
    {
        var delRes = DeleteFirewallRule(oldRule);

        // 删除失败且不是因为规则不存在，报告错误
        if (!delRes.Success && !CI(delRes.Message, "找不到"))
            return delRes;

        bool oldRuleExisted = delRes.Success;

        var addRes = AddFirewallRule(newRule);
        if (!addRes.Success)
        {
            // 回滚：重新添加旧防火墙规则
            if (oldRuleExisted)
                AddFirewallRule(oldRule);
            return addRes;
        }

        return new PortProxyResult { Success = true };
    }

    /// <summary>
    /// 检查 IP Helper 服务 (iphlpsvc) 是否正在运行。
    /// </summary>
    public bool IsServiceRunning()
    {
        try
        {
            string error;
            string output = RunCommand("sc", "query iphlpsvc", out error, 5000);
            return CI(output, "RUNNING") || CI(output, "正在运行");
        }
        catch
        {
            return false;
        }
    }

    private static string CombineCommandOutput(string output, string error, int exitCode)
    {
        string combined = string.Join(Environment.NewLine,
            new[] { output?.Trim(), error?.Trim() }.Where(s => !string.IsNullOrWhiteSpace(s)));
        return string.IsNullOrWhiteSpace(combined)
            ? $"命令执行失败（退出码 {exitCode}）。"
            : combined;
    }

    private static string TranslateError(string error)
    {
        if (CI(error, "Element not found") || CI(error, "找不到元素") || CI(error, "找不到"))
            return "找不到指定的端口转发规则。";
        if (CI(error, "already exists") || CI(error, "已存在"))
            return "该端口转发规则已存在。";
        if (CI(error, "Access is denied") || CI(error, "拒绝访问") || CI(error, "requires elevation"))
            return "权限不足，需要以管理员身份运行。";
        if (CI(error, "Invalid parameter") || CI(error, "参数无效"))
            return "参数无效，请检查地址和端口格式。";
        return error;
    }

    internal static string TranslateFirewallError(string error)
    {
        if (CI(error, "Access is denied") || CI(error, "拒绝访问") || CI(error, "requires elevation"))
            return "权限不足，需要以管理员身份运行。";
        if (CI(error, "No rules match") ||
            CI(error, "找不到") ||
            CI(error, "没有与指定标准相匹配的规则"))
            return "找不到指定的防火墙规则。";
        return error;
    }

    private static bool CI(string source, string value)
        => source?.IndexOf(value, StringComparison.OrdinalIgnoreCase) >= 0;
}
