using System.Net;
using System.Net.Sockets;
using System.Xml.Linq;
using WinNetManager.Core.Models;
using WinNetManager.Core.Probing;
using WinNetManager.Models;
using WinNetManager.Services;
using Xunit;

namespace WinNetManager.Tests;

public class ServiceAuditRegressionTests
{
    [Fact]
    public void NetBiosPreview_PreservesBracedTcpipGuidKey()
    {
        string preview = AdapterToggleManager.GetNetBiosCommandPreview("以太网 2", 2);

        Assert.Contains("Tcpip_{$guid}", preview, StringComparison.Ordinal);
        Assert.DoesNotContain("Tcpip_$guid", preview, StringComparison.Ordinal);
    }

    [Fact]
    public void AutomaticMetricPreview_UsesEnumValue()
    {
        string preview = InterfaceMetricManager.GetSetAutoMetricCommandPreview("Ethernet", "IPv4");

        Assert.Contains("-AutomaticMetric Enabled", preview, StringComparison.Ordinal);
        Assert.DoesNotContain("$true", preview, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PinIpv6DefaultPreview_DoesNotDisableRouterDiscovery()
    {
        string preview = InterfaceMetricManager.GetPinIpv6DefaultCommandPreview("Ethernet", "fe80::1", 10);

        Assert.DoesNotContain("-RouterDiscovery Disabled", preview, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("RouterDiscovery 保持 Enabled", preview, StringComparison.Ordinal);
    }

    [Fact]
    public void PortProxyValidation_AllowsWildcardListenAddress()
    {
        var rule = new PortProxyRule
        {
            Direction = "v4tov4",
            Protocol = "tcp",
            ListenAddress = "*",
            ListenPort = "8080",
            ConnectAddress = "127.0.0.1",
            ConnectPort = "80"
        };

        Assert.True(PortProxyManager.ValidateRule(rule, out string error), error);
    }

    [Fact]
    public void NativeConsoleEncoding_PrefersConfiguredConsoleCodePage()
    {
        Assert.Equal(65001, ProcessRunner.ResolveNativeConsoleEncoding(65001, 936).CodePage);
        Assert.Equal(936, ProcessRunner.ResolveNativeConsoleEncoding(null, 936).CodePage);
        Assert.Equal(936, ProcessRunner.ResolveNativeConsoleEncoding(999999, 936).CodePage);
    }

    [Fact]
    public void FirewallNoMatchTranslation_RecognizesChineseNetshMessage()
    {
        string translated = PortProxyManager.TranslateFirewallError("没有与指定标准相匹配的规则。");

        Assert.Contains("找不到指定的防火墙规则", translated, StringComparison.Ordinal);
    }

    [Fact]
    public void FirewallReplace_RejectsOriginalWithoutInternalName()
    {
        var original = ValidFirewallRule();
        original.Name = "";
        var updated = ValidFirewallRule();

        var result = new FirewallManager().ReplaceRule(original, updated);

        Assert.False(result.Success);
        Assert.Contains("内部 Name", result.Message, StringComparison.Ordinal);
        Assert.True(string.IsNullOrWhiteSpace(updated.Name));
    }

    [Fact]
    public void CliXmlRegexPath_DecodesHtmlEntitiesBeforeCliXmlEscapes()
    {
        string raw = "#< CLIXML\n<Objs><S S=\"Error\">&#x5F;x0041_</S></Objs>";

        Assert.Equal("A", ProcessRunner.CleanCliXml(raw));
    }

    [Theory]
    [InlineData("10.0.0.1/33")]
    [InlineData("2001:db8::1/129")]
    public void FirewallValidation_RejectsOutOfRangeCidr(string address)
    {
        var rule = ValidFirewallRule();
        rule.LocalAddress = address;

        Assert.False(FirewallManager.ValidateRule(rule, out string error));
        Assert.Contains("CIDR", error, StringComparison.Ordinal);
    }

    [Fact]
    public void FirewallPreview_UsesInternalUniqueNameWhenProvided()
    {
        var rule = ValidFirewallRule();
        rule.Name = "WinNetManager_test_123";

        string preview = FirewallManager.GetAddCommandPreview(rule);

        Assert.Contains("-Name 'WinNetManager_test_123'", preview, StringComparison.Ordinal);
    }

    [Fact]
    public void RouteNetshArgs_KeepInterfaceAliasAsSingleNativeArgument()
    {
        var route = new RouteEntry
        {
            AddressFamily = "IPv4",
            DestinationPrefix = "10.0.0.0/8",
            InterfaceAlias = "Ethernet \"Lab\" 2",
            NextHop = "192.0.2.1",
            RouteMetric = "7"
        };

        var args = RoutingManager.BuildNetshRouteArgs(route, "add");

        Assert.Contains("interface=Ethernet \"Lab\" 2", args);
        Assert.Contains("nexthop=192.0.2.1", args);
        Assert.DoesNotContain(args, a => a.Contains("powershell", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void TcpProbeAddressFamily_FollowsBoundSourceFirst()
    {
        Assert.Equal(
            AddressFamily.InterNetwork,
            NetworkProbeManager.SelectTcpAddressFamily(
                IPAddress.Parse("192.0.2.10"),
                IPAddress.Parse("2001:db8::10"),
                AddressFamilyKind.IPv6));

        Assert.Equal(
            AddressFamily.InterNetworkV6,
            NetworkProbeManager.SelectTcpAddressFamily(
                null,
                IPAddress.Parse("2001:db8::10"),
                AddressFamilyKind.IPv4));
    }

    [Fact]
    public void DynamicTaskXml_UsesAbsoluteWindowsPowerShellPath()
    {
        var route = new RouteEntry
        {
            AddressFamily = "IPv4",
            DestinationPrefix = "10.0.0.0/8",
            InterfaceAlias = "Ethernet",
            RouteMetric = "1",
            IsDynamicGateway = true
        };

        XDocument doc = RoutingManager.BuildDynamicTaskXml(route);
        XNamespace ns = doc.Root!.Name.Namespace;
        string command = doc.Descendants(ns + "Command").Single().Value;

        Assert.True(Path.IsPathRooted(command), command);
        Assert.EndsWith(
            @"\System32\WindowsPowerShell\v1.0\powershell.exe",
            command,
            StringComparison.OrdinalIgnoreCase);
    }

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
