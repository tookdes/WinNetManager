using WinNetManager.Core;
using WinNetManager.Core.Models;
using WinNetManager.Models;
using WinNetManager.Services;
using Xunit;

namespace WinNetManager.Tests;

public class PowerShellEscapingTests
{
    public static IEnumerable<object[]> AllSingleQuoteDelimiters()
    {
        yield return new object[] { '\'' };
        yield return new object[] { '\u2018' };
        yield return new object[] { '\u2019' };
        yield return new object[] { '\u201A' };
        yield return new object[] { '\u201B' };
    }

    public static IEnumerable<object[]> UnicodeSingleQuoteDelimiters()
    {
        yield return new object[] { '\u2018' };
        yield return new object[] { '\u2019' };
        yield return new object[] { '\u201A' };
        yield return new object[] { '\u201B' };
    }

    private static bool IsPsSingleQuote(char c) =>
        c == '\'' || c == '\u2018' || c == '\u2019' || c == '\u201A' || c == '\u201B';

    /// <summary>
    /// Simulates PowerShell single-quoted string scanning starting at the opening quote.
    /// Returns true only if the literal does not terminate before the final closing quote.
    /// </summary>
    private static bool SingleQuotedLiteralStaysClosed(string escapedBody)
    {
        string literal = "'" + escapedBody + "'";
        int i = 1;
        while (i < literal.Length)
        {
            if (IsPsSingleQuote(literal[i]))
            {
                if (i + 1 < literal.Length && IsPsSingleQuote(literal[i + 1]))
                {
                    i += 2; // Escaped quote pair stays inside the literal.
                    continue;
                }
                // Closing quote must be the final character of the literal.
                return i == literal.Length - 1;
            }
            i++;
        }
        return false;
    }

    [Theory]
    [MemberData(nameof(AllSingleQuoteDelimiters))]
    public void EscapeHelpers_DoubleAllFivePowerShellSingleQuoteDelimiters(char quote)
    {
        string payload = $"Ethernet{quote} ; Write-Output INJECTION_MARKER #";
        string expected = $"Ethernet{quote}{quote} ; Write-Output INJECTION_MARKER #";

        string core = PowerShellEscaping.EscapeSingleQuoted(payload);
        string runner = ProcessRunner.EscapePsSingleQuoted(payload);
        string compat = ProcessRunnerCompat.EscapePs(payload);

        Assert.Equal(expected, core);
        Assert.Equal(expected, runner);
        Assert.Equal(expected, compat);
        Assert.True(SingleQuotedLiteralStaysClosed(runner));
        Assert.True(SingleQuotedLiteralStaysClosed(compat));
    }

    [Fact]
    public void EscapeHelpers_HandleNullEmptyAndControlCharacters()
    {
        Assert.Equal("", PowerShellEscaping.EscapeSingleQuoted(null));
        Assert.Equal("", ProcessRunner.EscapePsSingleQuoted(null));
        Assert.Equal("", ProcessRunnerCompat.EscapePs(null));
        Assert.Equal("", PowerShellEscaping.EscapeSingleQuoted(""));

        string withControls = "Ethernet\r\n\0\t (Lab) - 以太网 2";
        Assert.Equal(withControls, ProcessRunner.EscapePsSingleQuoted(withControls));
        Assert.Equal(withControls, ProcessRunnerCompat.EscapePs(withControls));
    }

