using System.Security.Principal;
using System.Text;
using System.Text.Json;
using WinNetManager.Models;
using WinNetManager.Services;
using Xunit;

namespace WinNetManager.Tests;

public class DynamicRouteTests
{
    [Fact]
    public void ValidateRoute_DynamicIpv4_AllowsEmptyNextHop()
    {
        var route = new RouteEntry
        {
            AddressFamily = "IPv4",
            DestinationPrefix = "10.0.0.0/7",
            InterfaceAlias = "以太网 2",
            RouteMetric = "25",
            NextHop = "",
            IsDynamicGateway = true
        };

        Assert.True(RoutingManager.ValidateRoute(route, out string error), error);
        Assert.Equal("", route.NextHop);
    }

    [Fact]
    public void ValidateRoute_DynamicIpv6_IsRejected()
    {
        var route = new RouteEntry
        {
            AddressFamily = "IPv6",
            DestinationPrefix = "2001:db8::/48",
            InterfaceAlias = "以太网 2",
            RouteMetric = "25",
            NextHop = "",
            IsDynamicGateway = true
        };

        Assert.False(RoutingManager.ValidateRoute(route, out string error));
        Assert.Contains("仅支持 IPv4", error, StringComparison.Ordinal);
    }

    [Fact]
    public void DynamicTaskName_IsDeterministicSafeAndChangesWithBusinessKey()
    {
        var route = DynamicRoute("以太网 2", "10.0.0.0/7");
        string first = route.DynamicTriggerTaskName;

        Assert.Equal(first, route.DynamicTriggerTaskName);
        Assert.StartsWith("WinNetManager_DynamicRoute_", first, StringComparison.Ordinal);
        Assert.DoesNotContain(" ", first, StringComparison.Ordinal);
        Assert.DoesNotContain("/", first, StringComparison.Ordinal);
        Assert.DoesNotContain("\\", first, StringComparison.Ordinal);

        route.DestinationPrefix = "10.0.0.0/8";
        Assert.NotEqual(first, route.DynamicTriggerTaskName);
    }

    [Fact]
    public void DynamicTaskXml_UsesSystemHighestAndNetworkEventTriggers()
    {
        var route = DynamicRoute("以太网 2", "10.0.0.0/7");
        var doc = RoutingManager.BuildDynamicTaskXml(route);
        string xml = doc.ToString();

        Assert.Contains("S-1-5-18", xml, StringComparison.Ordinal);
        Assert.DoesNotContain("<LogonType>ServiceAccount</LogonType>", xml, StringComparison.Ordinal);
        Assert.Contains("HighestAvailable", xml, StringComparison.Ordinal);
        Assert.Contains("Microsoft-Windows-Dhcp-Client/Operational", xml, StringComparison.Ordinal);
        Assert.Contains("EventID=50036 or EventID=50047", xml, StringComparison.Ordinal);
        Assert.Contains("Microsoft-Windows-NetworkProfile/Operational", xml, StringComparison.Ordinal);
        Assert.Contains("EventID=10000", xml, StringComparison.Ordinal);
        Assert.Contains("EncodedCommand", xml, StringComparison.Ordinal);
        Assert.DoesNotContain("10.0.0.0/7", xml, StringComparison.Ordinal);
    }

    [Fact]
    public void DynamicSyncScript_EscapesSingleQuoteInInterfaceAlias()
    {
        var route = DynamicRoute("O'Brien LAN", "10.0.0.0/7");
        string script = RoutingManager.BuildDynamicSyncScript(route, 3);

        Assert.Contains("$alias='O''Brien LAN'", script, StringComparison.Ordinal);
        Assert.Contains("$prefix='10.0.0.0/7'", script, StringComparison.Ordinal);
        Assert.Contains("Get-NetRoute -PolicyStore PersistentStore", script, StringComparison.Ordinal);
        Assert.Contains("New-NetRoute -AddressFamily IPv4", script, StringComparison.Ordinal);
        Assert.DoesNotContain("New-NetRoute -PolicyStore PersistentStore", script, StringComparison.Ordinal);
        Assert.Contains("NO_GATEWAY", script, StringComparison.Ordinal);
        Assert.Contains("SYNCED|", script, StringComparison.Ordinal);
    }

