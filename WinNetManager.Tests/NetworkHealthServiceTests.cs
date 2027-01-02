using System.Text.Json;
using WinNetManager.Services;
using Xunit;

namespace WinNetManager.Tests;

public class NetworkHealthServiceTests
{
    [Fact]
    public void GetSnapshot_CallsPowerShellOnce_AndProducesExpectedItemsSortedByRisk()
    {
        string payload = JsonSerializer.Serialize(new
        {
            Services = new object[]
            {
                new { Name = "Dnscache", Status = "Stopped" },
                new { Name = "Dhcp", Status = "Running" },
                new { Name = "iphlpsvc", Status = "Running" },
                new { Name = "WfpLwf", Status = "Running" },
                new { Name = "WireGuard", Status = "Stopped" }
            },
            LoadedDrivers = new[] { "WinDivert", "ProxifierDrv" },
            Adapters = new[] { "Ethernet", "WireGuard Tunnel", "Custom TAP Adapter" },
            VpnConnections = new object[]
            {
                new { Name = "CorpVPN", SplitTunneling = "True", ConnectionStatus = "Connected" },
                new { Name = "BackupVPN", SplitTunneling = "False", ConnectionStatus = "Disconnected" }
            },
            FirewallProfiles = new object[]
            {
                new { Name = "Domain", Enabled = "True" },
                new { Name = "Private", Enabled = "False" },
                new { Name = "Public", Enabled = "True" }
            },
            NrptRuleCount = 3
        });

        int psCalls = 0;
        string capturedScript = "";
        int capturedTimeout = 0;

        var items = NetworkHealthService.GetSnapshot((string script, out string err, out int code, int timeoutMs) =>
        {
            psCalls++;
            capturedScript = script;
            capturedTimeout = timeoutMs;
            err = "";
            code = 0;
            return payload;
        });

        Assert.Equal(1, psCalls);
        Assert.Equal(NetworkHealthService.FullSnapshotTimeoutMs, capturedTimeout);
        Assert.Contains("ConvertTo-Json -Depth 4 -Compress", capturedScript, StringComparison.Ordinal);
        Assert.Contains("Get-Service", capturedScript, StringComparison.Ordinal);
        Assert.Contains("Win32_SystemDriver", capturedScript, StringComparison.Ordinal);
        Assert.Contains("Get-NetAdapter", capturedScript, StringComparison.Ordinal);
        Assert.Contains("Get-VpnConnection", capturedScript, StringComparison.Ordinal);
        Assert.Contains("Get-NetFirewallProfile", capturedScript, StringComparison.Ordinal);
        Assert.Contains("Get-DnsClientNrptRule", capturedScript, StringComparison.Ordinal);
        Assert.Contains("@($services)", capturedScript, StringComparison.Ordinal);
        Assert.Contains("LoadedDrivers = $drivers", capturedScript, StringComparison.Ordinal);
        Assert.Contains("@($adapters)", capturedScript, StringComparison.Ordinal);
        Assert.Contains("@($vpns)", capturedScript, StringComparison.Ordinal);
        Assert.Contains("@($firewalls)", capturedScript, StringComparison.Ordinal);

        // Verify PowerShell-backed items
        var winDivert = Assert.Single(items, i => i.Category == "网络过滤驱动" && i.Name == "WinDivert");
        Assert.Equal("Danger", winDivert.Risk);
        Assert.Equal("运行中(驱动已加载)", winDivert.Status);

        var corpVpn = Assert.Single(items, i => i.Category == "VPN" && i.Name == "CorpVPN");
        Assert.Equal("Warn", corpVpn.Risk);
        Assert.Equal("已连接", corpVpn.Status);
        Assert.Equal("SplitTunneling=True", corpVpn.Detail);

        var backupVpn = Assert.Single(items, i => i.Category == "VPN" && i.Name == "BackupVPN");
        Assert.Equal("Info", backupVpn.Risk);
        Assert.Equal("已配置(未连接)", backupVpn.Status);
        Assert.Equal("SplitTunneling=False", backupVpn.Detail);

        var firewall = Assert.Single(items, i => i.Category == "防火墙" && i.Name == "Windows Defender 防火墙");
        Assert.Equal("Warn", firewall.Risk);
        Assert.Equal("部分配置文件已关闭", firewall.Status);
        Assert.Equal("Domain(开)、Private(关)、Public(开)", firewall.Detail);

        var dnsClient = Assert.Single(items, i => i.Category == "系统服务" && i.Name == "DNS Client");
        Assert.Equal("Warn", dnsClient.Risk);
        Assert.Equal("已停止", dnsClient.Status);

        var dhcp = Assert.Single(items, i => i.Category == "系统服务" && i.Name == "DHCP Client");
        Assert.Equal("None", dhcp.Risk);
        Assert.Equal("运行中", dhcp.Status);

        var nrpt = Assert.Single(items, i => i.Category == "DNS" && i.Name == "NRPT 规则");
        Assert.Equal("Info", nrpt.Risk);
        Assert.Equal("3 条", nrpt.Status);

        var wireGuard = Assert.Single(items, i => i.Category == "虚拟网卡/TUN" && i.Name == "WireGuard");
        Assert.Equal("None", wireGuard.Risk);
        Assert.Equal("已安装(未运行)", wireGuard.Status);

        var customTap = Assert.Single(items, i => i.Category == "虚拟网卡/TUN" && i.Name == "Custom TAP Adapter");
        Assert.Equal("Info", customTap.Risk);

        var wfp = Assert.Single(items, i => i.Category == "WFP/NDIS 过滤" && i.Name == "WfpLwf");
        Assert.Equal("Info", wfp.Risk);
        Assert.Equal("运行中", wfp.Status);

        var proxifier = Assert.Single(items, i => i.Category == "网络接管软件" && i.Name == "Proxifier");
        Assert.Equal("Warn", proxifier.Risk);

        // Verify overall risk ordering: Danger (0) <= Warn (1) <= Info (2) <= None (3)
        var order = new Dictionary<string, int> { ["Danger"] = 0, ["Warn"] = 1, ["Info"] = 2, ["None"] = 3 };
        for (int i = 1; i < items.Count; i++)
        {
            int prev = order[items[i - 1].Risk];
            int curr = order[items[i].Risk];
            Assert.True(prev <= curr, $"Item {items[i - 1].Name} ({items[i - 1].Risk}) should not appear before {items[i].Name} ({items[i].Risk})");
        }
    }