    [Fact]
    public void EscapedBenignIdentifier_RoundTripsThroughWindowsPowerShell()
    {
        if (!OperatingSystem.IsWindows()) return;

        // Read only: compare exact UTF-16 bytes, without invoking any networking cmdlet.
        string name = "Lab 'O\u2018\u2019\u201A\u201B'\tA\r\nB";
        string literal = "'" + PowerShellEscaping.EscapeSingleQuoted(name) + "'";
        string script = "[Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes(" + literal + "))";
        string output = ProcessRunner.RunPowerShell(script, out string error, out int exitCode);
        Assert.True(exitCode == 0, error);
        Assert.Equal(Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(name)), output.Trim());
    }

    [Theory]
    [MemberData(nameof(AllSingleQuoteDelimiters))]
    public void BuildDynamicSyncScript_DoublesAllFiveSingleQuoteDelimiters(char quote)
    {
        string alias = $"Ethernet{quote} ; Write-Output INJECTION_MARKER #";
        var route = new RouteEntry
        {
            AddressFamily = "IPv4",
            DestinationPrefix = "10.0.0.0/8",
            InterfaceAlias = alias,
            RouteMetric = "10",
            IsDynamicGateway = true
        };

        string script = RoutingManager.BuildDynamicSyncScript(route, 3);
        string expectedEscaped = $"Ethernet{quote}{quote} ; Write-Output INJECTION_MARKER #";

        Assert.Contains($"$alias='{expectedEscaped}'", script, StringComparison.Ordinal);
        Assert.True(SingleQuotedLiteralStaysClosed(expectedEscaped));
    }

    [Theory]
    [MemberData(nameof(UnicodeSingleQuoteDelimiters))]
    public void ValidateRoute_RejectsUnicodeSingleQuoteDelimiters(char quote)
    {
        var route = ValidRoute($"Ethernet{quote} ; Write-Output INJECTION_MARKER #");

        Assert.False(RoutingManager.ValidateRoute(route, out string error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Theory]
    [InlineData("Ethernet; whoami")]
    [InlineData("Ethernet | calc")]
    [InlineData("Ethernet & calc")]
    [InlineData("Ethernet`ncalc")]
    [InlineData("Ethernet$(whoami)")]
    [InlineData("Ethernet\"Lab")]
    [InlineData("Ethernet\nLine2")]
    public void ValidateRoute_RejectsCommandSeparatorsAndControlChars(string alias)
    {
        var route = ValidRoute(alias);

        Assert.False(RoutingManager.ValidateRoute(route, out string error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Theory]
    [InlineData("以太网 2")]
    [InlineData("Ethernet (Lab) - #2")]
    [InlineData("Local Area Connection* 10")]
    [InlineData("O'Brien LAN")]
    public void ValidateRoute_PreservesLegitimateAdapterNames(string alias)
    {
        var route = ValidRoute(alias);

        Assert.True(RoutingManager.ValidateRoute(route, out string error), error);
        Assert.Equal(alias, route.InterfaceAlias);
    }

    [Theory]
    [MemberData(nameof(UnicodeSingleQuoteDelimiters))]
    public void ValidateRule_AndGetAddCommandPreview_RejectUnicodeSingleQuotesInDisplayName(char quote)
    {
        var rule = ValidFirewallRule();
        rule.DisplayName = $"WinNetManager{quote} ; Write-Output INJECTION_MARKER #";

        Assert.False(FirewallManager.ValidateRule(rule, out string error));
        Assert.False(string.IsNullOrWhiteSpace(error));
        Assert.Equal("", FirewallManager.GetAddCommandPreview(rule));
    }

    [Theory]
    [MemberData(nameof(UnicodeSingleQuoteDelimiters))]
    public void ValidateRule_AndGetAddCommandPreview_RejectUnicodeSingleQuotesInInterfaceAlias(char quote)
    {
        var rule = ValidFirewallRule();
        rule.InterfaceAlias = $"Ethernet{quote} ; Write-Output INJECTION_MARKER #";

        Assert.False(FirewallManager.ValidateRule(rule, out string error));
        Assert.False(string.IsNullOrWhiteSpace(error));
        Assert.Equal("", FirewallManager.GetAddCommandPreview(rule));
    }

    [Theory]
    [MemberData(nameof(AllSingleQuoteDelimiters))]
    public void ValidateRule_AndGetAddCommandPreview_RejectSingleQuotesInRuleName(char quote)
    {
        var rule = ValidFirewallRule();
        rule.Name = $"WinNetManager{quote} ; Write-Output INJECTION_MARKER #";

        Assert.False(FirewallManager.ValidateRule(rule, out string error));
        Assert.False(string.IsNullOrWhiteSpace(error));
        Assert.Equal("", FirewallManager.GetAddCommandPreview(rule));
    }

    [Theory]
    [InlineData("WinNetManager; whoami")]
    [InlineData("WinNetManager|calc")]
    [InlineData("WinNetManager&calc")]
    [InlineData("WinNetManager`calc")]
    [InlineData("WinNetManager$(calc)")]
    [InlineData("WinNetManager\"test")]
    [InlineData("WinNetManager\r\ncalc")]
    public void ValidateRule_RejectsCommandSeparatorsInRuleName(string ruleName)
    {
        var rule = ValidFirewallRule();
        rule.Name = ruleName;

        Assert.False(FirewallManager.ValidateRule(rule, out string error));
        Assert.False(string.IsNullOrWhiteSpace(error));
        Assert.Equal("", FirewallManager.GetAddCommandPreview(rule));
    }

    [Fact]
    public void GetAddCommandPreview_EscapesLegitimateAsciiApostropheInInterfaceAlias()
    {
        var rule = ValidFirewallRule();
        rule.Name = "{A1B2C3D4-1111-2222-3333-444455556666}";
        rule.InterfaceAlias = "O'Brien (Lab) - 以太网 2";

        string preview = FirewallManager.GetAddCommandPreview(rule);

        Assert.Contains("-Name '{A1B2C3D4-1111-2222-3333-444455556666}'", preview, StringComparison.Ordinal);
        Assert.Contains("-InterfaceAlias 'O''Brien (Lab) - 以太网 2'", preview, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(AllSingleQuoteDelimiters))]
    public void GetDeleteCommandPreview_DoublesAllFiveSingleQuoteDelimiters(char quote)
    {
        var rule = ValidFirewallRule();
        rule.Name = $"Rule{quote} ; Write-Output INJECTION_MARKER #";

        string preview = FirewallManager.GetDeleteCommandPreview(rule);
        string expected = $"Remove-NetFirewallRule -Name 'Rule{quote}{quote} ; Write-Output INJECTION_MARKER #'";

        Assert.Equal(expected, preview);
    }

    [Theory]
    [MemberData(nameof(AllSingleQuoteDelimiters))]
    public async Task RestartAdapterAction_DoublesAllFiveSingleQuoteDelimitersInExecuteAndPreview(char quote)
    {
        string adapterName = $"Ethernet{quote} ; Write-Output INJECTION_MARKER #";
        var probes = new FakeProbeSource();
        probes.Adapters["A"] = new AdapterSnapshot { Id = "A", Name = adapterName, Up = true };
        var shell = new FakeShell();
        var ctx = new ActionContext
        {
            Adapters = probes,
            Shell = shell,
            Profiles = new FakeProfileProvider(),
            ProfileMutator = new FakeProfileMutator(),
            Audit = new InMemoryAuditLog()
        };
        var action = new RestartAdapterAction { AdapterId = "A" };

        string? preview = action.BuildCommandPreview(ctx);
        ActionResult result = await action.ExecuteAsync(ctx, CancellationToken.None);

        string expectedEscaped = $"Ethernet{quote}{quote} ; Write-Output INJECTION_MARKER #";
        string expectedScript = $"Restart-NetAdapter -Name '{expectedEscaped}' -Confirm:$false";

        Assert.True(result.Ok);
        Assert.Equal(expectedScript, preview);
        Assert.Equal(expectedScript, result.CommandPreview);
        Assert.Single(shell.PowerShellScripts);
        Assert.Equal(expectedScript, shell.PowerShellScripts[0]);
        Assert.True(SingleQuotedLiteralStaysClosed(expectedEscaped));
    }

    private static RouteEntry ValidRoute(string alias) => new()
    {
        AddressFamily = "IPv4",
        DestinationPrefix = "10.0.0.0/8",
        InterfaceAlias = alias,
        NextHop = "192.0.2.1",
        RouteMetric = "10",
        IsDynamicGateway = false
    };

    private static FirewallRuleInfo ValidFirewallRule() => new()
    {
        DisplayName = "WinNetManager_Test",
        Direction = "Inbound",
        Action = "Allow",
        Enabled = "True",
        Profile = "Any",
        Protocol = "TCP",
        LocalPort = "443",
        InterfaceAlias = "",
        LocalAddress = ""
    };
}