    [Fact]
    public void DynamicTaskXml_CanBeRegisteredAndDeleted_OnElevatedWindowsRunner()
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            return; // Local non-elevated test runs still validate the pure XML tests above.

        string unique = Guid.NewGuid().ToString("N")[..10];
        var route = DynamicRoute($"__WNM_CI_NO_SUCH_IF_{unique}__", "198.18.0.0/15");
        var doc = RoutingManager.BuildDynamicTaskXml(route);
        string temp = Path.Combine(Path.GetTempPath(), $"wnm-task-{unique}.xml");

        try
        {
            using (var writer = new StreamWriter(temp, false, Encoding.Unicode))
                doc.Save(writer);

            string createOutput = ProcessRunner.RunNative(
                "schtasks.exe",
                $"/Create /TN \"{route.DynamicTriggerTaskName}\" /XML \"{temp}\" /RU SYSTEM /F",
                out string createError,
                out int createCode,
                20000);

            Assert.True(
                createCode == 0,
                $"schtasks /Create failed ({createCode})\nSTDOUT:\n{createOutput}\nSTDERR:\n{createError}");

            _ = ProcessRunner.RunNative(
                "schtasks.exe",
                $"/Query /TN \"{route.DynamicTriggerTaskName}\"",
                out string queryError,
                out int queryCode,
                10000);

            Assert.True(queryCode == 0, queryError);

            // Also verify the production discovery path can parse schtasks /Query /XML
            // and reconstruct the route definition from the task description.
            var discovered = new RoutingManager().GetPersistentRoutes();
            Assert.Contains(discovered, r =>
                r.IsDynamicGateway &&
                r.InterfaceAlias == route.InterfaceAlias &&
                r.DestinationPrefix == route.DestinationPrefix &&
                r.DynamicTaskStatus.Contains("已注册", StringComparison.Ordinal));
        }
        finally
        {
            _ = ProcessRunner.RunNative(
                "schtasks.exe",
                $"/Delete /TN \"{route.DynamicTriggerTaskName}\" /F",
                out _,
                out _,
                10000);
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
        }
    }

    [Fact]
    public void ConfigRoundTrip_PreservesDynamicGatewayFlag()
    {
        var route = DynamicRoute("以太网 2", "10.0.0.0/7");
        route.NextHop = "13.8.16.1";

        var configs = ConfigExportService.ToRouteConfigs(new List<RouteEntry> { route });
        Assert.Single(configs);
        Assert.True(configs[0].IsDynamicGateway);

        var restored = ConfigExportService.ToRouteEntries(configs);
        Assert.Single(restored);
        Assert.True(restored[0].IsDynamicGateway);
        Assert.Equal("DynamicTask", restored[0].Store);
        Assert.Equal("13.8.16.1", restored[0].NextHop);

        Assert.Equal(2, new WinNetConfig().Version);
    }

    [Fact]
    public void GetPersistentRoutes_BatchedJson_SelectsLowestMetricGatewayAndNextHopAndPreservesFields()
    {
        var mergedDynamic = DynamicRoute("以太网 2", "10.0.0.0/8");
        mergedDynamic.RouteMetric = "15";

        var taskOnlyDisabled = DynamicRoute("Wi-Fi", "172.16.0.0/12");
        taskOnlyDisabled.RouteMetric = "30";

        string payload = JsonSerializer.Serialize(new
        {
            PolicyStoreInvalid = false,
            DynamicTasksQuerySucceeded = true,
            PersistentRoutes = new object[]
            {
                new
                {
                    AddressFamily = 2,
                    DestinationPrefix = "10.0.0.0/8",
                    NextHop = "192.168.10.1",
                    InterfaceAlias = "以太网 2",
                    InterfaceIndex = 12,
                    RouteMetric = 50
                },
                new
                {
                    AddressFamily = 23,
                    DestinationPrefix = "2001:db8::/32",
                    NextHop = "fe80::1",
                    InterfaceAlias = "以太网 2",
                    InterfaceIndex = 12,
                    RouteMetric = 25
                }
            },
            ActiveIpv4Routes = new object[]
            {
                new { InterfaceAlias = "以太网 2", DestinationPrefix = "0.0.0.0/0", NextHop = "0.0.0.0", RouteMetric = 1 },
                new { InterfaceAlias = "以太网 2", DestinationPrefix = "0.0.0.0/0", NextHop = "", RouteMetric = 1 },
                new { InterfaceAlias = "以太网 2", DestinationPrefix = "0.0.0.0/0", NextHop = "192.168.10.254", RouteMetric = 35 },
                new { InterfaceAlias = "以太网 2", DestinationPrefix = "0.0.0.0/0", NextHop = "192.168.10.1", RouteMetric = 10 },
                new { InterfaceAlias = "wi-fi", DestinationPrefix = "0.0.0.0/0", NextHop = "10.20.0.254", RouteMetric = 40 },
                new { InterfaceAlias = "WI-FI", DestinationPrefix = "0.0.0.0/0", NextHop = "10.20.0.1", RouteMetric = 5 },
                new { InterfaceAlias = "wi-fi", DestinationPrefix = "172.16.0.0/12", NextHop = "10.20.0.99", RouteMetric = 50 },
                new { InterfaceAlias = "Wi-Fi", DestinationPrefix = "172.16.0.0/12", NextHop = "10.20.0.1", RouteMetric = 12 }
            },
            DynamicTasks = new object[]
            {
                new
                {
                    TaskName = mergedDynamic.DynamicTriggerTaskName,
                    TaskPath = "\\",
                    Description = EncodeDynamicDescription(mergedDynamic),
                    Enabled = true
                },
                new
                {
                    TaskName = taskOnlyDisabled.DynamicTriggerTaskName,
                    TaskPath = "\\",
                    Description = EncodeDynamicDescription(taskOnlyDisabled),
                    Enabled = false
                }
            }
        });

        int psCalls = 0;
        int nativeCalls = 0;
        var manager = new RoutingManager(
            (string _, out string err, out int code, int _) =>
            {
                psCalls++;
                err = "";
                code = 0;
                return payload;
            },
            (string _, string _, out string err, out int code, int _) =>
            {
                nativeCalls++;
                err = "";
                code = 0;
                return "";
            });

        var routes = manager.GetPersistentRoutes();

        Assert.Equal(1, psCalls);
        Assert.Equal(0, nativeCalls);
        Assert.Equal(3, routes.Count);

        var merged = Assert.Single(routes, r => r.DestinationPrefix == "10.0.0.0/8");
        Assert.Equal("IPv4", merged.AddressFamily);
        Assert.True(merged.IsDynamicGateway);
        Assert.Equal("DynamicTask+PersistentStore", merged.Store);
        Assert.Equal("192.168.10.1", merged.DynamicCurrentGateway);
        Assert.Equal("192.168.10.1", merged.NextHop);
        Assert.Equal("15", merged.RouteMetric);
        Assert.Equal("已注册/启用", merged.DynamicTaskStatus);

        var taskOnly = Assert.Single(routes, r => r.DestinationPrefix == "172.16.0.0/12");
        Assert.Equal("IPv4", taskOnly.AddressFamily);
        Assert.True(taskOnly.IsDynamicGateway);
        Assert.Equal("DynamicTask", taskOnly.Store);
        Assert.Equal("10.20.0.1", taskOnly.DynamicCurrentGateway);
        Assert.Equal("10.20.0.1", taskOnly.NextHop);
        Assert.Equal("30", taskOnly.RouteMetric);
        Assert.Equal("已注册/禁用", taskOnly.DynamicTaskStatus);

        var v6 = Assert.Single(routes, r => r.AddressFamily == "IPv6");
        Assert.Equal("PersistentStore", v6.Store);
        Assert.False(v6.IsDynamicGateway);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(5)]
    [InlineData(10)]
    public void GetPersistentRoutes_UsesConstantSingleSubprocessAcrossDynamicRouteCounts(int dynamicRouteCount)
    {
        var activeRoutes = new List<object>();
        var dynamicTasks = new List<object>();
        for (int i = 0; i < dynamicRouteCount; i++)
        {
            string alias = $"Ethernet {i + 1}";
            string prefix = $"10.{i}.0.0/16";
            string gw = $"192.168.{i + 1}.1";
            var route = DynamicRoute(alias, prefix);
            dynamicTasks.Add(new
            {
                TaskName = route.DynamicTriggerTaskName,
                TaskPath = "\\",
                Description = EncodeDynamicDescription(route),
                Enabled = true
            });
            activeRoutes.Add(new { InterfaceAlias = alias, DestinationPrefix = "0.0.0.0/0", NextHop = gw, RouteMetric = 10 });
            activeRoutes.Add(new { InterfaceAlias = alias, DestinationPrefix = prefix, NextHop = gw, RouteMetric = 25 });
        }

        string payload = JsonSerializer.Serialize(new
        {
            PolicyStoreInvalid = false,
            DynamicTasksQuerySucceeded = true,
            PersistentRoutes = Array.Empty<object>(),
            ActiveIpv4Routes = activeRoutes,
            DynamicTasks = dynamicTasks
        });

        int psCalls = 0;
        int nativeCalls = 0;
        var manager = new RoutingManager(
            (string _, out string err, out int code, int _) =>
            {
                psCalls++;
                err = "";
                code = 0;
                return payload;
            },
            (string _, string _, out string err, out int code, int _) =>
            {
                nativeCalls++;
                err = "";
                code = 0;
                return "";
            });

        var routes = manager.GetPersistentRoutes();

        Assert.Equal(1, psCalls);
        Assert.Equal(0, nativeCalls);
        Assert.Equal(dynamicRouteCount, routes.Count);
        for (int i = 0; i < dynamicRouteCount; i++)
        {
            string gw = $"192.168.{i + 1}.1";
            Assert.Contains(routes, r =>
                r.IsDynamicGateway &&
                r.InterfaceAlias == $"Ethernet {i + 1}" &&
                r.DestinationPrefix == $"10.{i}.0.0/16" &&
                r.DynamicCurrentGateway == gw &&
                r.NextHop == gw &&
                r.DynamicTaskStatus == "已注册/启用");
        }
    }

    [Theory]
    [InlineData("IPv5")]
    [InlineData("IPv4 IPv6")]
    public void UnknownAddressFamilyIsRejectedBeforeRunningAnyProcess(string family)
    {
        var manager = new RoutingManager(
            (string _, out string err, out int code, int _) => throw new InvalidOperationException("unexpected shell"),
            (string _, string _, out string err, out int code, int _) => throw new InvalidOperationException("unexpected process"));

        Assert.Throws<ArgumentException>(() => manager.GetPersistentRoutes(family));
        Assert.Throws<ArgumentException>(() => RoutingManager.BuildPersistentRoutesQueryScript(family));
    }

    [Theory]
    [InlineData(null, "IPv4", true)]
    [InlineData(" ipv4 ", "IPv4", true)]
    [InlineData(" ipV6 ", "IPv6", false)]
    public void BatchedScriptRunsWithOnlySyntheticCmdlets(string? family, string expectedFamily, bool expectTask)
    {
        if (!OperatingSystem.IsWindows()) return;
        // Shadow both native cmdlets: this test reads and changes no OS routes or scheduled tasks.
        const string fakes = @"
function Get-NetRoute {
    [CmdletBinding()] param([string]$AddressFamily = 'IPv4', [string]$PolicyStore)
    [pscustomobject]@{ AddressFamily=$AddressFamily; DestinationPrefix='test'; NextHop='127.0.0.1'; InterfaceAlias='test'; InterfaceIndex=1; RouteMetric=2 }
}
function Get-ScheduledTask {
    [CmdletBinding()] param([string]$TaskName)
    [pscustomobject]@{ TaskName='fixture'; TaskPath='/'; Description='fixture'; Settings=@{Enabled=$false} }
}
";
        string output = ProcessRunner.RunPowerShell(fakes + RoutingManager.BuildPersistentRoutesQueryScript(family), out string error, out int exitCode, 20000);
        Assert.True(exitCode == 0, error);
        Assert.True(RoutingManager.TryParseBatchedPersistentRoutesJson(output, out var snapshot), output);
        Assert.Equal(expectedFamily, Assert.Single(snapshot.PersistentRoutes).AddressFamily);
        Assert.True(snapshot.DynamicTasksQuerySucceeded);
        Assert.Equal(expectTask ? 1 : 0, snapshot.ActiveIpv4Routes.Count);
        if (expectTask)
            Assert.False(Assert.Single(snapshot.DynamicTasks).Enabled);
        else
            Assert.Empty(snapshot.DynamicTasks);
    }

    [Fact]
    public void GetPersistentRoutes_Ipv6_SkipsDynamicTasksAndActiveIpv4Queries()
    {
        string capturedScript = "";
        int psCalls = 0;
        int nativeCalls = 0;

        string payload = JsonSerializer.Serialize(new
        {
            PolicyStoreInvalid = false,
            DynamicTasksQuerySucceeded = true,
            PersistentRoutes = new object[]
            {
                new
                {
                    AddressFamily = "IPv6",
                    DestinationPrefix = "::/0",
                    NextHop = "fe80::1",
                    InterfaceAlias = "Ethernet",
                    InterfaceIndex = "4",
                    RouteMetric = "500"
                }
            },
            ActiveIpv4Routes = Array.Empty<object>(),
            DynamicTasks = Array.Empty<object>()
        });

        var manager = new RoutingManager(
            (string script, out string err, out int code, int _) =>
            {
                psCalls++;
                capturedScript = script;
                err = "";
                code = 0;
                return payload;
            },
            (string _, string _, out string err, out int code, int _) =>
            {
                nativeCalls++;
                err = "";
                code = 0;
                return "";
            });

        var routes = manager.GetPersistentRoutes("  ipv6  ");

        Assert.Equal(1, psCalls);
        Assert.Equal(0, nativeCalls);
        Assert.Contains("-AddressFamily IPv6", capturedScript, StringComparison.Ordinal);
        Assert.DoesNotContain("ActiveStore", capturedScript, StringComparison.Ordinal);
        Assert.DoesNotContain("Get-ScheduledTask", capturedScript, StringComparison.Ordinal);
        var only = Assert.Single(routes);
        Assert.Equal("IPv6", only.AddressFamily);
        Assert.Equal("::/0", only.DestinationPrefix);
    }

    [Fact]
    public void GetPersistentRoutes_WhenGetScheduledTaskUnavailable_FallsBackToSchtasksAndReusesActiveSnapshot()
    {
        var route = DynamicRoute("Ethernet", "10.50.0.0/16");
        string taskXml = RoutingManager.BuildDynamicTaskXml(route).ToString();

        string payload = JsonSerializer.Serialize(new
        {
            PolicyStoreInvalid = false,
            DynamicTasksQuerySucceeded = false,
            PersistentRoutes = Array.Empty<object>(),
            ActiveIpv4Routes = new object[]
            {
                new { InterfaceAlias = "Ethernet", DestinationPrefix = "0.0.0.0/0", NextHop = "192.168.50.1", RouteMetric = 5 },
                new { InterfaceAlias = "Ethernet", DestinationPrefix = "10.50.0.0/16", NextHop = "192.168.50.1", RouteMetric = 25 }
            },
            DynamicTasks = Array.Empty<object>()
        });

        int psCalls = 0;
        int schtasksCalls = 0;
        var manager = new RoutingManager(
            (string _, out string err, out int code, int _) =>
            {
                psCalls++;
                err = "";
                code = 0;
                return payload;
            },
            (string fileName, string arguments, out string err, out int code, int _) =>
            {
                schtasksCalls++;
                err = "";
                code = 0;
                if (arguments.Contains("/FO CSV", StringComparison.Ordinal))
                    return $"\"\\{route.DynamicTriggerTaskName}\",\"N/A\",\"Ready\"";
                return taskXml;
            });

        var routes = manager.GetPersistentRoutes();

        Assert.Equal(1, psCalls);
        Assert.Equal(2, schtasksCalls);
        var discovered = Assert.Single(routes);
        Assert.True(discovered.IsDynamicGateway);
        Assert.Equal("192.168.50.1", discovered.DynamicCurrentGateway);
        Assert.Equal("192.168.50.1", discovered.NextHop);
        Assert.Equal("已注册/启用", discovered.DynamicTaskStatus);
    }

    [Fact]
    public void SourceReturnService_GetExistingDefaults_ReusesProvidedPersistentRoutesWithoutSecondQuery()
    {
        string payload = JsonSerializer.Serialize(new
        {
            PolicyStoreInvalid = false,
            DynamicTasksQuerySucceeded = true,
            PersistentRoutes = new object[]
            {
                new
                {
                    AddressFamily = "IPv4",
                    DestinationPrefix = "0.0.0.0/0",
                    NextHop = "192.168.189.1",
                    InterfaceAlias = "2.5G",
                    InterfaceIndex = "7",
                    RouteMetric = "500"
                },
                new
                {
                    AddressFamily = "IPv4",
                    DestinationPrefix = "10.0.0.0/8",
                    NextHop = "192.168.189.1",
                    InterfaceAlias = "2.5G",
                    InterfaceIndex = "7",
                    RouteMetric = "20"
                }
            },
            ActiveIpv4Routes = Array.Empty<object>(),
            DynamicTasks = Array.Empty<object>()
        });

        int psCalls = 0;
        var routing = new RoutingManager(
            (string _, out string err, out int code, int _) =>
            {
                psCalls++;
                err = "";
                code = 0;
                return payload;
            });

        var service = new SourceReturnService(
            routing,
            getGatewayMetrics: () => new List<GatewayMetricInfo>(),
            getAdapters: () => new List<NetworkAdapterInfo>());

        var persistent = service.GetPersistentRoutes();
        var defaults = service.GetExistingDefaults(persistent);

        Assert.Equal(1, psCalls);
        Assert.Equal(2, persistent.Count);
        var def = Assert.Single(defaults);
        Assert.Equal("0.0.0.0/0", def.DestinationPrefix);
        Assert.Equal("192.168.189.1", def.NextHop);
        Assert.Equal("2.5G", def.InterfaceAlias);
    }

    private static string EncodeDynamicDescription(RouteEntry route)
    {
        var metadata = new DynamicRouteTaskMetadata
        {
            Version = 1,
            AddressFamily = route.AddressFamily,
            DestinationPrefix = route.DestinationPrefix,
            InterfaceAlias = route.InterfaceAlias,
            RouteMetric = route.RouteMetric
        };
        string json = JsonSerializer.Serialize(metadata);
        return "WinNetManager.DynamicRoute.v1:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(json));
    }

    private static RouteEntry DynamicRoute(string alias, string prefix) =>
        new()
        {
            AddressFamily = "IPv4",
            DestinationPrefix = prefix,
            InterfaceAlias = alias,
            RouteMetric = "25",
            IsDynamicGateway = true
        };
}