    [Fact]
    public void GetDnsFailureSnapshot_CallsPowerShellOnce_WithCompactScript()
    {
        string payload = JsonSerializer.Serialize(new
        {
            Services = new object[]
            {
                new { Name = "Dnscache", Status = "Stopped" }
            },
            LoadedDrivers = new[] { "ProxifierDrv" },
            NrptRuleCount = 2
        });

        int psCalls = 0;
        string capturedScript = "";
        int capturedTimeout = 0;

        var items = NetworkHealthService.GetDnsFailureSnapshot("example.com",
            (string script, out string err, out int code, int timeoutMs) =>
            {
                psCalls++;
                capturedScript = script;
                capturedTimeout = timeoutMs;
                err = "";
                code = 0;
                return payload;
            }, (_, _) => { });

        Assert.Equal(1, psCalls);
        Assert.Equal(NetworkHealthService.DnsFailureSnapshotTimeoutMs, capturedTimeout);
        Assert.Contains("ConvertTo-Json -Depth 4 -Compress", capturedScript, StringComparison.Ordinal);
        Assert.Contains("Get-Service", capturedScript, StringComparison.Ordinal);
        Assert.Contains("Win32_SystemDriver", capturedScript, StringComparison.Ordinal);
        Assert.Contains("Get-DnsClientNrptRule", capturedScript, StringComparison.Ordinal);
        Assert.DoesNotContain("Get-NetAdapter", capturedScript, StringComparison.Ordinal);
        Assert.DoesNotContain("Get-VpnConnection", capturedScript, StringComparison.Ordinal);
        Assert.DoesNotContain("Get-NetFirewallProfile", capturedScript, StringComparison.Ordinal);

        var proxifier = Assert.Single(items, i => i.Category == "网络接管软件" && i.Name == "Proxifier");
        Assert.Equal("Danger", proxifier.Risk);

        var dnsClient = Assert.Single(items, i => i.Category == "系统服务" && i.Name == "DNS Client");
        Assert.Equal("Warn", dnsClient.Risk);
        Assert.Equal("已停止", dnsClient.Status);

        var nrpt = Assert.Single(items, i => i.Category == "DNS" && i.Name == "NRPT 规则");
        Assert.Equal("Info", nrpt.Risk);
        Assert.Equal("2 条", nrpt.Status);
    }

