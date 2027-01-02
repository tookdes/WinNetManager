using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using WinNetManager.Views;
using Xunit;

namespace WinNetManager.Tests;

public class NetworkDiagTabTests
{
    [Fact]
    public void BuildNetworkSnapshotScript_BatchesTcpAndUdpQueriesIntoSingleScript()
    {
        string script = NetworkDiagTab.BuildNetworkSnapshotScript();

        Assert.Equal(1, CountOccurrences(script, "Get-NetTCPConnection"));
        Assert.Equal(1, CountOccurrences(script, "Get-NetUDPEndpoint"));
        Assert.Contains("-State Listen,Established", script, StringComparison.Ordinal);
        Assert.Contains(NetworkDiagTab.TcpSectionMarker, script, StringComparison.Ordinal);
        Assert.Contains(NetworkDiagTab.UdpSectionMarker, script, StringComparison.Ordinal);
        Assert.Equal(2, CountOccurrences(script, "ConvertTo-Csv -NoTypeInformation"));
    }

    [Fact]
    public void BatchExitStatus_RejectsPartialTimeoutOrFailureAndAllowsEmptySuccess()
    {
        Assert.Throws<TimeoutException>(() => NetworkDiagTab.EnsureSnapshotCompleted(-2, "timeout"));
        Assert.Contains("not started", Assert.Throws<InvalidOperationException>(
            () => NetworkDiagTab.EnsureSnapshotCompleted(-1, "not started")).Message);
        Assert.Contains("7", Assert.Throws<InvalidOperationException>(
            () => NetworkDiagTab.EnsureSnapshotCompleted(7, "")).Message);
        NetworkDiagTab.EnsureSnapshotCompleted(0, "");
    }

    [Fact]
    public void ParseNetworkSnapshot_RoutesListenUdpAndEstablishedAndFormatsProcessNames()
    {
        string output = string.Join("\r\n", new[]
        {
            NetworkDiagTab.TcpSectionMarker,
            "\"LocalAddress\",\"LocalPort\",\"RemoteAddress\",\"RemotePort\",\"State\",\"OwningProcess\"",
            "\"0.0.0.0\",\"443\",\"0.0.0.0\",\"0\",\"Listen\",\"100\"",
            "\"192.168.1.10\",\"51234\",\"93.184.216.34\",\"443\",\"Established\",\"200\"",
            "\"127.0.0.1\",\"50000\",\"127.0.0.1\",\"8080\",\"TimeWait\",\"200\"",
            NetworkDiagTab.UdpSectionMarker,
            "\"LocalAddress\",\"LocalPort\",\"OwningProcess\"",
            "\"0.0.0.0\",\"53\",\"300\"",
            "\"::\",\"443\",\"100\""
        });

        var processNames = new Dictionary<int, string>
        {
            [100] = "nginx",
            [200] = "chrome",
            [300] = "dnscache"
        };

        var (listeners, connections) = NetworkDiagTab.ParseNetworkSnapshot(output, processNames);

        Assert.Equal(3, listeners.Count);

        Assert.Equal("UDP", listeners[0].Protocol);
        Assert.Equal("0.0.0.0", listeners[0].LocalAddress);
        Assert.Equal("53", listeners[0].LocalPort);
        Assert.Equal("dnscache (300)", listeners[0].OwningProcess);

        Assert.Equal("TCP", listeners[1].Protocol);
        Assert.Equal("0.0.0.0", listeners[1].LocalAddress);
        Assert.Equal("443", listeners[1].LocalPort);
        Assert.Equal("nginx (100)", listeners[1].OwningProcess);

        Assert.Equal("UDP", listeners[2].Protocol);
        Assert.Equal("::", listeners[2].LocalAddress);
        Assert.Equal("443", listeners[2].LocalPort);
        Assert.Equal("nginx (100)", listeners[2].OwningProcess);

        Assert.Single(connections);
        Assert.Equal("192.168.1.10", connections[0].LocalAddress);
        Assert.Equal("51234", connections[0].LocalPort);
        Assert.Equal("93.184.216.34", connections[0].RemoteAddress);
        Assert.Equal("443", connections[0].RemotePort);
        Assert.Equal("Established", connections[0].State);
        Assert.Equal("chrome (200)", connections[0].OwningProcess);
    }

