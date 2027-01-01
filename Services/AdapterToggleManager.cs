using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using WinNetManager.Models;

namespace WinNetManager.Services;

public sealed class AdapterToggleSnapshot
{
    public List<AdapterToggleInfo> Adapters { get; set; } = new();
    public DhcpResult GlobalIPv6Privacy { get; set; } = new();
    public DhcpResult GlobalUseTemporaryAddresses { get; set; } = new();
}

public sealed class AdapterToggleOperationResult
{
    public string AdapterName { get; set; } = "";
    public bool Success { get; set; }
    public string Message { get; set; } = "";
}

internal delegate IReadOnlyDictionary<string, int> NetBiosRegistryReader();

public class AdapterToggleManager
{
    private const string NetBtInterfacesKeyPath = @"SYSTEM\CurrentControlSet\Services\NetBT\Parameters\Interfaces";

    // Cmdlet string selectors can interpret aliases as patterns. Only pass the
    // single CIM object whose alias exactly matches the user's selection to setters.
    private const string ExactTarget =
        "$target = @($candidates | Where-Object { $_.Name -eq $name }); " +
        "if ($target.Count -ne 1) { throw 'No unique adapter matches the selected name.' }; ";
    private const string ExactIpTarget =
        "$target = @($candidates | Where-Object { $_.InterfaceAlias -eq $name }); " +
        "if ($target.Count -ne 1) { throw 'No unique IPv6 interface matches the selected alias.' }; ";

    private readonly PowerShellRunner _runPowerShell;
    private readonly NetBiosRegistryReader _readNetBiosOptions;

    public AdapterToggleManager()
        : this(DefaultRunPowerShell, DefaultReadNetBiosOptions)
    {
    }

    internal AdapterToggleManager(PowerShellRunner runPowerShell, NetBiosRegistryReader? readNetBiosOptions = null)
    {
        _runPowerShell = runPowerShell ?? DefaultRunPowerShell;
        _readNetBiosOptions = readNetBiosOptions ?? DefaultReadNetBiosOptions;
    }

    private static string DefaultRunPowerShell(string script, out string error, out int exitCode, int timeoutMs)
        => ProcessRunner.RunPowerShell(script, out error, out exitCode, timeoutMs);

    private static IReadOnlyDictionary<string, int> DefaultReadNetBiosOptions()
    {
        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var interfacesKey = Registry.LocalMachine.OpenSubKey(NetBtInterfacesKeyPath);
            if (interfacesKey == null)
                return map;

            foreach (string subKeyName in interfacesKey.GetSubKeyNames())
            {
                try
                {
                    using var subKey = interfacesKey.OpenSubKey(subKeyName);
                    object? raw = subKey?.GetValue("NetbiosOptions");
                    if (raw is int intVal)
                    {
                        map[subKeyName] = intVal;
                    }
                    else if (raw != null && int.TryParse(raw.ToString(), out int parsed))
                    {
                        map[subKeyName] = parsed;
                    }
                }
                catch
                {
                    // Ignore inaccessible subkeys, matching -ErrorAction SilentlyContinue
                }
            }
        }
        catch
        {
            // Handle missing or inaccessible HKLM NetBT key gracefully by defaulting to 0
        }