    [Fact]
    public void ParseSnapshotQueryJson_SingleUnrolledItems_ParsesAccurately()
    {
        // PowerShell 5.1 can emit unrolled single objects/strings instead of 1-element arrays.
        const string json = """
        {
          "Services": { "Name": "Dnscache", "Status": "Running" },
          "LoadedDrivers": "WinDivert",
          "Adapters": "Ethernet",
          "VpnConnections": { "Name": "OfficeVPN", "SplitTunneling": true, "ConnectionStatus": "Connected" },
          "FirewallProfiles": { "Name": "Public", "Enabled": "True" },
          "NrptRuleCount": 1
        }
        """;

        var ctx = NetworkHealthService.ParseSnapshotQueryJson(json);

        Assert.True(ctx.ServiceExists("dnscache"));
        Assert.True(ctx.ServiceRunning("Dnscache"));
        Assert.True(ctx.IsDriverLoaded("windivert"));
        Assert.Equal(new[] { "Ethernet" }, ctx.AdapterNames);
        var vpn = Assert.Single(ctx.VpnConnections);
        Assert.Equal("OfficeVPN", vpn.Name);
        Assert.Equal("True", vpn.SplitTunneling);
        Assert.Equal("Connected", vpn.ConnectionStatus);
        var fw = Assert.Single(ctx.FirewallProfiles);
        Assert.Equal("Public", fw.Name);
        Assert.True(fw.Enabled);
        Assert.Equal(1, ctx.NrptRuleCount);
    }

    [Fact]
    public void ParseSnapshotQueryJson_EmptyPayload_ReturnsEmptyCollections()
    {
        const string json = """
        {
          "Services": [],
          "LoadedDrivers": [],
          "Adapters": [],
          "VpnConnections": [],
          "FirewallProfiles": [],
          "NrptRuleCount": 0
        }
        """;

        var ctx = NetworkHealthService.ParseSnapshotQueryJson(json);

        Assert.Empty(ctx.Services);
        Assert.Empty(ctx.LoadedDrivers);
        Assert.Empty(ctx.AdapterNames);
        Assert.Empty(ctx.VpnConnections);
        Assert.Empty(ctx.FirewallProfiles);
        Assert.Equal(0, ctx.NrptRuleCount);
    }