    [Fact]
    public void ParseNetworkSnapshot_MissingZeroNegativeOrNonNumericPid_FallsBackToPidFormat()
    {
        string output = string.Join("\r\n", new[]
        {
            NetworkDiagTab.TcpSectionMarker,
            "\"LocalAddress\",\"LocalPort\",\"RemoteAddress\",\"RemotePort\",\"State\",\"OwningProcess\"",
            "\"0.0.0.0\",\"80\",\"0.0.0.0\",\"0\",\"Listen\",\"0\"",
            "\"0.0.0.0\",\"81\",\"0.0.0.0\",\"0\",\"Listen\",\"9999\"",
            "\"10.0.0.2\",\"50001\",\"10.0.0.3\",\"443\",\"Established\",\"-5\"",
            "\"10.0.0.2\",\"50002\",\"10.0.0.3\",\"443\",\"Established\",\"\"",
            NetworkDiagTab.UdpSectionMarker,
            "\"LocalAddress\",\"LocalPort\",\"OwningProcess\"",
            "\"0.0.0.0\",\"5353\",\"abc\""
        });

        var processNames = new Dictionary<int, string>
        {
            [0] = "Idle",
            [1234] = "svchost"
        };

        var (listeners, connections) = NetworkDiagTab.ParseNetworkSnapshot(output, processNames);

        Assert.Equal(3, listeners.Count);
        Assert.Equal("PID 0", listeners[0].OwningProcess);
        Assert.Equal("PID 9999", listeners[1].OwningProcess);
        Assert.Equal("PID abc", listeners[2].OwningProcess);

        Assert.Equal(2, connections.Count);
        Assert.Equal("PID -5", connections[0].OwningProcess);
        Assert.Equal("PID ", connections[1].OwningProcess);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   \r\n  ")]
    [InlineData("===TCP===\r\n===UDP===")]
    [InlineData("===TCP===\r\n\"LocalAddress\",\"LocalPort\",\"RemoteAddress\",\"RemotePort\",\"State\",\"OwningProcess\"\r\n===UDP===\r\n\"LocalAddress\",\"LocalPort\",\"OwningProcess\"")]
    public void ParseNetworkSnapshot_EmptyOutputOrEmptySections_ReturnsEmptyCollections(string output)
    {
        var (listeners, connections) = NetworkDiagTab.ParseNetworkSnapshot(output, new Dictionary<int, string>());

        Assert.Empty(listeners);
        Assert.Empty(connections);
    }

    [Fact]
    public void ParseNetworkSnapshot_OnlyUdpSectionPopulated_ReturnsUdpListenersAndNoConnections()
    {
        string output = string.Join("\r\n", new[]
        {
            NetworkDiagTab.TcpSectionMarker,
            NetworkDiagTab.UdpSectionMarker,
            "\"LocalAddress\",\"LocalPort\",\"OwningProcess\"",
            "\"0.0.0.0\",\"123\",\"42\""
        });

        var (listeners, connections) = NetworkDiagTab.ParseNetworkSnapshot(
            output,
            new Dictionary<int, string> { [42] = "w32time" });

        Assert.Single(listeners);
        Assert.Equal("UDP", listeners[0].Protocol);
        Assert.Equal("123", listeners[0].LocalPort);
        Assert.Equal("w32time (42)", listeners[0].OwningProcess);
        Assert.Empty(connections);
    }

    [Fact]
    public void ParseNetworkSnapshot_OnlyTcpSectionPopulated_ReturnsTcpItemsWhenUdpIsEmpty()
    {
        string output = string.Join("\r\n", new[]
        {
            NetworkDiagTab.TcpSectionMarker,
            "\"LocalAddress\",\"LocalPort\",\"RemoteAddress\",\"RemotePort\",\"State\",\"OwningProcess\"",
            "\"127.0.0.1\",\"8080\",\"0.0.0.0\",\"0\",\"Listen\",\"77\"",
            "\"127.0.0.1\",\"51000\",\"127.0.0.1\",\"8080\",\"Established\",\"88\"",
            NetworkDiagTab.UdpSectionMarker
        });

        var (listeners, connections) = NetworkDiagTab.ParseNetworkSnapshot(
            output,
            new Dictionary<int, string> { [77] = "server", [88] = "client" });

        Assert.Single(listeners);
        Assert.Equal("TCP", listeners[0].Protocol);
        Assert.Equal("server (77)", listeners[0].OwningProcess);
        Assert.Single(connections);
        Assert.Equal("client (88)", connections[0].OwningProcess);
    }

    [Fact]
    public void ParseNetworkSnapshot_SortsListenersByNumericPortThenProtocol()
    {
        string output = string.Join("\r\n", new[]
        {
            NetworkDiagTab.TcpSectionMarker,
            "\"LocalAddress\",\"LocalPort\",\"RemoteAddress\",\"RemotePort\",\"State\",\"OwningProcess\"",
            "\"0.0.0.0\",\"8080\",\"0.0.0.0\",\"0\",\"Listen\",\"10\"",
            "\"0.0.0.0\",\"80\",\"0.0.0.0\",\"0\",\"Listen\",\"10\"",
            "\"0.0.0.0\",\"53\",\"0.0.0.0\",\"0\",\"Listen\",\"10\"",
            NetworkDiagTab.UdpSectionMarker,
            "\"LocalAddress\",\"LocalPort\",\"OwningProcess\"",
            "\"0.0.0.0\",\"53\",\"10\"",
            "\"0.0.0.0\",\"invalid\",\"10\"",
            "\"0.0.0.0\",\"443\",\"10\""
        });

        var (listeners, _) = NetworkDiagTab.ParseNetworkSnapshot(output, new Dictionary<int, string> { [10] = "app" });

        Assert.Equal(
            new[]
            {
                ("invalid", "UDP"),
                ("53", "TCP"),
                ("53", "UDP"),
                ("80", "TCP"),
                ("443", "UDP"),
                ("8080", "TCP")
            },
            listeners.Select(l => (l.LocalPort, l.Protocol)).ToArray());
    }

    [Fact]
    public void ParseNetworkSnapshot_SyntheticDataset_200Listeners500Connections40Pids()
    {
        var processNames = new Dictionary<int, string>();
        for (int i = 1; i <= 40; i++)
            processNames[1000 + i] = $"proc_{i}";

        var sb = new StringBuilder();
        sb.AppendLine(NetworkDiagTab.TcpSectionMarker);
        sb.AppendLine("\"LocalAddress\",\"LocalPort\",\"RemoteAddress\",\"RemotePort\",\"State\",\"OwningProcess\"");

        // 120 TCP listeners
        for (int i = 0; i < 120; i++)
        {
            int port = 20000 - i * 10;
            int pid = 1000 + (i % 40) + 1;
            sb.AppendLine($"\"0.0.0.0\",\"{port}\",\"0.0.0.0\",\"0\",\"Listen\",\"{pid}\"");
        }

        // 500 TCP established connections
        for (int i = 0; i < 500; i++)
        {
            int localPort = 40000 + i;
            int pid = 1000 + (i % 40) + 1;
            sb.AppendLine($"\"10.0.0.10\",\"{localPort}\",\"198.51.100.{(i % 250) + 1}\",\"443\",\"Established\",\"{pid}\"");
        }

        sb.AppendLine(NetworkDiagTab.UdpSectionMarker);
        sb.AppendLine("\"LocalAddress\",\"LocalPort\",\"OwningProcess\"");

        // 80 UDP listeners (total 200 listeners)
        for (int i = 0; i < 80; i++)
        {
            int port = 20000 - i * 10;
            int pid = 1000 + (i % 40) + 1;
            sb.AppendLine($"\"0.0.0.0\",\"{port}\",\"{pid}\"");
        }

        var (listeners, connections) = NetworkDiagTab.ParseNetworkSnapshot(sb.ToString(), processNames);

        Assert.Equal(200, listeners.Count);
        Assert.Equal(500, connections.Count);
        Assert.All(listeners, l => Assert.Contains(" (", l.OwningProcess, StringComparison.Ordinal));
        Assert.All(connections, c =>
        {
            Assert.Equal("Established", c.State);
            Assert.Contains(" (", c.OwningProcess, StringComparison.Ordinal);
        });

        // Verify numeric port then protocol ordering
        for (int i = 1; i < listeners.Count; i++)
        {
            int prevPort = int.Parse(listeners[i - 1].LocalPort);
            int currPort = int.Parse(listeners[i].LocalPort);
            Assert.True(
                prevPort < currPort ||
                (prevPort == currPort && string.CompareOrdinal(listeners[i - 1].Protocol, listeners[i].Protocol) <= 0),
                $"Listener sort order violated at index {i}: ({prevPort}, {listeners[i - 1].Protocol}) -> ({currPort}, {listeners[i].Protocol})");
        }
    }

    [Fact]
    public void GetProcessNameSnapshot_ContainsCurrentProcess()
    {
        var snapshot = NetworkDiagTab.GetProcessNameSnapshot();
        int currentPid = Environment.ProcessId;

        Assert.True(snapshot.TryGetValue(currentPid, out string? name), $"Expected current PID {currentPid} in snapshot.");
        Assert.False(string.IsNullOrWhiteSpace(name));
    }

    [Fact]
    public void NetworkDiagTabSource_UsesSingleRunPowerShellPerRefreshAndOmitsGetProcessById()
    {
        string source = File.ReadAllText(Path.Combine(RepoRoot(), "Views", "NetworkDiagTab.xaml.cs"));

        Assert.Equal(1, CountOccurrences(source, "ProcessRunner.RunPowerShell("));
        Assert.DoesNotContain("Process.GetProcessById", source, StringComparison.Ordinal);
        Assert.Contains("Process.GetProcesses()", source, StringComparison.Ordinal);
        Assert.Contains("process.Dispose();", source, StringComparison.Ordinal);
        Assert.DoesNotContain("GetProcessName(", source, StringComparison.Ordinal);
    }

    private static string RepoRoot([CallerFilePath] string? callerFile = null)
    {
        var starts = new List<string>();
        string? callerDir = Path.GetDirectoryName(callerFile);
        if (!string.IsNullOrEmpty(callerDir))
            starts.Add(callerDir);
        starts.Add(AppContext.BaseDirectory);
        starts.Add(Directory.GetCurrentDirectory());

        foreach (string start in starts)
        {
            var dir = new DirectoryInfo(start);
            while (dir != null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "WinNetManager.csproj")))
                    return dir.FullName;
                dir = dir.Parent;
            }
        }

        throw new DirectoryNotFoundException("Could not locate repository root containing WinNetManager.csproj.");
    }

    private static int CountOccurrences(string source, string needle)
    {
        int count = 0;
        int idx = 0;
        while ((idx = source.IndexOf(needle, idx, StringComparison.Ordinal)) >= 0)
        {
            count++;
            idx += needle.Length;
        }
        return count;
    }
}
