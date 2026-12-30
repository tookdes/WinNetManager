using System.Text.RegularExpressions;
using WinNetManager.Services;
using Xunit;

namespace WinNetManager.Tests;

public class FirewallBulkFilterTests
{
    private static readonly Regex PerRuleFilterPipeRegex = new(
        @"\$r\s*\|\s*Get-NetFirewall\w*Filter",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BuildGetInboundRulesScript_UsesBulkFilterFetchAndInstanceIdJoin(bool winNetManagerOnly)
    {
        string script = FirewallManager.BuildGetInboundRulesScript(winNetManagerOnly);

        if (winNetManagerOnly)
            Assert.Contains("-DisplayName 'WinNetManager_*'", script, StringComparison.Ordinal);
        else
            Assert.DoesNotContain("-DisplayName 'WinNetManager_*'", script, StringComparison.Ordinal);

        Assert.Contains("if ($rules.Count -eq 0) { return }", script, StringComparison.Ordinal);

        Assert.Equal(1, CountOccurrences(script, "Get-NetFirewallRule"));
        Assert.Equal(1, CountOccurrences(script, "New-WnmFilterIndex 'Get-NetFirewallPortFilter'"));
        Assert.Equal(1, CountOccurrences(script, "New-WnmFilterIndex 'Get-NetFirewallInterfaceFilter'"));
        Assert.Equal(1, CountOccurrences(script, "New-WnmFilterIndex 'Get-NetFirewallAddressFilter'"));

        Assert.Contains("$f.InstanceID", script, StringComparison.Ordinal);
        Assert.Contains("$rule.InstanceID", script, StringComparison.Ordinal);

        Assert.DoesNotMatch(PerRuleFilterPipeRegex, script);

        Assert.Contains("ConvertTo-Csv -NoTypeInformation", script, StringComparison.Ordinal);
        foreach (string column in new[]
        {
            "Name", "DisplayName", "Direction", "Action", "Enabled",
            "Profile", "Protocol", "LocalPort", "InterfaceAlias", "LocalAddress"
        })
        {
            Assert.Contains(column + " =", script, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ParseInboundRulesCsv_NormalizesFieldsAndHandlesMissingFilters()
    {
        string csv = string.Join("\r\n", new[]
        {
            "\"Name\",\"DisplayName\",\"Direction\",\"Action\",\"Enabled\",\"Profile\",\"Protocol\",\"LocalPort\",\"InterfaceAlias\",\"LocalAddress\"",
            "\"WinNetManager_abc\",\"WinNetManager_Web\",\"1\",\"2\",\"1\",\"0\",\"6\",\"80,443\",\"Ethernet,Wi-Fi\",\"10.0.0.1,10.0.0.2\"",
            "\"{guid-missing-filters}\",\"Rule With Missing Filters\",\"2\",\"4\",\"2\",\"Private\",\"256\",\"Any\",\"Any\",\"Any\"",
            "\"{guid-empty-filters}\",\"Rule With Empty Filters\",\"Inbound\",\"Block\",\"Disabled\",\"Domain\",\"\",\"\",\"\",\"\""
        });

        var rules = FirewallManager.ParseInboundRulesCsv(csv);

        Assert.Equal(3, rules.Count);

        Assert.Equal("WinNetManager_abc", rules[0].Name);
        Assert.Equal("WinNetManager_Web", rules[0].DisplayName);
        Assert.Equal("Inbound", rules[0].Direction);
        Assert.Equal("Allow", rules[0].Action);
        Assert.Equal("True", rules[0].Enabled);
        Assert.Equal("Any", rules[0].Profile);
        Assert.Equal("TCP", rules[0].Protocol);
        Assert.Equal("80,443", rules[0].LocalPort);
        Assert.Equal("Ethernet,Wi-Fi", rules[0].InterfaceAlias);
        Assert.Equal("10.0.0.1,10.0.0.2", rules[0].LocalAddress);

        Assert.Equal("{guid-missing-filters}", rules[1].Name);
        Assert.Equal("Outbound", rules[1].Direction);
        Assert.Equal("Block", rules[1].Action);
        Assert.Equal("False", rules[1].Enabled);
        Assert.Equal("Private", rules[1].Profile);
        Assert.Equal("Any", rules[1].Protocol);
        Assert.Equal("", rules[1].LocalPort);
        Assert.Equal("", rules[1].InterfaceAlias);
        Assert.Equal("", rules[1].LocalAddress);

        Assert.Equal("{guid-empty-filters}", rules[2].Name);
        Assert.Equal("Inbound", rules[2].Direction);
        Assert.Equal("Block", rules[2].Action);
        Assert.Equal("False", rules[2].Enabled);
        Assert.Equal("Domain", rules[2].Profile);
        Assert.Equal("Any", rules[2].Protocol);
        Assert.Equal("", rules[2].LocalPort);
        Assert.Equal("", rules[2].InterfaceAlias);
        Assert.Equal("", rules[2].LocalAddress);
    }

    [Theory]
    [InlineData("")]
    [InlineData("\"Name\",\"DisplayName\"")]
    public void ParseInboundRulesCsv_EmptyOrHeaderOnly_ReturnsEmptyList(string csv)
    {
        var rules = FirewallManager.ParseInboundRulesCsv(csv);

        Assert.Empty(rules);
    }

    [Fact]
    public void BuildBlockRulesDetailScript_UsesBulkFilterFetchAndPreservesSections()
    {
        string script = DiagnosticBundleService.BuildBlockRulesDetailScript();

        Assert.Contains("Get-NetFirewallRule -Enabled True -Action Block -ErrorAction SilentlyContinue", script, StringComparison.Ordinal);
        Assert.Contains("if ($rules.Count -eq 0) { return }", script, StringComparison.Ordinal);

        Assert.Equal(1, CountOccurrences(script, "Get-NetFirewallRule"));
        Assert.Equal(1, CountOccurrences(script, "New-WnmFilterIndex 'Get-NetFirewallAddressFilter'"));
        Assert.Equal(1, CountOccurrences(script, "New-WnmFilterIndex 'Get-NetFirewallPortFilter'"));
        Assert.Equal(1, CountOccurrences(script, "New-WnmFilterIndex 'Get-NetFirewallApplicationFilter'"));

        Assert.Contains("$f.InstanceID", script, StringComparison.Ordinal);
        Assert.Contains("$rule.InstanceID", script, StringComparison.Ordinal);

        Assert.DoesNotMatch(PerRuleFilterPipeRegex, script);

        Assert.Contains("===== $($r.DisplayName) =====", script, StringComparison.Ordinal);
        Assert.Contains("Select-Object Name,DisplayName,Direction,Action,Profile,InterfaceType,PolicyStoreSource | Format-List | Out-String -Width 4096", script, StringComparison.Ordinal);
        Assert.Contains("----- Address Filter -----", script, StringComparison.Ordinal);
        Assert.Contains("----- Port Filter -----", script, StringComparison.Ordinal);
        Assert.Contains("----- Application Filter -----", script, StringComparison.Ordinal);
        Assert.Contains("Select-Object Program,Package", script, StringComparison.Ordinal);
    }

    [Fact]
    public void Join_UsesBulkForUniqueKeys_AndAssociationForAmbiguousOrMissingKeys()
    {
        if (!OperatingSystem.IsWindows()) return;
        var script = FirewallManager.FilterJoinHelpers + "\n" + """
$ErrorActionPreference = 'Stop'
$script:bulk = 0
$script:associated = 0
function Get-TestFilter {
  [CmdletBinding()]param($AssociatedNetFirewallRule)
  if ($null -ne $AssociatedNetFirewallRule) {
    $script:associated++
    return [pscustomobject]@{ Value = $AssociatedNetFirewallRule.Expected }
  }
  $script:bulk++
  foreach ($pair in @('OK:tcp', 'DUP:first', 'DUP:second', 'DUP:third')) {
    $parts = $pair.Split(':')
    [pscustomobject]@{ InstanceID = $parts[0]; Value = $parts[1] }
  }
}
$index = New-WnmFilterIndex 'Get-TestFilter'
foreach ($id in @('OK', 'DUP', 'MISSING', '')) {
  $expected = if ($id -eq 'OK') { 'tcp' } else { "associated-$id" }
  $rule = [pscustomobject]@{ InstanceID = $id; Expected = $expected }
  $filter = Get-WnmFilterForRule $rule $index 'Get-TestFilter'
  if ($filter.Value -ne $expected) { throw "unexpected filter for '$id'" }
}
if ($bulk -ne 1 -or $associated -ne 3) { throw 'wrong lookup counts' }
'OK'
""";
        string output = ProcessRunner.RunPowerShell(script, out string error, out int exitCode);
        Assert.True(exitCode == 0 && output.Trim() == "OK", error);
    }

    [Fact]
    public void WindowsCi_BulkLookupsAgreeWithNetSecurityAssociations()
    {
        if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true") return;
        // Read only. Never add/enable/disable a firewall rule on the runner.
        var script = FirewallManager.FilterJoinHelpers + "\n" + """
$ErrorActionPreference = 'Stop'
$sample = @(Get-NetFirewallRule -Direction Inbound -ErrorAction Stop | Select-Object -First 5)
if (!$sample.Count) { throw 'No inbound rule found for the NetSecurity provider test.' }
foreach ($cmd in @('Get-NetFirewallPortFilter','Get-NetFirewallInterfaceFilter','Get-NetFirewallAddressFilter','Get-NetFirewallApplicationFilter')) {
  $index = New-WnmFilterIndex $cmd
  foreach ($rule in $sample) {
    $want = & $cmd -AssociatedNetFirewallRule $rule -ErrorAction Stop
    $got = Get-WnmFilterForRule $rule $index $cmd
    if ($null -eq $got -or $null -eq $want) { throw "${cmd}: missing filter" }
    foreach ($prop in @('InstanceID','LocalPort','Protocol','LocalAddress','InterfaceAlias','Program','Package')) {
      if ((@($want.$prop) -join '|') -ne (@($got.$prop) -join '|')) { throw "$cmd $prop mismatch" }
    }
  }
}
'OK'
""";
        string output = ProcessRunner.RunPowerShell(script, out string error, out int exitCode, 90000);
        Assert.True(exitCode == 0 && output.Trim() == "OK", error);
    }

    private static int CountOccurrences(string source, string needle)
    {
        int count = 0;
        int idx = 0;
        while ((idx = source.IndexOf(needle, idx, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            count++;
            idx += needle.Length;
        }
        return count;
    }
}