    [Fact]
    public void ParseSnapshotQueryJson_PartialFailurePayload_PreservesAvailableData()
    {
        // Simulates Get-VpnConnection and Get-NetFirewallProfile failing or returning null,
        // while Services and NrptRuleCount succeeded.
        const string json = """
        {
          "Services": [
            { "Name": "Dhcp", "Status": "Running" }
          ],
          "LoadedDrivers": null,
          "VpnConnections": null,
          "NrptRuleCount": "4"
        }
        """;

        var ctx = NetworkHealthService.ParseSnapshotQueryJson(json);

        Assert.True(ctx.ServiceRunning("Dhcp"));
        Assert.Empty(ctx.LoadedDrivers);
        Assert.Empty(ctx.AdapterNames);
        Assert.Empty(ctx.VpnConnections);
        Assert.Empty(ctx.FirewallProfiles);
        Assert.Equal(4, ctx.NrptRuleCount);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Get-Service : Access is denied")]
    [InlineData("{invalid json")]
    [InlineData("[]")]
    public void ParseSnapshotQueryJson_InvalidOrEmptyOutput_ReturnsEmptyContextWithoutThrowing(string? output)
    {
        var ctx = NetworkHealthService.ParseSnapshotQueryJson(output);

        Assert.Empty(ctx.Services);
        Assert.Empty(ctx.LoadedDrivers);
        Assert.Empty(ctx.AdapterNames);
        Assert.Empty(ctx.VpnConnections);
        Assert.Empty(ctx.FirewallProfiles);
        Assert.Equal(0, ctx.NrptRuleCount);
    }

    [Fact]
    public void GetSnapshot_RunnerThrowsOrReturnsEmpty_DoesNotThrow()
    {
        var itemsOnThrow = NetworkHealthService.GetSnapshot((string _, out string err, out int code, int _) =>
        {
            err = "timeout";
            code = -1;
            throw new InvalidOperationException("Simulated PowerShell failure");
        });

        Assert.NotNull(itemsOnThrow);

        var itemsOnEmpty = NetworkHealthService.GetSnapshot((string _, out string err, out int code, int _) =>
        {
            err = "";
            code = 0;
            return "";
        });

        Assert.NotNull(itemsOnEmpty);
    }

    [Theory]
    [InlineData(-2, """{"LoadedDrivers":["WinDivert"]}""")]
    [InlineData(0, "{bad json")]
    [InlineData(0, """{"Services":[{"Name":"WinDivert","Status":"Stopped"}],"LoadedDrivers":null}""")]
    public void GetSnapshot_IncompleteDriverInventory_DoesNotRecommendRemoval(int exitCode, string payload)
    {
        var items = NetworkHealthService.GetSnapshot((string _, out string err, out int code, int _) =>
        {
            err = "";
            code = exitCode;
            return payload;
        });

        Assert.Contains(items, i => i.Category == "诊断状态" && i.Risk == "Warn");
        Assert.DoesNotContain(items, i => i.Name == "WinDivert");
    }

    [Fact]
    public void ParseSnapshotQueryJson_EmptySuccessfulInventoryIsNotAFailure()
    {
        Assert.True(NetworkHealthService.ParseSnapshotQueryJson("""{"LoadedDrivers":[]}""").DriverInventoryAvailable);
        Assert.False(NetworkHealthService.ParseSnapshotQueryJson("{}").DriverInventoryAvailable);
    }

    [Fact]
    public async Task GetSnapshot_ConcurrentCalls_AreIsolatedPerSnapshot()
    {
        string payloadA = JsonSerializer.Serialize(new
        {
            Services = new object[]
            {
                new { Name = "Dnscache", Status = "Stopped" },
                new { Name = "WfpLwf", Status = "Running" }
            },
            LoadedDrivers = new[] { "WinDivert" },
            Adapters = new[] { "Alpha TUN" },
            VpnConnections = new object[]
            {
                new { Name = "VPN-A", SplitTunneling = "True", ConnectionStatus = "Connected" }
            },
            FirewallProfiles = new object[]
            {
                new { Name = "Public", Enabled = "False" }
            },
            NrptRuleCount = 5
        });

        string payloadB = JsonSerializer.Serialize(new
        {
            Services = new object[]
            {
                new { Name = "Dnscache", Status = "Running" }
            },
            LoadedDrivers = Array.Empty<string>(),
            Adapters = Array.Empty<string>(),
            VpnConnections = Array.Empty<object>(),
            FirewallProfiles = new object[]
            {
                new { Name = "Public", Enabled = "True" }
            },
            NrptRuleCount = 0
        });

        using var barrier = new Barrier(2);

        var taskA = Task.Run(() => NetworkHealthService.GetSnapshot((string _, out string err, out int code, int _) =>
        {
            barrier.SignalAndWait(TimeSpan.FromSeconds(5));
            err = "";
            code = 0;
            return payloadA;
        }));

        var taskB = Task.Run(() => NetworkHealthService.GetSnapshot((string _, out string err, out int code, int _) =>
        {
            barrier.SignalAndWait(TimeSpan.FromSeconds(5));
            err = "";
            code = 0;
            return payloadB;
        }));

        var results = await Task.WhenAll(taskA, taskB);
        var itemsA = results[0];
        var itemsB = results[1];

        // Snapshot A sees WinDivert, VPN-A, stopped Dnscache, 5 NRPT rules, disabled firewall
        Assert.Contains(itemsA, i => i.Category == "网络过滤驱动" && i.Name == "WinDivert" && i.Risk == "Danger");
        Assert.Contains(itemsA, i => i.Category == "VPN" && i.Name == "VPN-A");
        Assert.Contains(itemsA, i => i.Category == "系统服务" && i.Name == "DNS Client" && i.Status == "已停止");
        Assert.Contains(itemsA, i => i.Category == "DNS" && i.Name == "NRPT 规则" && i.Status == "5 条");
        Assert.Contains(itemsA, i => i.Category == "防火墙" && i.Status == "部分配置文件已关闭");

        // Snapshot B must NOT see any of Snapshot A's state
        Assert.DoesNotContain(itemsB, i => i.Category == "网络过滤驱动" && i.Name == "WinDivert");
        Assert.DoesNotContain(itemsB, i => i.Category == "VPN" && i.Name == "VPN-A");
        Assert.Contains(itemsB, i => i.Category == "系统服务" && i.Name == "DNS Client" && i.Status == "运行中");
        Assert.DoesNotContain(itemsB, i => i.Category == "DNS" && i.Name == "NRPT 规则");
        Assert.Contains(itemsB, i => i.Category == "防火墙" && i.Status == "所有配置文件已启用");
    }
}