        return map;
    }

    /// <summary>
    /// Reads per-adapter toggle states (IPv6 binding, IPv6 privacy, NetBIOS over TCP/IP)
    /// and global IPv6 privacy settings using one PowerShell snapshot invocation plus
    /// an in-process HKLM NetBT registry read.
    /// </summary>
    public AdapterToggleSnapshot GetAdapterToggleSnapshot()
    {
        string script = BuildSnapshotQueryScript();
        string output = _runPowerShell(script, out string error, out _, 20000);

        var nbMap = ReadNetBiosOptionsSafe();
        return ParseSnapshotJson(output, error, nbMap);
    }

    /// <summary>
    /// Reads per-adapter toggle states: IPv6 binding, IPv6 privacy (RandomizeIdentifiers),
    /// NetBIOS over TCP/IP.
    /// </summary>
    public List<AdapterToggleInfo> GetAdapterToggles()
        => GetAdapterToggleSnapshot().Adapters;

    internal static string BuildSnapshotQueryScript()
    {
        var sb = new StringBuilder();
        sb.Append("$bindings = @(Get-NetAdapterBinding -ComponentId ms_tcpip6 -ErrorAction SilentlyContinue | ForEach-Object { ");
        sb.Append("[PSCustomObject]@{ Name = \"$($_.Name)\"; Enabled = [bool]$_.Enabled } }); ");
        sb.Append("$interfaces = @(Get-NetIPInterface -AddressFamily IPv6 -ErrorAction SilentlyContinue | ForEach-Object { ");
        sb.Append("[PSCustomObject]@{ InterfaceAlias = \"$($_.InterfaceAlias)\"; RandomizeIdentifiers = \"$($_.RandomizeIdentifiers)\" } }); ");
        sb.Append("$adapters = @(Get-NetAdapter -ErrorAction SilentlyContinue | ForEach-Object { ");
        sb.Append("[PSCustomObject]@{ Name = \"$($_.Name)\"; InterfaceGuid = \"$($_.InterfaceGuid)\"; Status = \"$($_.Status)\"; InterfaceDescription = \"$($_.InterfaceDescription)\" } }); ");
        sb.Append("$proto = $null; $protoErr = ''; ");
        sb.Append("try { ");
        sb.Append("$p = Get-NetIPv6Protocol -ErrorAction Stop | Select-Object -First 1; ");
        sb.Append("if ($null -ne $p) { ");
        sb.Append("$proto = [PSCustomObject]@{ RandomizeIdentifiers = \"$($p.RandomizeIdentifiers)\"; UseTemporaryAddresses = \"$($p.UseTemporaryAddresses)\" } ");
        sb.Append("} ");
        sb.Append("} catch { $protoErr = $_.Exception.Message }; ");
        sb.Append("[PSCustomObject]@{ ");
        sb.Append("Bindings = @($bindings); ");
        sb.Append("Interfaces = @($interfaces); ");
        sb.Append("Adapters = @($adapters); ");
        sb.Append("GlobalProtocol = $proto; ");
        sb.Append("GlobalProtocolError = \"$protoErr\" ");
        sb.Append("} | ConvertTo-Json -Depth 4 -Compress");
        return sb.ToString();
    }

    private Dictionary<string, int> ReadNetBiosOptionsSafe()
    {
        var nbMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var raw = _readNetBiosOptions();
            if (raw != null)
            {
                foreach (var kv in raw)
                    nbMap[kv.Key] = kv.Value;
            }
        }
        catch
        {
            // Default NetBiosOption to 0 when registry lookup fails
        }

        return nbMap;
    }

    private static AdapterToggleSnapshot ParseSnapshotJson(
        string output,
        string error,
        Dictionary<string, int> nbMap)
    {
        var snapshot = new AdapterToggleSnapshot
        {
            GlobalIPv6Privacy = new DhcpResult { Success = false, Message = error ?? "" },
            GlobalUseTemporaryAddresses = new DhcpResult { Success = false, Message = error ?? "" }
        };

        if (string.IsNullOrWhiteSpace(output))
            return snapshot;

        try
        {
            using var doc = JsonDocument.Parse(output.Trim());
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return snapshot;

            var ipv6Map = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in EnumerateArrayOrSingle(root, "Bindings"))
            {
                if (item.ValueKind != JsonValueKind.Object)
                    continue;

                string name = GetStringProperty(item, "Name");
                if (string.IsNullOrEmpty(name))
                    continue;

                if (TryGetPropertyIgnoreCase(item, "Enabled", out var enabledEl))
                    ipv6Map[name] = ParseBoolElement(enabledEl);
            }

            var privacyMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in EnumerateArrayOrSingle(root, "Interfaces"))
            {
                if (item.ValueKind != JsonValueKind.Object)
                    continue;

                string alias = GetStringProperty(item, "InterfaceAlias");
                if (string.IsNullOrEmpty(alias))
                    continue;

                if (TryGetPropertyIgnoreCase(item, "RandomizeIdentifiers", out var riEl))
                {
                    var state = ElementToString(riEl);
                    if (!string.IsNullOrWhiteSpace(state))
                        privacyMap[alias] = state;
                }
            }

            foreach (var item in EnumerateArrayOrSingle(root, "Adapters"))
            {
                if (item.ValueKind != JsonValueKind.Object)
                    continue;

                string adapterName = GetStringProperty(item, "Name");
                if (string.IsNullOrEmpty(adapterName))
                    continue;

                string ifGuid = GetStringProperty(item, "InterfaceGuid");
                string status = GetStringProperty(item, "Status");
                string desc = GetStringProperty(item, "InterfaceDescription");

                bool ipv6Enabled = ipv6Map.TryGetValue(adapterName, out var v6) && v6;

                string privacyState = "N/A";
                if (privacyMap.TryGetValue(adapterName, out var ps))
                    privacyState = ps;

                int nbOpt = 0; // default
                if (!string.IsNullOrEmpty(ifGuid))
                {
                    string tcpKey = $"Tcpip_{{{ifGuid.Trim('{', '}')}}}";
                    if (nbMap.TryGetValue(tcpKey, out var nbVal))
                        nbOpt = nbVal;
                }

                snapshot.Adapters.Add(new AdapterToggleInfo
                {
                    Name = adapterName,
                    Description = desc,
                    Status = status,
                    IPv6Enabled = ipv6Enabled,
                    IPv6PrivacyState = privacyState,
                    NetBiosOption = nbOpt,
                });
            }

            snapshot.Adapters.Sort((a, b) => NaturalStringComparer.CompareStrings(a.Name, b.Name));

            string protoError = GetStringProperty(root, "GlobalProtocolError");
            if (string.IsNullOrWhiteSpace(protoError))
                protoError = error ?? "";

            if (TryGetPropertyIgnoreCase(root, "GlobalProtocol", out var protoEl) &&
                protoEl.ValueKind == JsonValueKind.Object)
            {
                if (TryGetPropertyIgnoreCase(protoEl, "RandomizeIdentifiers", out var riEl) &&
                    riEl.ValueKind != JsonValueKind.Null)
                {
                    snapshot.GlobalIPv6Privacy = new DhcpResult
                    {
                        Success = true,
                        Message = ElementToString(riEl)
                    };
                }
                else
                {
                    snapshot.GlobalIPv6Privacy = new DhcpResult { Success = false, Message = protoError };
                }

                if (TryGetPropertyIgnoreCase(protoEl, "UseTemporaryAddresses", out var utaEl) &&
                    utaEl.ValueKind != JsonValueKind.Null)
                {
                    snapshot.GlobalUseTemporaryAddresses = new DhcpResult
                    {
                        Success = true,
                        Message = ElementToString(utaEl)
                    };
                }
                else
                {
                    snapshot.GlobalUseTemporaryAddresses = new DhcpResult { Success = false, Message = protoError };
                }
            }
            else
            {
                snapshot.GlobalIPv6Privacy = new DhcpResult { Success = false, Message = protoError };
                snapshot.GlobalUseTemporaryAddresses = new DhcpResult { Success = false, Message = protoError };
            }
        }
        catch (JsonException)
        {
            // Keep default empty snapshot on malformed JSON
        }

        return snapshot;
    }

    // ── Global IPv6 privacy ──────────────────────────────────────────

    public DhcpResult GetGlobalIPv6Privacy()
    {
        string script = "Get-NetIPv6Protocol | Select-Object RandomizeIdentifiers | ConvertTo-Csv -NoTypeInformation";
        string output = _runPowerShell(script, out string error, out _, 10000);
        foreach (var line in ParseCsvOutput(output))
        {
            if (line.TryGetValue("RandomizeIdentifiers", out var ri))
                return new DhcpResult { Success = true, Message = ri };
        }
        return new DhcpResult { Success = false, Message = error };
    }

    public DhcpResult SetGlobalIPv6Privacy(bool enabled)
    {
        string flag = enabled ? "Enabled" : "Disabled";
        string script = $"Set-NetIPv6Protocol -RandomizeIdentifiers {flag}";
        return RunPs(script);
    }

    public (DhcpResult RandomizeIdentifiers, DhcpResult UseTemporaryAddresses) SetGlobalPrivacy(bool enabled)
    {
        string script = BuildSetGlobalPrivacyScript(enabled);
        string output = _runPowerShell(script, out string error, out int exitCode, 15000);

        if (TryParseGlobalPrivacyJson(output, out var randomize, out var tempAddr))
            return (randomize, tempAddr);

        string fallback = BuildFallbackError(error, exitCode);
        return (
            new DhcpResult { Success = false, Message = fallback },
            new DhcpResult { Success = false, Message = fallback }
        );
    }

    internal static string BuildSetGlobalPrivacyScript(bool enabled)
    {
        string randomizeFlag = enabled ? "Enabled" : "Disabled";
        string tempFlag = enabled ? "Always" : "Disabled";

        var sb = new StringBuilder();
        sb.Append("$r1Ok = $true; $r1Msg = ''; ");
        sb.Append($"try {{ Set-NetIPv6Protocol -RandomizeIdentifiers {randomizeFlag} -ErrorAction Stop | Out-Null }} ");
        sb.Append("catch { $r1Ok = $false; $r1Msg = $_.Exception.Message }; ");
        sb.Append("$r2Ok = $true; $r2Msg = ''; ");
        sb.Append($"try {{ Set-NetIPv6Protocol -UseTemporaryAddresses {tempFlag} -ErrorAction Stop | Out-Null }} ");
        sb.Append("catch { $r2Ok = $false; $r2Msg = $_.Exception.Message }; ");
        sb.Append("[PSCustomObject]@{ ");
        sb.Append("RandomizeIdentifiers = [PSCustomObject]@{ Success = $r1Ok; Message = \"$r1Msg\" }; ");
        sb.Append("UseTemporaryAddresses = [PSCustomObject]@{ Success = $r2Ok; Message = \"$r2Msg\" } ");
        sb.Append("} | ConvertTo-Json -Depth 4 -Compress");
        return sb.ToString();
    }

    public static string GetGlobalIPv6PrivacyCommandPreview(bool enabled)
    {
        string flag = enabled ? "Enabled" : "Disabled";
        return $"Set-NetIPv6Protocol -RandomizeIdentifiers {flag}";
    }

    // ── Per-adapter IPv6 privacy ─────────────────────────────────────

    public DhcpResult SetIPv6Privacy(string adapterName, bool enabled)
    {
        var result = SetIPv6Privacy(new[] { adapterName }, enabled)[0];
        return new DhcpResult { Success = result.Success, Message = result.Message };
    }

    public List<AdapterToggleOperationResult> SetIPv6Privacy(IEnumerable<string> adapterNames, bool enabled)
    {
        var names = adapterNames?.ToList() ?? new List<string>();
        if (names.Count == 0)
            return new List<AdapterToggleOperationResult>();

        string script = BuildSetIPv6PrivacyBatchScript(names, enabled);
        return RunBatchWrite(names, script);
    }

    internal static string BuildSetIPv6PrivacyBatchScript(IEnumerable<string> adapterNames, bool enabled)
    {
        string flag = enabled ? "Enabled" : "Disabled";
        return BuildPerAdapterBatchScript(
            adapterNames,
            "$candidates = @(Get-NetIPInterface -AddressFamily IPv6 -ErrorAction Stop); " +
            "$canSetPrivacy = (Get-Command Set-NetIPInterface -ErrorAction Stop).Parameters.ContainsKey('RandomizeIdentifiers'); ",
            "if (-not $canSetPrivacy) { throw 'Per-interface RandomizeIdentifiers is not supported on this system.' }; " +
            ExactIpTarget + $"Set-NetIPInterface -InputObject $target[0] -RandomizeIdentifiers {flag} -ErrorAction Stop | Out-Null");
    }

    public static string GetIPv6PrivacyCommandPreview(string adapterName, bool enabled)
    {
        string flag = enabled ? "Enabled" : "Disabled";
        return $"Get-NetIPInterface -AddressFamily IPv6 | Where-Object {{ $_.InterfaceAlias -eq '{ProcessRunner.EscapePsSingleQuoted(adapterName)}' }} | Set-NetIPInterface -RandomizeIdentifiers {flag}";
    }

    // ── IPv6 binding on/off ──────────────────────────────────────────

    public DhcpResult SetIPv6Binding(string adapterName, bool enabled)
    {
        var result = SetIPv6Binding(new[] { adapterName }, enabled)[0];
        return new DhcpResult { Success = result.Success, Message = result.Message };
    }

    public List<AdapterToggleOperationResult> SetIPv6Binding(IEnumerable<string> adapterNames, bool enabled)
    {
        var names = adapterNames?.ToList() ?? new List<string>();
        if (names.Count == 0)
            return new List<AdapterToggleOperationResult>();

        string script = BuildSetIPv6BindingBatchScript(names, enabled);
        return RunBatchWrite(names, script);
    }

    internal static string BuildSetIPv6BindingBatchScript(IEnumerable<string> adapterNames, bool enabled)
    {
        string verb = enabled ? "Enable" : "Disable";
        return BuildPerAdapterBatchScript(
            adapterNames,
            "$candidates = @(Get-NetAdapterBinding -ComponentId ms_tcpip6 -ErrorAction Stop); ",
            ExactTarget + $"{verb}-NetAdapterBinding -InputObject $target[0] -ErrorAction Stop | Out-Null");
    }

    public static string GetIPv6BindingCommandPreview(string adapterName, bool enabled)
    {
        string verb = enabled ? "Enable" : "Disable";
        return $"Get-NetAdapterBinding -ComponentId ms_tcpip6 | Where-Object {{ $_.Name -eq '{ProcessRunner.EscapePsSingleQuoted(adapterName)}' }} | {verb}-NetAdapterBinding";
    }

    // ── NetBIOS over TCP/IP ──────────────────────────────────────────

    public DhcpResult SetNetBios(string adapterName, int option)
    {
        var result = SetNetBios(new[] { adapterName }, option)[0];
        return new DhcpResult { Success = result.Success, Message = result.Message };
    }

    public List<AdapterToggleOperationResult> SetNetBios(IEnumerable<string> adapterNames, int option)
    {
        var names = adapterNames?.ToList() ?? new List<string>();
        if (names.Count == 0)
            return new List<AdapterToggleOperationResult>();

        string script = BuildSetNetBiosBatchScript(names, option);
        return RunBatchWrite(names, script);
    }

    internal static string BuildSetNetBiosBatchScript(IEnumerable<string> adapterNames, int option)
    {
        string body =
            ExactTarget + "$guid = ([guid]$target[0].InterfaceGuid).ToString('D'); " +
            "$path = \"HKLM:\\SYSTEM\\CurrentControlSet\\Services\\NetBT\\Parameters\\Interfaces\\Tcpip_{$guid}\"; " +
            "if (-not (Test-Path -LiteralPath $path)) { throw \"NetBIOS registry key not found: $path\" }; " +
            $"Set-ItemProperty -LiteralPath $path -Name 'NetbiosOptions' -Value {option} -Type DWord -ErrorAction Stop";
        return BuildPerAdapterBatchScript(adapterNames, "$candidates = @(Get-NetAdapter -ErrorAction Stop); ", body);
    }

    public static string GetNetBiosCommandPreview(string adapterName, int option)
    {
        string optName = option switch { 0 => "Default (DHCP)", 1 => "Enabled", 2 => "Disabled", _ => option.ToString() };
        return $"# NetBIOS over TCP/IP -> {optName}\n" +
               $"$guid = (Get-NetAdapter | Where-Object {{ $_.Name -eq '{ProcessRunner.EscapePsSingleQuoted(adapterName)}' }}).InterfaceGuid.ToString().Trim('{{','}}')\n" +
               $"Set-ItemProperty 'HKLM:\\...\\NetBT\\Parameters\\Interfaces\\Tcpip_{{$guid}}' -Name NetbiosOptions -Value {option} -Type DWord";
    }

    // ── Use temporary IPv6 addresses (global) ────────────────────────

    public DhcpResult GetGlobalUseTemporaryAddresses()
    {
        string script = "Get-NetIPv6Protocol | Select-Object UseTemporaryAddresses | ConvertTo-Csv -NoTypeInformation";
        string output = _runPowerShell(script, out string error, out _, 10000);
        foreach (var line in ParseCsvOutput(output))
        {
            if (line.TryGetValue("UseTemporaryAddresses", out var val))
                return new DhcpResult { Success = true, Message = val };
        }
        return new DhcpResult { Success = false, Message = error };
    }

    public DhcpResult SetGlobalUseTemporaryAddresses(bool enabled)
    {
        string flag = enabled ? "Always" : "Disabled";
        string script = $"Set-NetIPv6Protocol -UseTemporaryAddresses {flag}";
        return RunPs(script);
    }

    public static string GetGlobalUseTemporaryAddressesCommandPreview(bool enabled)
    {
        string flag = enabled ? "Always" : "Disabled";
        return $"Set-NetIPv6Protocol -UseTemporaryAddresses {flag}";
    }

    // ── Helpers ──────────────────────────────────────────────────────

    private static string BuildPerAdapterBatchScript(IEnumerable<string> adapterNames, string prepare, string tryBody)
    {
        var escapedNames = adapterNames.Select(n => $"'{ProcessRunner.EscapePsSingleQuoted(n)}'");
        var sb = new StringBuilder();
        sb.Append(prepare);
        sb.Append("$names = @(");
        sb.Append(string.Join(", ", escapedNames));
        sb.Append("); $results = @(); ");
        sb.Append("foreach ($name in $names) { ");
        sb.Append("$ok = $true; $msg = ''; ");
        sb.Append("try { ");
        sb.Append(tryBody);
        sb.Append(" } catch { $ok = $false; $msg = $_.Exception.Message }; ");
        sb.Append("$results += [PSCustomObject]@{ Name = $name; Success = $ok; Message = \"$msg\" } ");
        sb.Append("}; ");
        sb.Append("[PSCustomObject]@{ Results = @($results) } | ConvertTo-Json -Depth 4 -Compress");
        return sb.ToString();
    }

    private List<AdapterToggleOperationResult> RunBatchWrite(List<string> adapterNames, string script)
    {
        int timeoutMs = Math.Max(15000, Math.Min(120000, adapterNames.Count * 10000));
        string output = _runPowerShell(script, out string error, out int exitCode, timeoutMs);

        if (TryParseBatchResultsJson(output, out var parsed))
        {
            string fallback = BuildFallbackError(error, exitCode);
            var remainingByName = new Dictionary<string, Queue<AdapterToggleOperationResult>>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in parsed)
            {
                if (!remainingByName.TryGetValue(item.AdapterName, out var queue))
                {
                    queue = new Queue<AdapterToggleOperationResult>();
                    remainingByName[item.AdapterName] = queue;
                }
                queue.Enqueue(item);
            }

            var aligned = new List<AdapterToggleOperationResult>(adapterNames.Count);
            foreach (string name in adapterNames)
            {
                if (remainingByName.TryGetValue(name, out var queue) && queue.Count > 0)
                {
                    var item = queue.Dequeue();
                    aligned.Add(new AdapterToggleOperationResult
                    {
                        AdapterName = name,
                        Success = item.Success,
                        Message = item.Success ? item.Message : TranslateElevationError(item.Message)
                    });
                }
                else
                {
                    aligned.Add(new AdapterToggleOperationResult
                    {
                        AdapterName = name,
                        Success = false,
                        Message = fallback
                    });
                }
            }

            return aligned;
        }

        string processFallback = BuildFallbackError(error, exitCode);
        return adapterNames.Select(name => new AdapterToggleOperationResult
        {
            AdapterName = name,
            Success = false,
            Message = processFallback
        }).ToList();
    }

    private static bool TryParseBatchResultsJson(string output, out List<AdapterToggleOperationResult> results)
    {
        results = new List<AdapterToggleOperationResult>();
        if (string.IsNullOrWhiteSpace(output))
            return false;

        try
        {
            using var doc = JsonDocument.Parse(output.Trim());
            var root = doc.RootElement;

            IEnumerable<JsonElement> items;
            if (root.ValueKind == JsonValueKind.Object && TryGetPropertyIgnoreCase(root, "Results", out _))
            {
                items = EnumerateArrayOrSingle(root, "Results");
            }
            else if (root.ValueKind == JsonValueKind.Array)
            {
                items = root.EnumerateArray();
            }
            else if (root.ValueKind == JsonValueKind.Object && TryGetPropertyIgnoreCase(root, "Name", out _))
            {
                items = new[] { root };
            }
            else
            {
                return false;
            }

            foreach (var item in items)
            {
                if (item.ValueKind != JsonValueKind.Object)
                    continue;

                bool success = TryGetPropertyIgnoreCase(item, "Success", out var okEl) && ParseBoolElement(okEl);
                results.Add(new AdapterToggleOperationResult
                {
                    AdapterName = GetStringProperty(item, "Name"),
                    Success = success,
                    Message = GetStringProperty(item, "Message").Trim()
                });
            }

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryParseGlobalPrivacyJson(
        string output,
        out DhcpResult randomizeIdentifiers,
        out DhcpResult useTemporaryAddresses)
    {
        randomizeIdentifiers = new DhcpResult();
        useTemporaryAddresses = new DhcpResult();

        if (string.IsNullOrWhiteSpace(output))
            return false;

        try
        {
            using var doc = JsonDocument.Parse(output.Trim());
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return false;

            if (!TryGetPropertyIgnoreCase(root, "RandomizeIdentifiers", out var r1El) ||
                !TryGetPropertyIgnoreCase(root, "UseTemporaryAddresses", out var r2El) ||
                r1El.ValueKind != JsonValueKind.Object ||
                r2El.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            randomizeIdentifiers = ParseOperationDhcpResult(r1El);
            useTemporaryAddresses = ParseOperationDhcpResult(r2El);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static DhcpResult ParseOperationDhcpResult(JsonElement element)
    {
        bool success = TryGetPropertyIgnoreCase(element, "Success", out var okEl) && ParseBoolElement(okEl);
        string msg = GetStringProperty(element, "Message").Trim();
        return new DhcpResult
        {
            Success = success,
            Message = success ? msg : TranslateElevationError(msg)
        };
    }

    private DhcpResult RunPs(string script)
    {
        string output = _runPowerShell(script, out string error, out int exitCode, 15000);

        if (exitCode != 0 || (!string.IsNullOrEmpty(error) && !CI(error, "\u8b66\u544a") && !CI(error, "Warning")))
        {
            string msg = TranslateElevationError(error);
            return new DhcpResult { Success = false, Message = msg };
        }
        return new DhcpResult { Success = true, Message = output?.Trim() ?? "" };
    }

    private static string BuildFallbackError(string error, int exitCode)
    {
        string msg = TranslateElevationError(error);
        if (!string.IsNullOrEmpty(msg))
            return msg;
        return exitCode != 0 ? $"PowerShell exited with code {exitCode}; the change could not be confirmed." : "PowerShell did not return a result for this setting.";
    }

    private static string TranslateElevationError(string? message)
    {
        string msg = message?.Trim() ?? "";
        if (CI(msg, "requires elevation") || CI(msg, "Access is denied") || CI(msg, "\u62d2\u7edd\u8bbf\u95ee"))
            return "\u9519\u8bef\uff1a\u9700\u8981\u4ee5\u7ba1\u7406\u5458\u8eab\u4efd\u8fd0\u884c\u672c\u7a0b\u5e8f\u3002";
        return msg;
    }

    private static IEnumerable<JsonElement> EnumerateArrayOrSingle(JsonElement parent, string propertyName)
    {
        if (!TryGetPropertyIgnoreCase(parent, propertyName, out var prop))
            yield break;

        if (prop.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in prop.EnumerateArray())
                yield return item;
        }
        else if (prop.ValueKind == JsonValueKind.Object)
        {
            yield return prop;
        }
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement element, string propertyName, out JsonElement value)
    {
        if (element.TryGetProperty(propertyName, out value))
            return true;

        foreach (var prop in element.EnumerateObject())
        {
            if (string.Equals(prop.Name, propertyName, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static string GetStringProperty(JsonElement element, string propertyName)
    {
        if (!TryGetPropertyIgnoreCase(element, propertyName, out var prop))
            return "";

        return ElementToString(prop);
    }

    private static string ElementToString(JsonElement prop)
    {
        return prop.ValueKind switch
        {
            JsonValueKind.String => prop.GetString() ?? "",
            JsonValueKind.Number => prop.GetRawText(),
            JsonValueKind.True => "True",
            JsonValueKind.False => "False",
            _ => ""
        };
    }

    private static bool ParseBoolElement(JsonElement prop)
    {
        return prop.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number => prop.TryGetInt32(out int num) && num != 0,
            JsonValueKind.String => IsTrue(prop.GetString() ?? ""),
            _ => false
        };
    }

    private static List<Dictionary<string, string>> ParseCsvOutput(string output)
    {
        var result = new List<Dictionary<string, string>>();
        if (string.IsNullOrWhiteSpace(output)) return result;

        var lines = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length < 2) return result;

        string[] headers = CsvParser.ParseLine(lines[0]);
        for (int i = 1; i < lines.Length; i++)
        {
            string[] values = CsvParser.ParseLine(lines[i]);
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int j = 0; j < headers.Length && j < values.Length; j++)
                dict[headers[j]] = values[j];
            result.Add(dict);
        }
        return result;
    }

    private static bool IsTrue(string value)
        => value == "1"
            || value.Equals("True", StringComparison.OrdinalIgnoreCase)
            || value.Equals("Enabled", StringComparison.OrdinalIgnoreCase);

    private static bool CI(string? source, string value)
        => source?.IndexOf(value, StringComparison.OrdinalIgnoreCase) >= 0;
}
