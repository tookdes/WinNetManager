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
        Assert.Equal(1, CountOccurrences(script, "Get-NetFirewallPortFilter"));
        Assert.Equal(1, CountOccurrences(script, "Get-NetFirewallInterfaceFilter"));
        Assert.Equal(1, CountOccurrences(script, "Get-NetFirewallAddressFilter"));

        Assert.Contains("Get-NetFirewallPortFilter -ErrorAction SilentlyContinue", script, StringComparison.Ordinal);
        Assert.Contains("Get-NetFirewallInterfaceFilter -ErrorAction SilentlyContinue", script, StringComparison.Ordinal);
        Assert.Contains("Get-NetFirewallAddressFilter -ErrorAction SilentlyContinue", script, StringComparison.Ordinal);

        Assert.Contains("$f.InstanceID", script, StringComparison.Ordinal);
        Assert.Contains("$r.InstanceID", script, StringComparison.Ordinal);

        Assert.DoesNotMatch(PerRuleFilterPipeRegex, script);
        AssertNoFilterCmdletInsideRuleLoop(script);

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
        Assert.Equal(1, CountOccurrences(script, "Get-NetFirewallAddressFilter"));
        Assert.Equal(1, CountOccurrences(script, "Get-NetFirewallPortFilter"));
        Assert.Equal(1, CountOccurrences(script, "Get-NetFirewallApplicationFilter"));

        Assert.Contains("Get-NetFirewallAddressFilter -ErrorAction SilentlyContinue", script, StringComparison.Ordinal);
        Assert.Contains("Get-NetFirewallPortFilter -ErrorAction SilentlyContinue", script, StringComparison.Ordinal);
        Assert.Contains("Get-NetFirewallApplicationFilter -ErrorAction SilentlyContinue", script, StringComparison.Ordinal);

        Assert.Contains("$f.InstanceID", script, StringComparison.Ordinal);
        Assert.Contains("$r.InstanceID", script, StringComparison.Ordinal);

        Assert.DoesNotMatch(PerRuleFilterPipeRegex, script);
        AssertNoFilterCmdletInsideRuleLoop(script);

        Assert.Contains("===== $($r.DisplayName) =====", script, StringComparison.Ordinal);
        Assert.Contains("Select-Object Name,DisplayName,Direction,Action,Profile,InterfaceType,PolicyStoreSource | Format-List | Out-String -Width 4096", script, StringComparison.Ordinal);
        Assert.Contains("----- Address Filter -----", script, StringComparison.Ordinal);
        Assert.Contains("----- Port Filter -----", script, StringComparison.Ordinal);
        Assert.Contains("----- Application Filter -----", script, StringComparison.Ordinal);
        Assert.Contains("Select-Object Program,Package", script, StringComparison.Ordinal);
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

    private static void AssertNoFilterCmdletInsideRuleLoop(string script)
    {
        int loopIndex = script.IndexOf("foreach ($r in $rules)", StringComparison.OrdinalIgnoreCase);
        Assert.True(loopIndex >= 0, "Expected foreach ($r in $rules) loop in script.");

        string loopSection = script[loopIndex..];
        Assert.DoesNotMatch(
            new Regex(@"Get-NetFirewall\w*Filter", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
            loopSection);
    }
}
