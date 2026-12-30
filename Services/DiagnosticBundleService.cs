using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using WinNetManager.Core;

namespace WinNetManager.Services;

public sealed class DiagnosticBundleOptions
{
    public bool IncludePacketCapture { get; set; }
    public int PacketCaptureSeconds { get; set; } = 10;

    // Optional user-reported failing destination. Reuses the Network Diagnostics target/port fields.
    public string CustomTarget { get; set; } = "";
    public int? CustomPort { get; set; }

    // Hard upper bound for pathological/broken systems. Partial evidence is retained on timeout.
    public int TotalBudgetSeconds { get; set; } = 180;
}

public sealed class DiagnosticBundleResult
{
    public bool Success { get; set; }
    public bool Cancelled { get; set; }
    public string ZipPath { get; set; } = "";
    public string WorkingDirectory { get; set; } = "";
    public TimeSpan Duration { get; set; }
    public int FileCount { get; set; }
    public int WarningCount { get; set; }
    public int ErrorCount { get; set; }
    public string ErrorMessage { get; set; } = "";
}

internal sealed class DiagnosticStepRecord
{
    public string Name { get; set; } = "";
    public string File { get; set; } = "";
    // OK / EMPTY / SKIP / WARN / FAIL
    public string Status { get; set; } = "OK";
    public int ExitCode { get; set; }
    public long DurationMs { get; set; }
    public int? PowerShellErrorCount { get; set; }
    public string Error { get; set; } = "";
}

internal sealed class PingProbeResult
{
    public string Target { get; set; } = "";
    public string Kind { get; set; } = "";
    public int Sent { get; set; }
    public int Received { get; set; }
    public long MinMs { get; set; }
    public long MaxMs { get; set; }
    public double AvgMs { get; set; }
    public string ResolvedAddress { get; set; } = "";
    public string DnsStatus { get; set; } = "";
    public string Error { get; set; } = "";
    public RouteSelectionInfo? Route { get; set; }
    public double LossPercent => Sent <= 0 ? double.NaN : (Sent - Received) * 100.0 / Sent;
}

internal sealed class HttpProbeResult
{
    public string Url { get; set; } = "";
    public string Mode { get; set; } = "";
    public bool ResponseReceived { get; set; }
    public bool Success { get; set; }
    public int StatusCode { get; set; }
    public long DurationMs { get; set; }
    public string Detail { get; set; } = "";
    public string TransportLocalEndpoint { get; set; } = "";
    public string TransportRemoteEndpoint { get; set; } = "";
    public string ActualLocalInterface { get; set; } = "";
    public uint? ActualLocalInterfaceIndex { get; set; }
    public RouteSelectionInfo? Route { get; set; }
}

internal sealed class TrafficSnapshot
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public long Speed { get; set; }
    public long BytesReceived { get; set; }
    public long BytesSent { get; set; }
    public long UnicastReceived { get; set; }
    public long UnicastSent { get; set; }
    public long NonUnicastReceived { get; set; }
    public long NonUnicastSent { get; set; }
    public long IncomingErrors { get; set; }
    public long OutgoingErrors { get; set; }
    public long IncomingDiscarded { get; set; }
    public long OutgoingDiscarded { get; set; }
}

internal sealed class TrafficDelta
{
    public string Name { get; set; } = "";
    public double RxMbps { get; set; }
    public double TxMbps { get; set; }
    public double RxPacketsPerSecond { get; set; }
    public double TxPacketsPerSecond { get; set; }
    public double NonUnicastRxPerSecond { get; set; }
    public long ErrorDelta { get; set; }
    public long DiscardDelta { get; set; }
}

public static class DiagnosticBundleService
{
    private static readonly UTF8Encoding Utf8 = new(false);

    public static DiagnosticBundleResult Create(
        string zipPath,
        DiagnosticBundleOptions? options = null,
        IProgress<string>? progress = null,
        CancellationToken userCancellationToken = default)
    {
        options ??= new DiagnosticBundleOptions();
        options.PacketCaptureSeconds = Math.Clamp(options.PacketCaptureSeconds, 5, 60);
        int budgetSeconds = Math.Clamp(options.TotalBudgetSeconds, 60, 600);
        options.TotalBudgetSeconds = budgetSeconds;
        using var budgetCts = CancellationTokenSource.CreateLinkedTokenSource(userCancellationToken);
        budgetCts.CancelAfter(TimeSpan.FromSeconds(budgetSeconds));
        CancellationToken cancellationToken = budgetCts.Token;

        var started = DateTimeOffset.Now;
        string workDir = Path.Combine(
            Path.GetTempPath(),
            $"WinNetManager-Diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}");

        Directory.CreateDirectory(workDir);
        var records = new List<DiagnosticStepRecord>();
        var findings = new List<string>();
        var healthItems = new List<NetworkHealthItem>();
        var pingResults = new List<PingProbeResult>();
        var httpResults = new List<HttpProbeResult>();
        var trafficDeltas = new List<TrafficDelta>();
        int warningCount = 0;
        int errorCount = 0;
        bool zipCreated = false;

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            PreflightDiskSpace(workDir, zipPath, options.IncludePacketCapture);
            WritePackageReadme(workDir, options);

            progress?.Report("收集系统与网络健康快照...");
            try
            {
                healthItems = NetworkHealthService.GetSnapshot();
                WriteHealthSnapshot(workDir, healthItems);
                warningCount += healthItems.Count(i => i.Risk == "Warn" || i.Risk == "Danger");
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                WriteText(workDir, "00-summary/network-health-error.txt", ex.ToString());
                errorCount++;
            }

            var psSteps = BuildPowerShellSteps();
            foreach (var record in RunPowerShellStepsBounded(
                         workDir, psSteps, progress, cancellationToken, maxDegreeOfParallelism: 3))
            {
                records.Add(record);
                if (IsStepError(record.Status)) errorCount++;
            }

            var nativeSteps = BuildNativeSteps();
            foreach (var step in nativeSteps)
            {
                cancellationToken.ThrowIfCancellationRequested();
                progress?.Report(step.Name);
                var record = RunNativeStep(workDir, step.File, step.Name, step.FileName, step.Arguments, step.TimeoutMs, cancellationToken);
                records.Add(record);
                if (IsStepError(record.Status)) errorCount++;
            }

            progress?.Report("按系统能力收集 Wi-Fi / 802.1X / WWAN 状态...");
            foreach (var record in RunCapabilityDependentAdapterSteps(workDir, cancellationToken))
            {
                records.Add(record);
                if (IsStepError(record.Status)) errorCount++;
            }

            progress?.Report("导出 Windows Filtering Platform (WFP) 状态...");
            foreach (var record in CollectWfpSnapshot(workDir, cancellationToken))
            {
                records.Add(record);
                if (IsStepError(record.Status)) errorCount++;
            }

            progress?.Report("采样网卡流量、丢包和错误计数（5 秒）...");
            try
            {
                trafficDeltas = CaptureTrafficSample(workDir, 5, cancellationToken);
                foreach (var d in trafficDeltas)
                {
                    if (d.NonUnicastRxPerSecond >= 20000)
                    {
                        findings.Add($"[危险] {d.Name} 非单播接收约 {d.NonUnicastRxPerSecond:N0} 包/秒，疑似广播/组播风暴。");
                        warningCount++;
                    }
                    else if (d.NonUnicastRxPerSecond >= 2000)
                    {
                        findings.Add($"[警告] {d.Name} 非单播接收约 {d.NonUnicastRxPerSecond:N0} 包/秒，广播/组播流量偏高。");
                        warningCount++;
                    }

                    if (d.ErrorDelta > 0 || d.DiscardDelta > 10)
                    {
                        findings.Add($"[警告] {d.Name} 采样期间错误 {d.ErrorDelta}、丢弃 {d.DiscardDelta}，需检查链路/驱动/拥塞。");
                        warningCount++;
                    }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                WriteText(workDir, "02-adapters/statistics-sample-error.txt", ex.ToString());
                errorCount++;
            }

            progress?.Report("测试网关、公共 IP、IPv4/IPv6 与常用域名...");
            try
            {
                pingResults = RunPingProbes(workDir, findings, ref warningCount, cancellationToken);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                WriteText(workDir, "05-connectivity/ping-error.txt", ex.ToString());
                errorCount++;
            }

            progress?.Report("执行条件化 Traceroute（并发、限时）...");
            foreach (var record in RunConditionalTraceroutes(workDir, pingResults, cancellationToken))
            {
                records.Add(record);
                if (IsStepError(record.Status)) errorCount++;
            }

            progress?.Report("测试 HTTP / HTTPS（直连与系统代理路径）...");
            try
            {
                httpResults = RunHttpProbes(workDir, cancellationToken);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                WriteText(workDir, "05-connectivity/http-error.txt", ex.ToString());
                errorCount++;
            }

            if (!string.IsNullOrWhiteSpace(options.CustomTarget))
            {
                progress?.Report($"测试用户指定故障目标：{options.CustomTarget}...");
                foreach (var record in RunCustomTargetDiagnostics(
                    workDir, options, pingResults, httpResults, findings, ref warningCount, cancellationToken))
                {
                    records.Add(record);
                    if (IsStepError(record.Status)) errorCount++;
                }
            }

            progress?.Report("整理主动探测的源地址 / 出口网卡 / 路由证据...");
            var routeRecord = WriteRouteAttribution(workDir, pingResults, httpResults);
            records.Add(routeRecord);
            if (IsStepError(routeRecord.Status)) errorCount++;

            progress?.Report("检查近期 IP 冲突与网络事件...");
            try
            {
                int conflicts = ReadRecentIpConflictCount(workDir);
                if (conflicts > 0)
                {
                    findings.Add($"[危险] 最近 48 小时检测到 {conflicts} 条 TCP/IP 地址冲突事件（Event ID 4199）。");
                    warningCount++;
                }
            }
            catch { }

            AnalyzeConnectivity(findings, pingResults, httpResults, ref warningCount);
            AnalyzeTcpPortPressure(findings, ref warningCount);
            AddStructuralFindings(findings, pingResults, ref warningCount);
            AddCollectionIntegrityFindings(findings, records, ref warningCount);

            if (options.IncludePacketCapture)
            {
                progress?.Report($"附加 PktMon 抓包（{options.PacketCaptureSeconds} 秒）...");
                var captureRecord = CapturePktMon(workDir, Math.Clamp(options.PacketCaptureSeconds, 5, 60), cancellationToken);
                records.Add(captureRecord);
                if (IsStepError(captureRecord.Status)) errorCount++;
            }

            progress?.Report("生成 SUMMARY.md 与 manifest.json...");
            WriteSummary(workDir, started, findings, healthItems, pingResults, httpResults, trafficDeltas, records, options);
            WriteManifest(workDir, started, records, options);

            cancellationToken.ThrowIfCancellationRequested();
            string? parent = Path.GetDirectoryName(zipPath);
            if (!string.IsNullOrWhiteSpace(parent))
                Directory.CreateDirectory(parent);

            PreflightDiskSpace(workDir, zipPath, options.IncludePacketCapture);

            progress?.Report("压缩诊断包...");
            string partialZip = zipPath + $".partial-{Guid.NewGuid():N}";
            try
            {
                ZipFile.CreateFromDirectory(workDir, partialZip, CompressionLevel.Optimal, includeBaseDirectory: false);
                cancellationToken.ThrowIfCancellationRequested();
                File.Move(partialZip, zipPath, overwrite: true);
                zipCreated = true;
            }
            finally
            {
                try
                {
                    if (File.Exists(partialZip))
                        File.Delete(partialZip);
                }
                catch { }
            }

            int fileCount = Directory.GetFiles(workDir, "*", SearchOption.AllDirectories).Length;
            return new DiagnosticBundleResult
            {
                Success = true,
                ZipPath = zipPath,
                WorkingDirectory = "",
                Duration = DateTimeOffset.Now - started,
                FileCount = fileCount,
                WarningCount = warningCount,
                ErrorCount = errorCount
            };
        }
        catch (OperationCanceledException) when (
            !userCancellationToken.IsCancellationRequested &&
            cancellationToken.IsCancellationRequested)
        {
            return new DiagnosticBundleResult
            {
                Success = false,
                Cancelled = false,
                WorkingDirectory = workDir,
                Duration = DateTimeOffset.Now - started,
                WarningCount = warningCount,
                ErrorCount = errorCount + 1,
                ErrorMessage = $"深度诊断超过总时间预算 {budgetSeconds} 秒，已停止后续采集。已完成的临时文件已保留。"
            };
        }
        catch (OperationCanceledException)
        {
            return new DiagnosticBundleResult
            {
                Success = false,
                Cancelled = true,
                WorkingDirectory = workDir,
                Duration = DateTimeOffset.Now - started,
                WarningCount = warningCount,
                ErrorCount = errorCount,
                ErrorMessage = "用户已取消深度诊断。"
            };
        }
        catch (Exception ex)
        {
            return new DiagnosticBundleResult
            {
                Success = false,
                ZipPath = zipCreated ? zipPath : "",
                WorkingDirectory = workDir,
                Duration = DateTimeOffset.Now - started,
                WarningCount = warningCount,
                ErrorCount = errorCount + 1,
                ErrorMessage = ex.Message
            };
        }
        finally
        {
            if (zipCreated)
            {
                try { Directory.Delete(workDir, recursive: true); } catch { }
            }
        }
    }

    private static List<(string File, string Name, string Script, int TimeoutMs)> BuildPowerShellSteps()
    {
        return new()
        {
            ("01-system/os-computer.txt", "收集 Windows / 硬件 / 启动时间", """
$os = Get-CimInstance Win32_OperatingSystem | Select-Object Caption,Version,BuildNumber,OSArchitecture,LastBootUpTime,LocalDateTime
$cs = Get-CimInstance Win32_ComputerSystem | Select-Object Manufacturer,Model,Domain,PartOfDomain,TotalPhysicalMemory
$bios = Get-CimInstance Win32_BIOS | Select-Object SMBIOSBIOSVersion,ReleaseDate
"=== Operating System ==="
$os | Format-List * | Out-String -Width 4096
"=== Computer System ==="
$cs | Format-List * | Out-String -Width 4096
"=== BIOS ==="
$bios | Format-List * | Out-String -Width 4096
""", 15000),

            ("00-summary/subsystem-health.txt", "检查诊断依赖的系统子系统", """
$issues = @()
"=== Critical services ==="
foreach ($name in @('Winmgmt','EventLog','BFE')) {
  try {
    $s = Get-Service -Name $name -ErrorAction Stop
    [pscustomobject]@{ Name=$s.Name; Status=$s.Status; StartType=$s.StartType } |
      Format-Table -AutoSize | Out-String -Width 4096
    if ($s.Status -ne 'Running') { $issues += "$name service is $($s.Status)" }
  } catch {
    $issues += "$name service query failed: $($_.Exception.Message)"
  }
}
"=== Required cmdlets ==="
foreach ($cmd in @('Get-NetAdapter','Get-NetIPAddress','Get-NetRoute','Get-NetTCPConnection','Get-WinEvent')) {
  $present = [bool](Get-Command $cmd -ErrorAction SilentlyContinue)
  [pscustomobject]@{ Command=$cmd; Present=$present } |
    Format-Table -AutoSize | Out-String -Width 4096
  if (-not $present) { $issues += "$cmd is unavailable" }
}
if ($issues.Count -gt 0) {
  "=== ISSUES ==="
  $issues
  exit 2
}
"All critical diagnostic subsystems are available."
""", 12000),

            ("01-system/hotfixes.txt", "收集最近 Windows 更新", """
Get-HotFix -ErrorAction SilentlyContinue |
  Sort-Object InstalledOn -Descending |
  Select-Object -First 40 HotFixID,Description,InstalledOn |
  Format-Table -AutoSize | Out-String -Width 4096
""", 15000),

            ("02-adapters/net-adapters.txt", "收集全部网卡、驱动与链路状态", """
Get-NetAdapter -IncludeHidden -ErrorAction SilentlyContinue |
  Select-Object Name,InterfaceDescription,ifIndex,Status,MediaConnectionState,LinkSpeed,MacAddress,
                DriverInformation,DriverFileName,DriverVersion,NdisVersion,Virtual,VlanID |
  Sort-Object ifIndex |
  Format-Table -AutoSize | Out-String -Width 4096
""", 15000),

            ("02-adapters/ip-configuration.txt", "收集 IP / DHCP / 网关配置", """
Get-NetIPConfiguration -All -Detailed -ErrorAction SilentlyContinue |
  Format-List * | Out-String -Width 4096
""", 20000),

            ("02-adapters/ip-addresses.txt", "收集全部 IPv4 / IPv6 地址", """
Get-NetIPAddress -IncludeAllCompartments -ErrorAction SilentlyContinue |
  Select-Object InterfaceAlias,InterfaceIndex,AddressFamily,IPAddress,PrefixLength,PrefixOrigin,SuffixOrigin,
                AddressState,ValidLifetime,PreferredLifetime,SkipAsSource,PolicyStore |
  Sort-Object InterfaceIndex,AddressFamily,IPAddress |
  Format-Table -AutoSize | Out-String -Width 4096
""", 20000),

            ("02-adapters/ip-interfaces.txt", "收集接口跃点、MTU 与转发状态", """
Get-NetIPInterface -IncludeAllCompartments -ErrorAction SilentlyContinue |
  Select-Object InterfaceAlias,InterfaceIndex,AddressFamily,ConnectionState,Dhcp,RouterDiscovery,
                InterfaceMetric,NlMtu,Forwarding,WeakHostSend,WeakHostReceive,IgnoreDefaultRoutes,AutomaticMetric |
  Sort-Object InterfaceIndex,AddressFamily |
  Format-Table -AutoSize | Out-String -Width 4096
""", 20000),

            ("02-adapters/bindings.txt", "收集网卡协议与过滤器绑定", """
Get-NetAdapterBinding -IncludeHidden -AllBindings -ErrorAction SilentlyContinue |
  Select-Object Name,DisplayName,ComponentID,Enabled |
  Sort-Object Name,ComponentID |
  Format-Table -AutoSize | Out-String -Width 4096
""", 20000),

            ("02-adapters/advanced-properties.txt", "收集网卡高级属性", """
Get-NetAdapterAdvancedProperty -IncludeHidden -AllProperties -ErrorAction SilentlyContinue |
  Select-Object Name,DisplayName,DisplayValue,RegistryKeyword,RegistryValue |
  Sort-Object Name,DisplayName |
  Format-Table -AutoSize | Out-String -Width 4096
""", 25000),

            ("02-adapters/statistics-cumulative.txt", "收集网卡累计统计计数", """
Get-NetAdapterStatistics -IncludeHidden -ErrorAction SilentlyContinue |
  Format-List * | Out-String -Width 4096
""", 15000),

            ("02-adapters/power-management.txt", "收集网卡电源管理设置", """
Get-NetAdapterPowerManagement -ErrorAction SilentlyContinue |
  Format-List * | Out-String -Width 4096
""", 15000),

            ("02-adapters/tcp-offload-settings.txt", "收集 TCP / RSS / Offload 全局设置", """
"=== TCP settings ==="
Get-NetTCPSetting -ErrorAction SilentlyContinue |
  Select-Object SettingName,CongestionProvider,AutoTuningLevelLocal,EcnCapability,ScalingHeuristics,InitialRto,MinRto |
  Format-Table -AutoSize | Out-String -Width 4096
"=== Offload global settings ==="
Get-NetOffloadGlobalSetting -ErrorAction SilentlyContinue |
  Format-List * | Out-String -Width 4096
"=== RSS ==="
Get-NetAdapterRss -ErrorAction SilentlyContinue |
  Select-Object Name,Enabled,NumberOfReceiveQueues,Profile,BaseProcessorNumber,MaxProcessorNumber |
  Format-Table -AutoSize | Out-String -Width 4096
"=== LSO ==="
if (Get-Command Get-NetAdapterLso -ErrorAction SilentlyContinue) {
  Get-NetAdapterLso -ErrorAction SilentlyContinue |
    Select-Object Name,IPv4Enabled,IPv6Enabled | Format-Table -AutoSize | Out-String -Width 4096
}
"=== Checksum Offload ==="
if (Get-Command Get-NetAdapterChecksumOffload -ErrorAction SilentlyContinue) {
  Get-NetAdapterChecksumOffload -ErrorAction SilentlyContinue |
    Format-Table -AutoSize | Out-String -Width 4096
}
"=== RSC ==="
if (Get-Command Get-NetAdapterRsc -ErrorAction SilentlyContinue) {
  Get-NetAdapterRsc -ErrorAction SilentlyContinue |
    Format-Table -AutoSize | Out-String -Width 4096
}
""", 20000),

            ("03-routing/routes-active.txt", "收集活动路由表", """
Get-NetRoute -IncludeAllCompartments -ErrorAction SilentlyContinue |
  Select-Object AddressFamily,DestinationPrefix,NextHop,RouteMetric,InterfaceMetric,ifIndex,InterfaceAlias,
                State,Protocol,Publish,Store |
  Sort-Object AddressFamily,DestinationPrefix,RouteMetric |
  Format-Table -AutoSize | Out-String -Width 4096
""", 20000),

            ("03-routing/routes-persistent.txt", "收集持久路由", """
Get-NetRoute -PolicyStore PersistentStore -ErrorAction SilentlyContinue |
  Select-Object AddressFamily,DestinationPrefix,NextHop,RouteMetric,ifIndex,InterfaceAlias,Protocol |
  Sort-Object AddressFamily,DestinationPrefix,RouteMetric |
  Format-Table -AutoSize | Out-String -Width 4096
""", 20000),

            ("03-routing/neighbors.txt", "收集 ARP / IPv6 邻居缓存", """
Get-NetNeighbor -IncludeAllCompartments -ErrorAction SilentlyContinue |
  Select-Object ifIndex,InterfaceAlias,IPAddress,LinkLayerAddress,State,AddressFamily |
  Sort-Object ifIndex,IPAddress |
  Format-Table -AutoSize | Out-String -Width 4096
""", 20000),

            ("02-adapters/dhcp-registry.txt", "收集 DHCP 租约与接口注册表状态", """
$base = 'HKLM:\SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces'
Get-ChildItem $base -ErrorAction SilentlyContinue | ForEach-Object {
  $p = Get-ItemProperty $_.PSPath -ErrorAction SilentlyContinue
  $leaseObtained = if ($p.LeaseObtainedTime) {
    try { [DateTimeOffset]::FromUnixTimeSeconds([int64]$p.LeaseObtainedTime).LocalDateTime } catch { $null }
  } else { $null }
  $leaseEnds = if ($p.LeaseTerminatesTime) {
    try { [DateTimeOffset]::FromUnixTimeSeconds([int64]$p.LeaseTerminatesTime).LocalDateTime } catch { $null }
  } else { $null }
  [pscustomobject]@{
    InterfaceGuid = $_.PSChildName
    EnableDHCP = $p.EnableDHCP
    DhcpIPAddress = $p.DhcpIPAddress
    DhcpSubnetMask = $p.DhcpSubnetMask
    DhcpDefaultGateway = ($p.DhcpDefaultGateway -join ',')
    DhcpServer = $p.DhcpServer
    DhcpNameServer = $p.DhcpNameServer
    DhcpDomain = $p.DhcpDomain
    LeaseObtainedTime = $p.LeaseObtainedTime
    LeaseObtainedLocal = $leaseObtained
    LeaseTerminatesTime = $p.LeaseTerminatesTime
    LeaseTerminatesLocal = $leaseEnds
  }
} | Format-List * | Out-String -Width 4096
""", 15000),

            ("04-dns/dns-client.txt", "收集 DNS 服务器、后缀和客户端设置", """
"=== DNS servers ==="
Get-DnsClientServerAddress -ErrorAction SilentlyContinue |
  Select-Object InterfaceAlias,InterfaceIndex,AddressFamily,ServerAddresses |
  Format-Table -AutoSize | Out-String -Width 4096
"=== DNS client ==="
Get-DnsClient -ErrorAction SilentlyContinue |
  Select-Object InterfaceAlias,InterfaceIndex,ConnectionSpecificSuffix,RegisterThisConnectionsAddress,
                UseSuffixWhenRegistering |
  Format-Table -AutoSize | Out-String -Width 4096
"=== NRPT ==="
Get-DnsClientNrptRule -ErrorAction SilentlyContinue |
  Select-Object Name,Namespace,NameServers,Comment,GpoName |
  Format-Table -AutoSize | Out-String -Width 4096
"=== DoH servers (if supported) ==="
if (Get-Command Get-DnsClientDohServerAddress -ErrorAction SilentlyContinue) {
  Get-DnsClientDohServerAddress -ErrorAction SilentlyContinue |
    Format-Table -AutoSize | Out-String -Width 4096
}
""", 20000),

            ("04-dns/hosts.txt", "收集 Hosts 文件", """
$path = Join-Path $env:SystemRoot 'System32\drivers\etc\hosts'
if (Test-Path $path) { Get-Content $path -ErrorAction SilentlyContinue } else { 'Hosts file not found.' }
""", 10000),

            ("04-dns/resolve-tests.txt", "测试系统 DNS 与每个已配置 DNS 服务器", """
$names = @('www.baidu.com','www.qq.com','www.microsoft.com','github.com')
"=== System resolver ==="
foreach ($name in $names) {
  "----- $name -----"
  try {
    Resolve-DnsName $name -DnsOnly -QuickTimeout -ErrorAction Stop |
      Select-Object Name,Type,IPAddress,NameHost |
      Format-Table -AutoSize | Out-String -Width 4096
  } catch {
    "ERROR: $($_.Exception.Message)"
  }
}
"=== Per configured DNS server ==="
$servers = Get-DnsClientServerAddress -ErrorAction SilentlyContinue |
  ForEach-Object { $_.ServerAddresses } |
  Where-Object { $_ } |
  Sort-Object -Unique
foreach ($server in $servers) {
  "===== SERVER $server ====="
  foreach ($name in @('www.baidu.com','www.microsoft.com')) {
    "----- $name -----"
    try {
      Resolve-DnsName $name -Server $server -DnsOnly -QuickTimeout -ErrorAction Stop |
        Select-Object Name,Type,IPAddress,NameHost |
        Format-Table -AutoSize | Out-String -Width 4096
    } catch {
      "ERROR: $($_.Exception.Message)"
    }
  }
}
""", 45000),

            ("05-connectivity/connection-profiles.txt", "收集 Windows 网络位置与 NLA 状态", """
Get-NetConnectionProfile -ErrorAction SilentlyContinue |
  Select-Object Name,InterfaceAlias,InterfaceIndex,NetworkCategory,IPv4Connectivity,IPv6Connectivity |
  Format-Table -AutoSize | Out-String -Width 4096
""", 15000),

            ("05-connectivity/ncsi-settings.txt", "收集 Windows NCSI 联网探测设置", """
Get-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Services\NlaSvc\Parameters\Internet' -ErrorAction SilentlyContinue |
  Select-Object EnableActiveProbing,ActiveDnsProbeContent,ActiveDnsProbeHost,ActiveWebProbeContent,
                ActiveWebProbeHost,ActiveWebProbePath |
  Format-List * | Out-String -Width 4096
""", 10000),

            ("03-routing/nat-compartments.txt", "收集 NAT 与网络隔离 compartment", """
"=== NetNat ==="
Get-NetNat -ErrorAction SilentlyContinue | Format-List * | Out-String -Width 4096
"=== NetCompartment ==="
Get-NetCompartment -ErrorAction SilentlyContinue |
  Select-Object CompartmentId,CompartmentDescription,CompartmentType,Status |
  Format-Table -AutoSize | Out-String -Width 4096
""", 15000),

            ("06-proxy-vpn/wininet-proxy.txt", "收集 WinINET / PAC / GPO 代理设置", """
"=== Current user Internet Settings ==="
Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Internet Settings' -ErrorAction SilentlyContinue |
  Select-Object ProxyEnable,ProxyServer,ProxyOverride,AutoConfigURL,AutoDetect |
  Format-List * | Out-String -Width 4096
"=== Machine Internet Settings ==="
Get-ItemProperty 'HKLM:\Software\Microsoft\Windows\CurrentVersion\Internet Settings' -ErrorAction SilentlyContinue |
  Select-Object ProxyEnable,ProxyServer,ProxyOverride,AutoConfigURL,AutoDetect |
  Format-List * | Out-String -Width 4096
"=== Internet Settings policy ==="
Get-ItemProperty 'HKLM:\Software\Policies\Microsoft\Windows\CurrentVersion\Internet Settings' -ErrorAction SilentlyContinue |
  Select-Object ProxySettingsPerUser,ProxySettingsPerUserPolicy |
  Format-List * | Out-String -Width 4096
"=== Current user Connections blobs ==="
$p = Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Internet Settings\Connections' -ErrorAction SilentlyContinue
foreach ($n in @('DefaultConnectionSettings','SavedLegacySettings')) {
  $v = $p.$n
  if ($v) {
    [pscustomobject]@{
      Name = $n
      Length = $v.Length
      Hex = (($v | ForEach-Object { $_.ToString('X2') }) -join '')
    } | Format-List * | Out-String -Width 4096
  }
}
""", 12000),

            ("06-proxy-vpn/vpn.txt", "收集 Windows VPN 配置与状态", """
"=== Current-user VPN ==="
Get-VpnConnection -ErrorAction SilentlyContinue |
  Select-Object Name,ServerAddress,TunnelType,SplitTunneling,ConnectionStatus,RememberCredential |
  Format-Table -AutoSize | Out-String -Width 4096
"=== All-user VPN ==="
Get-VpnConnection -AllUserConnection -ErrorAction SilentlyContinue |
  Select-Object Name,ServerAddress,TunnelType,SplitTunneling,ConnectionStatus,RememberCredential |
  Format-Table -AutoSize | Out-String -Width 4096
""", 15000),

            ("07-firewall/profiles.txt", "收集 Windows 防火墙配置文件", """
Get-NetFirewallProfile -ErrorAction SilentlyContinue |
  Select-Object Name,Enabled,DefaultInboundAction,DefaultOutboundAction,AllowInboundRules,
                AllowLocalFirewallRules,NotifyOnListen,LogFileName,LogMaxSizeKilobytes,LogBlocked,LogAllowed |
  Format-List * | Out-String -Width 4096
""", 15000),

            ("07-firewall/enabled-rules.csv", "导出全部已启用防火墙规则", """
Get-NetFirewallRule -Enabled True -ErrorAction SilentlyContinue |
  Select-Object DisplayName,Name,Direction,Action,Profile,InterfaceType,EdgeTraversalPolicy,
                PolicyStoreSourceType,PolicyStoreSource |
  ConvertTo-Csv -NoTypeInformation
""", 30000),

            ("07-firewall/block-rules-detail.txt", "收集启用的阻止规则及端口/地址/程序过滤器", BuildBlockRulesDetailScript(), 30000),

            ("06-proxy-vpn/network-provider-order.txt", "收集 Network Provider 顺序", """
"=== Provider Order ==="
Get-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Control\NetworkProvider\Order' -ErrorAction SilentlyContinue |
  Select-Object ProviderOrder | Format-List * | Out-String -Width 4096
"=== Hardware Provider Order ==="
Get-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Control\NetworkProvider\HWOrder' -ErrorAction SilentlyContinue |
  Select-Object ProviderOrder | Format-List * | Out-String -Width 4096
""", 10000),

            ("08-services/services.txt", "收集关键网络服务", """
$names = @('Dhcp','Dnscache','NlaSvc','netprofm','WlanSvc','dot3svc','EapHost','WwanSvc','Winmgmt','EventLog',
           'iphlpsvc','WinHttpAutoProxySvc','BFE','MpsSvc','PolicyAgent','IKEEXT','RemoteAccess','RasMan','lmhosts','SharedAccess')
Get-Service -ErrorAction SilentlyContinue |
  Where-Object { $names -contains $_.Name -or $_.Name -match 'tailscale|zerotier|wireguard|proxifier|adguard|netlimiter' } |
  Select-Object Name,DisplayName,Status,StartType |
  Sort-Object Name |
  Format-Table -AutoSize | Out-String -Width 4096
""", 15000),

            ("08-services/network-drivers.txt", "收集网络相关系统驱动", """
Get-CimInstance Win32_SystemDriver -ErrorAction SilentlyContinue |
  Where-Object {
    $_.Name -match 'ndis|wfp|tap|tun|wire|tail|zero|prox|divert|npcap|npf|filter|adguard|netlimiter' -or
    $_.PathName -match 'ndis|wfp|tap|tun|wire|tail|zero|prox|divert|npcap|npf|filter|adguard|netlimiter'
  } |
  Select-Object Name,DisplayName,State,StartMode,PathName |
  Sort-Object Name |
  Format-Table -AutoSize | Out-String -Width 4096
""", 20000),

            ("09-connections/tcp-state-summary.txt", "统计 TCP 状态与高端口占用", """
$c = Get-NetTCPConnection -ErrorAction SilentlyContinue
"=== State counts ==="
$c | Group-Object State | Sort-Object Count -Descending |
  Select-Object Name,Count | Format-Table -AutoSize | Out-String -Width 4096
"=== High local ports (>=49152) ==="
$high = $c | Where-Object { $_.LocalPort -ge 49152 }
[pscustomobject]@{
  Connections = @($high).Count
  UniqueLocalPorts = @($high.LocalPort | Sort-Object -Unique).Count
  TimeWait = @($c | Where-Object State -eq 'TimeWait').Count
  CloseWait = @($c | Where-Object State -eq 'CloseWait').Count
  SynSent = @($c | Where-Object State -eq 'SynSent').Count
} | Format-List * | Out-String -Width 4096
"=== Top owning processes ==="
$c | Group-Object OwningProcess | Sort-Object Count -Descending | Select-Object -First 30 |
  ForEach-Object {
    $ownerPid = [int]$_.Name
    $name = try { (Get-Process -Id $ownerPid -ErrorAction Stop).ProcessName } catch { '' }
    [pscustomobject]@{ PID=$ownerPid; ProcessName=$name; Connections=$_.Count }
  } | Format-Table -AutoSize | Out-String -Width 4096
""", 20000),

            ("09-connections/tcp-connections.csv", "收集全部 TCP 连接", """
$procs = @{}
Get-Process -ErrorAction SilentlyContinue | ForEach-Object { $procs[$_.Id] = $_.ProcessName }
Get-NetTCPConnection -ErrorAction SilentlyContinue |
  Select-Object LocalAddress,LocalPort,RemoteAddress,RemotePort,State,OwningProcess,
    @{n='ProcessName';e={ $procs[[int]$_.OwningProcess] }} |
  ConvertTo-Csv -NoTypeInformation
""", 25000),

            ("09-connections/udp-endpoints.csv", "收集全部 UDP 端点", """
$procs = @{}
Get-Process -ErrorAction SilentlyContinue | ForEach-Object { $procs[$_.Id] = $_.ProcessName }
Get-NetUDPEndpoint -ErrorAction SilentlyContinue |
  Select-Object LocalAddress,LocalPort,OwningProcess,
    @{n='ProcessName';e={ $procs[[int]$_.OwningProcess] }} |
  ConvertTo-Csv -NoTypeInformation
""", 25000),

            ("10-events/network-events-48h.txt", "收集最近 48 小时网络相关系统事件", """
$start = (Get-Date).AddHours(-48)
$criticalIds = @(1014,4199,4201,1001,1002,50036,50058,50067,10400,10401,10402,10403)
$critical = @(Get-WinEvent -FilterHashtable @{LogName='System';StartTime=$start;Id=$criticalIds} -ErrorAction SilentlyContinue)
"IP_CONFLICT_COUNT=$(@($critical | Where-Object Id -eq 4199).Count)"

# Supplement with recent network-provider events. Critical IDs above are already safe from MaxEvents truncation.
$recent = Get-WinEvent -FilterHashtable @{LogName='System';StartTime=$start} -MaxEvents 5000 -ErrorAction SilentlyContinue |
  Where-Object {
    $_.ProviderName -match 'Tcpip|Dhcp|DNS|NlaSvc|NetworkProfile|WLAN|NDIS|Netwtw|e2f|e2fn|Realtek|rt640x|Kernel-PnP|VmSwitch|EapHost|Wired-AutoConfig'
  }

@($critical + $recent) |
  Sort-Object RecordId -Unique |
  Sort-Object TimeCreated -Descending |
  Select-Object -First 1500 TimeCreated,Id,LevelDisplayName,ProviderName,Message |
  Format-List * | Out-String -Width 4096
""", 30000),

            ("10-events/dhcp-client-events-48h.txt", "收集最近 48 小时 DHCP Client 事件", """
$start = (Get-Date).AddHours(-48)
$logs = Get-WinEvent -ListLog '*Dhcp*' -ErrorAction SilentlyContinue |
  Where-Object {
    $_.LogName -match 'Dhcp-Client' -or
    $_.LogName -match 'DHCP Client Events'
  }
"=== Available DHCP client logs ==="
$logs | Select-Object LogName,IsEnabled,RecordCount,LastWriteTime |
  Format-Table -AutoSize | Out-String -Width 4096
foreach ($log in $logs) {
  "===== $($log.LogName) ====="
  if (-not $log.IsEnabled) {
    "Log is disabled."
    continue
  }
  try {
    Get-WinEvent -FilterHashtable @{LogName=$log.LogName;StartTime=$start} -MaxEvents 800 -ErrorAction Stop |
      Select-Object TimeCreated,Id,LevelDisplayName,ProviderName,Message |
      Format-List * | Out-String -Width 4096
  } catch {
    "ERROR: $($_.Exception.Message)"
  }
}
""", 25000),

            ("10-events/dns-client-events-48h.txt", "收集最近 48 小时 DNS Client 事件", """
$start = (Get-Date).AddHours(-48)
$logs = @('Microsoft-Windows-DNS-Client/Operational','System')
foreach ($logName in $logs) {
  $log = Get-WinEvent -ListLog $logName -ErrorAction Ignore
  if (-not $log) { continue }
  "===== $logName ====="
  if (-not $log.IsEnabled) {
    "Log is disabled."
    continue
  }
  if ($logName -eq 'System') {
    Get-WinEvent -FilterHashtable @{LogName=$logName;ProviderName='Microsoft-Windows-DNS-Client';StartTime=$start} -MaxEvents 500 -ErrorAction SilentlyContinue |
      Select-Object TimeCreated,Id,LevelDisplayName,Message | Format-List * | Out-String -Width 4096
  } else {
    Get-WinEvent -FilterHashtable @{LogName=$logName;StartTime=$start} -MaxEvents 500 -ErrorAction SilentlyContinue |
      Select-Object TimeCreated,Id,LevelDisplayName,Message | Format-List * | Out-String -Width 4096
  }
}
""", 20000),

            ("10-events/enterprise-network-events-48h.txt", "收集 802.1X / EAP / Hyper-V vSwitch 事件", """
$start = (Get-Date).AddHours(-48)
$logs = @(
  'Microsoft-Windows-Wired-AutoConfig/Operational',
  'Microsoft-Windows-EapHost/Operational',
  'Microsoft-Windows-Hyper-V-VmSwitch/Operational'
)
foreach ($logName in $logs) {
  $log = Get-WinEvent -ListLog $logName -ErrorAction Ignore
  "===== $logName ====="
  if (-not $log) {
    "Log not present."
    continue
  }
  if (-not $log.IsEnabled) {
    "Log is disabled."
    continue
  }
  Get-WinEvent -FilterHashtable @{LogName=$logName;StartTime=$start} -MaxEvents 800 -ErrorAction SilentlyContinue |
    Select-Object TimeCreated,Id,LevelDisplayName,ProviderName,Message |
    Format-List * | Out-String -Width 4096
}
""", 25000),

            ("10-events/platform-network-events-48h.txt", "收集 NLA/WFP/防火墙/转发/DHCPv6 专用事件", """
$start = (Get-Date).AddHours(-48)
$logs = @(
  'Microsoft-Windows-NlaSvc/Operational',
  'Microsoft-Windows-WFP/Operational',
  'Microsoft-Windows-Windows Firewall With Advanced Security/Firewall',
  'Microsoft-Windows-Windows Firewall With Advanced Security/FirewallDiagnostics',
  'Microsoft-Windows-Forwarding/Operational',
  'Microsoft-Windows-Dhcpv6-Client/Admin',
  'Microsoft-Windows-Dhcpv6-Client/Operational'
)
foreach ($logName in $logs) {
  "===== $logName ====="
  $log = Get-WinEvent -ListLog $logName -ErrorAction Ignore
  if (-not $log) {
    "Log not present."
    continue
  }

  $log | Select-Object LogName,IsEnabled,RecordCount,LastWriteTime,MaximumSizeInBytes,FileSize |
    Format-List * | Out-String -Width 4096

  if (-not $log.IsEnabled) {
    "Log is disabled."
    continue
  }

  try {
    Get-WinEvent -FilterHashtable @{LogName=$logName;StartTime=$start} -MaxEvents 800 -ErrorAction Stop |
      Select-Object TimeCreated,Id,LevelDisplayName,ProviderName,Message |
      Format-List * | Out-String -Width 4096
  } catch {
    "ERROR: $($_.Exception.Message)"
  }
}
""", 30000),

            ("10-events/wlan-events-48h.txt", "收集最近 48 小时 Wi-Fi 连接事件", """
$start = (Get-Date).AddHours(-48)
Get-WinEvent -FilterHashtable @{LogName='Microsoft-Windows-WLAN-AutoConfig/Operational';StartTime=$start} -ErrorAction SilentlyContinue |
  Select-Object -First 800 TimeCreated,Id,LevelDisplayName,Message |
  Format-List * | Out-String -Width 4096
""", 20000),

            ("10-events/network-profile-events-48h.txt", "收集最近 48 小时网络位置变化事件", """
$start = (Get-Date).AddHours(-48)
Get-WinEvent -FilterHashtable @{LogName='Microsoft-Windows-NetworkProfile/Operational';StartTime=$start} -ErrorAction SilentlyContinue |
  Select-Object -First 800 TimeCreated,Id,LevelDisplayName,Message |
  Format-List * | Out-String -Width 4096
""", 20000)
        };
    }

    private static List<(string File, string Name, string FileName, string Arguments, int TimeoutMs)> BuildNativeSteps()
    {
        return new()
        {
            ("02-adapters/ipconfig-all.txt", "运行 ipconfig /all", "ipconfig.exe", "/all", 15000),
            ("03-routing/route-print.txt", "运行 route print", "route.exe", "print", 15000),
            ("03-routing/arp-a.txt", "运行 arp -a", "arp.exe", "-a", 10000),
            ("02-adapters/netsh-ipv4-config.txt", "收集 netsh IPv4 配置", "netsh.exe", "interface ipv4 show config", 15000),
            ("02-adapters/netsh-ipv6-interfaces.txt", "收集 netsh IPv6 接口", "netsh.exe", "interface ipv6 show interfaces", 15000),
            ("03-routing/netsh-ipv6-routes.txt", "收集 netsh IPv6 路由", "netsh.exe", "interface ipv6 show route", 15000),
            ("02-adapters/tcp-global.txt", "收集 netsh TCP 全局设置", "netsh.exe", "interface tcp show global", 15000),
            ("02-adapters/ipv6-prefix-policies.txt", "收集 IPv6 前缀优先级策略", "netsh.exe", "interface ipv6 show prefixpolicies", 15000),
            ("02-adapters/teredo-state.txt", "收集 Teredo 状态", "netsh.exe", "interface teredo show state", 10000),
            ("06-proxy-vpn/winhttp-proxy.txt", "收集 WinHTTP 代理", "netsh.exe", "winhttp show proxy", 10000),
            ("06-proxy-vpn/portproxy.txt", "收集 portproxy 转发规则", "netsh.exe", "interface portproxy show all", 10000),
            ("09-connections/dynamic-ports-ipv4-tcp.txt", "收集 IPv4 TCP 动态端口范围", "netsh.exe", "interface ipv4 show dynamicportrange protocol=tcp", 10000),
            ("09-connections/dynamic-ports-ipv4-udp.txt", "收集 IPv4 UDP 动态端口范围", "netsh.exe", "interface ipv4 show dynamicportrange protocol=udp", 10000),
            ("09-connections/dynamic-ports-ipv6-tcp.txt", "收集 IPv6 TCP 动态端口范围", "netsh.exe", "interface ipv6 show dynamicportrange protocol=tcp", 10000),
            ("09-connections/dynamic-ports-ipv6-udp.txt", "收集 IPv6 UDP 动态端口范围", "netsh.exe", "interface ipv6 show dynamicportrange protocol=udp", 10000),
            ("09-connections/excluded-ports-ipv4-tcp.txt", "收集 IPv4 TCP 排除端口范围", "netsh.exe", "interface ipv4 show excludedportrange protocol=tcp", 10000),
            ("09-connections/excluded-ports-ipv4-udp.txt", "收集 IPv4 UDP 排除端口范围", "netsh.exe", "interface ipv4 show excludedportrange protocol=udp", 10000),
            ("09-connections/excluded-ports-ipv6-tcp.txt", "收集 IPv6 TCP 排除端口范围", "netsh.exe", "interface ipv6 show excludedportrange protocol=tcp", 10000),
            ("09-connections/excluded-ports-ipv6-udp.txt", "收集 IPv6 UDP 排除端口范围", "netsh.exe", "interface ipv6 show excludedportrange protocol=udp", 10000),
            ("02-adapters/dhcp-client-trace-dump.txt", "导出 DHCP Client 最近跟踪记录", "netsh.exe", "dhcpclient trace dump", 15000),
            ("08-services/winsock-catalog.txt", "收集 Winsock Catalog", "netsh.exe", "winsock show catalog", 20000),
            ("08-services/driverquery.csv", "导出驱动列表", "driverquery.exe", "/FO CSV", 15000),
            ("09-connections/netstat-ano.txt", "运行 netstat -ano", "netstat.exe", "-ano", 20000),
            ("01-system/time-sync.txt", "检查 Windows 时间同步", "w32tm.exe", "/query /status", 10000)
        };
    }

    private static List<DiagnosticStepRecord> RunPowerShellStepsBounded(
        string root,
        List<(string File, string Name, string Script, int TimeoutMs)> steps,
        IProgress<string>? progress,
        CancellationToken cancellationToken,
        int maxDegreeOfParallelism)
    {
        using var gate = new SemaphoreSlim(Math.Max(1, maxDegreeOfParallelism));

        var tasks = steps.Select(async step =>
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                progress?.Report(step.Name);
                return await Task.Run(
                    () => RunPowerShellStep(
                        root, step.File, step.Name, step.Script, step.TimeoutMs, cancellationToken),
                    cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        }).ToArray();

        // Task.WhenAll preserves input ordering, so SUMMARY remains deterministic.
        return Task.WhenAll(tasks).GetAwaiter().GetResult().ToList();
    }

    private static DiagnosticStepRecord RunPowerShellStep(
        string root, string relative, string name, string script, int timeoutMs, CancellationToken cancellationToken)
    {
        // PowerShell cmdlets often use -ErrorAction SilentlyContinue. Without instrumentation,
        // a collector can fail and still exit 0 with an empty file. Record non-terminating errors
        // separately so "nothing exists" is distinguishable from "we failed to collect it".
        string instrumented =
            "$Error.Clear();\n" +
            script +
            "\n$__wnmErrorCount = $Error.Count; Write-Output \"__WNM_ERROR_COUNT=$__wnmErrorCount\"";

        var sw = Stopwatch.StartNew();
        string output = ProcessRunner.RunPowerShell(
            instrumented, out string error, out int exitCode, timeoutMs, cancellationToken);
        sw.Stop();

        int psErrorCount = ExtractPowerShellErrorCount(ref output);
        string status = ClassifyStep(exitCode, error, output, psErrorCount);

        WriteCommandResult(root, relative, name, "PowerShell", output, error, exitCode, sw.Elapsed,
            extraHeader: $"PowerShellErrorCount: {psErrorCount}");
        return new DiagnosticStepRecord
        {
            Name = name,
            File = relative,
            Status = status,
            ExitCode = exitCode,
            DurationMs = sw.ElapsedMilliseconds,
            PowerShellErrorCount = psErrorCount,
            Error = error
        };
    }

    private static DiagnosticStepRecord RunNativeStep(
        string root, string relative, string name, string fileName, string arguments, int timeoutMs, CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        string output = ProcessRunner.RunNative(fileName, arguments, out string error, out int exitCode, timeoutMs, cancellationToken);
        sw.Stop();
        string status = ClassifyStep(exitCode, error, output);

        WriteCommandResult(root, relative, name, $"{fileName} {arguments}", output, error, exitCode, sw.Elapsed);
        return new DiagnosticStepRecord
        {
            Name = name,
            File = relative,
            Status = status,
            ExitCode = exitCode,
            DurationMs = sw.ElapsedMilliseconds,
            Error = error
        };
    }

    private static List<DiagnosticStepRecord> RunCapabilityDependentAdapterSteps(
        string root,
        CancellationToken cancellationToken)
    {
        var records = new List<DiagnosticStepRecord>();
        var states = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        string stateOutput = ProcessRunner.RunPowerShell(
            "Get-Service -Name WlanSvc,dot3svc,WwanSvc -ErrorAction SilentlyContinue | " +
            "Select-Object Name,Status | ConvertTo-Csv -NoTypeInformation",
            out string stateError,
            out int stateExit,
            10000,
            cancellationToken);

        if (stateExit == 0 && string.IsNullOrWhiteSpace(stateError))
        {
            var lines = stateOutput.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 1; i < lines.Length; i++)
            {
                var parts = CsvParser.ParseLine(lines[i]);
                if (parts.Length >= 2)
                    states[parts[0].Trim()] = parts[1].Trim();
            }
        }

        bool StateKnown(string service) => states.ContainsKey(service);
        bool Running(string service) =>
            states.TryGetValue(service, out string? status) &&
            status.Equals("Running", StringComparison.OrdinalIgnoreCase);

        void SkipGroup(string relative, string name, string service)
        {
            string reason = StateKnown(service)
                ? $"{service} 未运行，相关 netsh 上下文会产生无意义的 exit 1，因此已条件跳过。"
                : $"{service} 状态无法确认；为避免把缺失功能误报为网络故障，已条件跳过。";
            WriteText(root, relative, reason);
            records.Add(new DiagnosticStepRecord
            {
                Name = name,
                File = relative,
                Status = "SKIP",
                ExitCode = 0,
                Error = reason
            });
        }

        if (Running("WlanSvc"))
        {
            records.Add(RunNativeStep(root, "02-adapters/wlan-interfaces.txt", "收集当前 Wi-Fi 连接",
                "netsh.exe", "wlan show interfaces", 15000, cancellationToken));
            records.Add(RunNativeStep(root, "02-adapters/wlan-drivers.txt", "收集 Wi-Fi 驱动能力",
                "netsh.exe", "wlan show drivers", 15000, cancellationToken));
            records.Add(RunNativeStep(root, "02-adapters/wlan-settings.txt", "收集 Wi-Fi 全局设置",
                "netsh.exe", "wlan show settings", 10000, cancellationToken));
            records.Add(RunNativeStep(root, "02-adapters/wlan-profiles.txt", "列出 Wi-Fi 配置文件（不含密钥）",
                "netsh.exe", "wlan show profiles", 10000, cancellationToken));
        }
        else
        {
            SkipGroup("02-adapters/wlan-skipped.txt", "Wi-Fi netsh 采集", "WlanSvc");
        }

        if (Running("dot3svc"))
        {
            records.Add(RunNativeStep(root, "02-adapters/lan-interfaces.txt", "收集有线 802.1X 接口状态",
                "netsh.exe", "lan show interfaces", 10000, cancellationToken));
            records.Add(RunNativeStep(root, "02-adapters/lan-settings.txt", "收集有线 802.1X 全局设置",
                "netsh.exe", "lan show settings", 10000, cancellationToken));
            records.Add(RunNativeStep(root, "02-adapters/lan-profiles.txt", "列出有线 802.1X 配置文件",
                "netsh.exe", "lan show profiles", 10000, cancellationToken));
        }
        else
        {
            SkipGroup("02-adapters/lan-skipped.txt", "有线 802.1X netsh 采集", "dot3svc");
        }

        if (Running("WwanSvc"))
        {
            records.Add(RunNativeStep(root, "02-adapters/mbn-interfaces.txt", "收集蜂窝/WWAN 接口",
                "netsh.exe", "mbn show interfaces", 10000, cancellationToken));
        }
        else
        {
            SkipGroup("02-adapters/mbn-skipped.txt", "WWAN/MBN netsh 采集", "WwanSvc");
        }

        return records;
    }

    private static List<DiagnosticStepRecord> CollectWfpSnapshot(string root, CancellationToken cancellationToken)
    {
        EnsureDirectory(root, "07-firewall");

        if (!IsAdministrator())
        {
            const string message = "当前进程不是管理员权限，跳过 WFP state/filters 导出。";
            WriteText(root, "07-firewall/wfp-skipped.txt", message);
            return new List<DiagnosticStepRecord>
            {
                new()
                {
                    Name = "导出 WFP 状态",
                    File = "07-firewall/wfp-skipped.txt",
                    Status = "SKIP",
                    ExitCode = 0,
                    Error = message
                }
            };
        }

        var jobs = new[]
        {
            (Name: "WFP state", Relative: "07-firewall/wfp-state.xml", ArgsPrefix: "wfp show state"),
            (Name: "WFP filters", Relative: "07-firewall/wfp-filters.xml", ArgsPrefix: "wfp show filters verbose=on"),
            (Name: "WFP system ports", Relative: "07-firewall/wfp-sysports.xml", ArgsPrefix: "wfp show sysports")
        };

        DiagnosticStepRecord RunOne((string Name, string Relative, string ArgsPrefix) job)
        {
            string path = Path.Combine(root, job.Relative.Replace('/', Path.DirectorySeparatorChar));
            var sw = Stopwatch.StartNew();
            string args = $"{job.ArgsPrefix} file=\"{path}\"";
            string output = ProcessRunner.RunNative("netsh.exe", args, out string error, out int exitCode, 45000, cancellationToken);
            sw.Stop();

            bool hasFile = File.Exists(path) && new FileInfo(path).Length > 0;
            string status = exitCode != 0 ? "FAIL" : hasFile ? "OK" : "WARN";
            string control = $"Command: netsh {args}\r\nExitCode: {exitCode}\r\nDuration: {sw.Elapsed.TotalSeconds:F2}s\r\n" +
                             $"Output file: {path}\r\nExists: {hasFile}\r\n\r\n{output}\r\n{error}";
            WriteText(root, job.Relative + ".log.txt", control);

            return new DiagnosticStepRecord
            {
                Name = $"导出 {job.Name}",
                File = job.Relative,
                Status = status,
                ExitCode = exitCode,
                DurationMs = sw.ElapsedMilliseconds,
                Error = status == "OK" ? "" : (string.IsNullOrWhiteSpace(error) ? "WFP 输出文件未生成或为空" : error)
            };
        }

        // 只读查询彼此独立；并发执行把最坏等待从 3×45 秒压到约 45 秒。
        var tasks = jobs.Select(job => Task.Run(() => RunOne(job), cancellationToken)).ToArray();
        return Task.WhenAll(tasks).GetAwaiter().GetResult().ToList();
    }

    private static List<DiagnosticStepRecord> RunConditionalTraceroutes(
        string root,
        List<PingProbeResult> pings,
        CancellationToken cancellationToken)
    {
        bool publicIpv4Responded = pings.Any(p =>
            p.Kind.StartsWith("Public IPv4", StringComparison.Ordinal) && p.Received > 0);
        bool publicIpv6Responded = pings.Any(p =>
            p.Kind.StartsWith("Public IPv6", StringComparison.Ordinal) && p.Received > 0);

        // Do not require a gateway object: PPPoE/on-link/default-route implementations can
        // have a usable path without exposing a conventional next-hop in GatewayAddresses.
        bool tryIpv4 = publicIpv4Responded || HasUsableIpv4Address();
        bool tryIpv6 = publicIpv6Responded || HasUsableGlobalIpv6Address();

        var targets = new List<(string Target, string File, string Name, string FamilyArg)>();
        if (tryIpv4)
        {
            targets.Add(("223.5.5.5",
                "05-connectivity/traceroute-223.5.5.5.txt",
                "IPv4 Traceroute 到阿里 DNS 223.5.5.5",
                "-4"));
            targets.Add(("1.1.1.1",
                "05-connectivity/traceroute-1.1.1.1.txt",
                "IPv4 Traceroute 到 1.1.1.1",
                "-4"));
        }
        else
        {
            WriteText(root, "05-connectivity/traceroute-ipv4-skipped.txt",
                "跳过 IPv4 Traceroute：未检测到可用非 APIPA IPv4 地址，且公共 IPv4 Ping 无响应。");
        }

        if (tryIpv6)
        {
            targets.Add(("2400:3200::1",
                "05-connectivity/traceroute-ipv6-2400-3200--1.txt",
                "IPv6 Traceroute 到阿里 DNS 2400:3200::1",
                "-6"));
        }
        else
        {
            WriteText(root, "05-connectivity/traceroute-ipv6-skipped.txt",
                "跳过 IPv6 Traceroute：未检测到 2000::/3 全局单播 IPv6 地址，且公共 IPv6 Ping 无响应。");
        }

        if (targets.Count == 0)
        {
            const string reason = "IPv4/IPv6 均无可用路径候选，已跳过公网 Traceroute。";
            return new List<DiagnosticStepRecord>
            {
                new()
                {
                    Name = "公网 Traceroute",
                    File = "05-connectivity/traceroute-ipv4-skipped.txt",
                    Status = "SKIP",
                    ExitCode = 0,
                    Error = reason
                }
            };
        }

        // -d avoids reverse-DNS per hop; bounded hop/wait values keep broken links from
        // dominating the diagnostic runtime.
        var tasks = targets.Select(t => Task.Run(() =>
            RunNativeStep(root, t.File, t.Name, "tracert.exe",
                $"{t.FamilyArg} -d -h 12 -w 400 {t.Target}", 20000, cancellationToken),
            cancellationToken)).ToArray();

        return Task.WhenAll(tasks).GetAwaiter().GetResult().ToList();
    }

    private static bool HasUsableIpv4Address()
    {
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up ||
                ni.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                continue;

            try
            {
                bool usable = ni.GetIPProperties().UnicastAddresses.Any(a =>
                {
                    if (a.Address.AddressFamily != AddressFamily.InterNetwork ||
                        IPAddress.IsLoopback(a.Address))
                        return false;

                    byte[] b = a.Address.GetAddressBytes();
                    return !(b.Length == 4 && b[0] == 169 && b[1] == 254);
                });

                if (usable)
                    return true;
            }
            catch { }
        }
        return false;
    }

    private static bool HasUsableGlobalIpv6Address()
    {
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up ||
                ni.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                continue;

            try
            {
                if (ni.GetIPProperties().UnicastAddresses.Any(a => IsGlobalUnicastIpv6(a.Address)))
                    return true;
            }
            catch { }
        }
        return false;
    }

    private static void WriteCommandResult(
        string root, string relative, string title, string command, string output, string error, int exitCode, TimeSpan duration,
        string? extraHeader = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# {title}");
        sb.AppendLine($"# Collected: {DateTimeOffset.Now:O}");
        sb.AppendLine($"# Command: {command}");
        sb.AppendLine($"# ExitCode: {exitCode}");
        sb.AppendLine($"# Duration: {duration.TotalSeconds:F2}s");
        if (!string.IsNullOrWhiteSpace(extraHeader))
            sb.AppendLine($"# {extraHeader}");
        sb.AppendLine();
        if (!string.IsNullOrWhiteSpace(output))
            sb.AppendLine(output.TrimEnd());
        if (!string.IsNullOrWhiteSpace(error))
        {
            sb.AppendLine();
            sb.AppendLine("=== STDERR / ERROR ===");
            sb.AppendLine(error.TrimEnd());
        }
        WriteText(root, relative, sb.ToString());
    }

    internal static bool IsGlobalUnicastIpv6(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetworkV6 ||
            IPAddress.IsLoopback(address) ||
            address.IsIPv6LinkLocal ||
            address.IsIPv6Multicast)
            return false;

        // RFC 4291 global-unicast space is 2000::/3.
        // This deliberately excludes ULA fc00::/7 and obsolete site-local ranges.
        byte[] bytes = address.GetAddressBytes();
        return bytes.Length == 16 && (bytes[0] & 0xE0) == 0x20;
    }

    private static bool IsStepError(string status)
        => status is "WARN" or "FAIL";

    internal static string ClassifyStep(
        int exitCode,
        string error,
        string output,
        int powerShellErrorCount = 0)
    {
        if (exitCode != 0)
            return "FAIL";
        if (!string.IsNullOrWhiteSpace(error) || powerShellErrorCount > 0)
            return "WARN";
        return string.IsNullOrWhiteSpace(output) ? "EMPTY" : "OK";
    }

    private static int ExtractPowerShellErrorCount(ref string output)
    {
        const string prefix = "__WNM_ERROR_COUNT=";
        int count = 0;
        var kept = new List<string>();

        foreach (string line in (output ?? "").Split(new[] { "\r\n", "\n" }, StringSplitOptions.None))
        {
            string trimmed = line.Trim();
            if (trimmed.StartsWith(prefix, StringComparison.Ordinal) &&
                int.TryParse(trimmed[prefix.Length..], out int parsed))
            {
                count = parsed;
                continue;
            }
            kept.Add(line);
        }

        output = string.Join(Environment.NewLine, kept).TrimEnd();
        return count;
    }

    private static void WriteHealthSnapshot(string root, List<NetworkHealthItem> items)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Risk\tCategory\tName\tStatus\tDetail");
        foreach (var i in items)
            sb.AppendLine($"{i.Risk}\t{EscapeTsv(i.Category)}\t{EscapeTsv(i.Name)}\t{EscapeTsv(i.Status)}\t{EscapeTsv(i.Detail)}");
        WriteText(root, "00-summary/network-health.tsv", sb.ToString());
    }

    private static List<TrafficSnapshot> TakeTrafficSnapshot()
    {
        var result = new List<TrafficSnapshot>();
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up ||
                ni.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                continue;

            try
            {
                var s = ni.GetIPStatistics();
                result.Add(new TrafficSnapshot
                {
                    Id = ni.Id,
                    Name = ni.Name,
                    Speed = ni.Speed,
                    BytesReceived = s.BytesReceived,
                    BytesSent = s.BytesSent,
                    UnicastReceived = s.UnicastPacketsReceived,
                    UnicastSent = s.UnicastPacketsSent,
                    NonUnicastReceived = s.NonUnicastPacketsReceived,
                    NonUnicastSent = s.NonUnicastPacketsSent,
                    IncomingErrors = s.IncomingPacketsWithErrors,
                    OutgoingErrors = s.OutgoingPacketsWithErrors,
                    IncomingDiscarded = s.IncomingPacketsDiscarded,
                    OutgoingDiscarded = s.OutgoingPacketsDiscarded
                });
            }
            catch { }
        }
        return result;
    }

    private static List<TrafficDelta> CaptureTrafficSample(string root, int seconds, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var before = TakeTrafficSnapshot();
        if (cancellationToken.WaitHandle.WaitOne(TimeSpan.FromSeconds(seconds)))
            throw new OperationCanceledException(cancellationToken);
        var after = TakeTrafficSnapshot();
        var list = new List<TrafficDelta>();
        var sb = new StringBuilder();
        sb.AppendLine("Adapter\tRxMbps\tTxMbps\tRxPackets/s\tTxPackets/s\tNonUnicastRx/s\tErrorsDelta\tDiscardsDelta");

        foreach (var a in after)
        {
            var b = before.FirstOrDefault(x => x.Id == a.Id);
            if (b == null) continue;

            long rxPackets = Math.Max(0, (a.UnicastReceived + a.NonUnicastReceived) - (b.UnicastReceived + b.NonUnicastReceived));
            long txPackets = Math.Max(0, (a.UnicastSent + a.NonUnicastSent) - (b.UnicastSent + b.NonUnicastSent));
            long nonUnicast = Math.Max(0, a.NonUnicastReceived - b.NonUnicastReceived);
            long errors = Math.Max(0, (a.IncomingErrors + a.OutgoingErrors) - (b.IncomingErrors + b.OutgoingErrors));
            long discards = Math.Max(0, (a.IncomingDiscarded + a.OutgoingDiscarded) - (b.IncomingDiscarded + b.OutgoingDiscarded));

            var d = new TrafficDelta
            {
                Name = a.Name,
                RxMbps = Math.Max(0, a.BytesReceived - b.BytesReceived) * 8.0 / seconds / 1_000_000,
                TxMbps = Math.Max(0, a.BytesSent - b.BytesSent) * 8.0 / seconds / 1_000_000,
                RxPacketsPerSecond = rxPackets / (double)seconds,
                TxPacketsPerSecond = txPackets / (double)seconds,
                NonUnicastRxPerSecond = nonUnicast / (double)seconds,
                ErrorDelta = errors,
                DiscardDelta = discards
            };
            list.Add(d);
            sb.AppendLine($"{EscapeTsv(d.Name)}\t{d.RxMbps:F3}\t{d.TxMbps:F3}\t{d.RxPacketsPerSecond:F1}\t{d.TxPacketsPerSecond:F1}\t{d.NonUnicastRxPerSecond:F1}\t{errors}\t{discards}");
        }

        WriteText(root, "02-adapters/statistics-sample.tsv", sb.ToString());
        return list;
    }

    private static List<PingProbeResult> RunPingProbes(string root, List<string> findings, ref int warningCount, CancellationToken cancellationToken)
    {
        var probes = new List<(string target, string kind)>();
        var gateways = NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .SelectMany(n =>
            {
                try { return n.GetIPProperties().GatewayAddresses.Select(g => g.Address.ToString()); }
                catch { return Array.Empty<string>(); }
            })
            .Where(s => !string.IsNullOrWhiteSpace(s) && s != "0.0.0.0" && s != "::")
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(6)
            .ToList();

        probes.AddRange(gateways.Select(g => (g, "Gateway")));
        probes.Add(("223.5.5.5", "Public IPv4 / AliDNS"));
        probes.Add(("119.29.29.29", "Public IPv4 / DNSPod"));
        probes.Add(("1.1.1.1", "Public IPv4 / Cloudflare"));
        probes.Add(("8.8.8.8", "Public IPv4 / Google"));
        probes.Add(("www.baidu.com", "Domain / China"));
        probes.Add(("www.qq.com", "Domain / China"));
        probes.Add(("www.microsoft.com", "Domain / Global"));

        bool hasGlobalV6 = NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up)
            .Any(n =>
            {
                try
                {
                    return n.GetIPProperties().UnicastAddresses.Any(a =>
                        IsGlobalUnicastIpv6(a.Address));
                }
                catch { return false; }
            });

        if (hasGlobalV6)
        {
            probes.Add(("2400:3200::1", "Public IPv6 / AliDNS"));
            probes.Add(("2606:4700:4700::1111", "Public IPv6 / Cloudflare"));
        }

        var pingTasks = probes.Distinct()
            .Select(p => Task.Run(() => PingTarget(p.target, p.kind, 5, 900, cancellationToken), cancellationToken))
            .ToArray();
        var results = Task.WhenAll(pingTasks).GetAwaiter().GetResult().ToList();

        var sb = new StringBuilder();
        sb.AppendLine("Target\tKind\tResolvedAddress\tDnsStatus\tRouteSource\tRouteInterfaceIndex\tRouteInterface\tNextHop\tRoutePrefix\tRouteMetric\tInterfaceMetric\tEffectiveMetric\tSent\tReceived\tLoss%\tMinMs\tAvgMs\tMaxMs\tError");
        foreach (var r in results)
        {
            string loss = double.IsNaN(r.LossPercent) ? "" : r.LossPercent.ToString("F1");
            var route = r.Route;
            sb.AppendLine(
                $"{EscapeTsv(r.Target)}\t{EscapeTsv(r.Kind)}\t{EscapeTsv(r.ResolvedAddress)}\t{EscapeTsv(r.DnsStatus)}\t" +
                $"{EscapeTsv(route?.BestSourceAddress ?? "")}\t{(route?.InterfaceIndex.ToString() ?? "")}\t{EscapeTsv(route?.InterfaceName ?? "")}\t" +
                $"{EscapeTsv(route?.NextHop ?? "")}\t{EscapeTsv(route?.DestinationPrefix ?? "")}\t{(route?.Success == true ? route.RouteMetric.ToString() : "")}\t" +
                $"{(route?.InterfaceMetric?.ToString() ?? "")}\t{(route?.EffectiveMetric?.ToString() ?? "")}\t" +
                $"{r.Sent}\t{r.Received}\t{loss}\t{r.MinMs}\t{r.AvgMs:F1}\t{r.MaxMs}\t{EscapeTsv(r.Error)}");
        }
        WriteText(root, "05-connectivity/ping-tests.tsv", sb.ToString());

        foreach (var g in results.Where(r => r.Kind == "Gateway" && r.Received > 0 && r.LossPercent >= 20))
        {
            findings.Add($"[警告] 网关 {g.Target} 可达但丢包 {g.LossPercent:F0}%，本地链路质量异常。");
            warningCount++;
        }

        return results;
    }

    private static PingProbeResult PingTarget(string target, string kind, int count, int timeoutMs, CancellationToken cancellationToken)
    {
        var result = new PingProbeResult { Target = target, Kind = kind };
        var times = new List<long>();

        try
        {
            string address = target;
            if (!IPAddress.TryParse(target, out _))
            {
                IPAddress[] addrs;
                try
                {
                    addrs = ResolveHostWithTimeout(target, 4000, cancellationToken);
                    result.DnsStatus = "OK";
                }
                catch (TimeoutException ex)
                {
                    result.DnsStatus = "Timeout";
                    result.Error = ex.Message;
                    return result;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    result.DnsStatus = "Error";
                    result.Error = ex.GetBaseException().Message;
                    return result;
                }

                result.ResolvedAddress = string.Join(",", addrs.Select(a => a.ToString()).Take(6));
                var preferred = addrs.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? addrs.FirstOrDefault();
                if (preferred == null)
                {
                    result.DnsStatus = "NoAddress";
                    result.Error = "DNS returned no address";
                    return result;
                }
                address = preferred.ToString();
            }
            else
            {
                result.ResolvedAddress = target;
            }

            if (IPAddress.TryParse(address, out var routeDestination))
            {
                try { result.Route = RouteSelectionService.Lookup(routeDestination); }
                catch (Exception ex)
                {
                    result.Route = new RouteSelectionInfo
                    {
                        Success = false,
                        LookupStage = "managed wrapper",
                        Error = ex.Message,
                        Destination = routeDestination.ToString(),
                        AddressFamily = routeDestination.AddressFamily == AddressFamily.InterNetwork ? "IPv4" : "IPv6"
                    };
                }
            }

            result.Sent = count;
            using var ping = new Ping();
            for (int i = 0; i < count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var reply = ping.Send(address, timeoutMs);
                    if (reply?.Status == IPStatus.Success)
                    {
                        result.Received++;
                        times.Add(reply.RoundtripTime);
                    }
                }
                catch (Exception ex)
                {
                    if (string.IsNullOrWhiteSpace(result.Error))
                        result.Error = ex.Message;
                }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            result.Error = ex.Message;
        }

        if (times.Count > 0)
        {
            result.MinMs = times.Min();
            result.MaxMs = times.Max();
            result.AvgMs = times.Average();
        }
        return result;
    }

    private static List<HttpProbeResult> RunHttpProbes(string root, CancellationToken cancellationToken)
    {
        var urls = new[]
        {
            "http://www.msftconnecttest.com/connecttest.txt",
            "https://www.baidu.com/",
            "https://www.microsoft.com/"
        };

        var tasks = (from useProxy in new[] { false, true }
                     from url in urls
                     select Task.Run(() => HttpProbe(url, useProxy, cancellationToken), cancellationToken)).ToArray();
        var results = Task.WhenAll(tasks).GetAwaiter().GetResult().ToList();

        var sb = new StringBuilder();
        sb.AppendLine("Mode\tURL\tResponseReceived\tSuccess\tStatusCode\tDurationMs\tTransportLocal\tActualLocalInterfaceIndex\tActualLocalInterface\tTransportRemote\tRouteSource\tRouteInterfaceIndex\tRouteInterface\tNextHop\tRoutePrefix\tRouteMetric\tInterfaceMetric\tEffectiveMetric\tDetail");
        foreach (var r in results)
        {
            var route = r.Route;
            sb.AppendLine(
                $"{r.Mode}\t{EscapeTsv(r.Url)}\t{r.ResponseReceived}\t{r.Success}\t{r.StatusCode}\t{r.DurationMs}\t" +
                $"{EscapeTsv(r.TransportLocalEndpoint)}\t{(r.ActualLocalInterfaceIndex?.ToString() ?? "")}\t{EscapeTsv(r.ActualLocalInterface)}\t{EscapeTsv(r.TransportRemoteEndpoint)}\t{EscapeTsv(route?.BestSourceAddress ?? "")}\t" +
                $"{(route?.InterfaceIndex.ToString() ?? "")}\t{EscapeTsv(route?.InterfaceName ?? "")}\t{EscapeTsv(route?.NextHop ?? "")}\t" +
                $"{EscapeTsv(route?.DestinationPrefix ?? "")}\t{(route?.Success == true ? route.RouteMetric.ToString() : "")}\t" +
                $"{(route?.InterfaceMetric?.ToString() ?? "")}\t{(route?.EffectiveMetric?.ToString() ?? "")}\t{EscapeTsv(r.Detail)}");
        }
        WriteText(root, "05-connectivity/http-tests.tsv", sb.ToString());
        return results;
    }

    internal static HttpProbeResult HttpProbe(string url, bool useProxy, CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        var r = new HttpProbeResult
        {
            Url = url,
            Mode = useProxy ? "System proxy/default" : "Direct (proxy disabled)"
        };

        try
        {
            using var handler = new SocketsHttpHandler
            {
                UseProxy = useProxy,
                // Keep redirects visible: captive portals often reveal themselves as 30x here.
                AllowAutoRedirect = false
            };

            // Record the actual TCP transport selected by HttpClient. For direct requests this
            // is the origin endpoint; with a system proxy it is normally the proxy transport.
            // This avoids claiming that the route to the origin is the route actually used by
            // a proxied request.
            handler.ConnectCallback = async (context, token) =>
            {
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
                try
                {
                    await socket.ConnectAsync(context.DnsEndPoint, token).ConfigureAwait(false);

                    if (socket.LocalEndPoint is IPEndPoint local)
                    {
                        IPAddress localAddress = RouteSelectionService.NormalizeAddress(local.Address);
                        r.TransportLocalEndpoint = new IPEndPoint(localAddress, local.Port).ToString();

                        var localInterface = RouteSelectionService.FindInterfaceForLocalAddress(localAddress);
                        if (localInterface != null)
                        {
                            r.ActualLocalInterface = localInterface.Display;
                            r.ActualLocalInterfaceIndex = localInterface.InterfaceIndex;
                        }
                    }

                    if (socket.RemoteEndPoint is IPEndPoint remote)
                    {
                        IPAddress remoteAddress = RouteSelectionService.NormalizeAddress(remote.Address);
                        r.TransportRemoteEndpoint = new IPEndPoint(remoteAddress, remote.Port).ToString();
                        try { r.Route = RouteSelectionService.Lookup(remoteAddress); }
                        catch (Exception ex)
                        {
                            r.Route = new RouteSelectionInfo
                            {
                                Success = false,
                                LookupStage = "managed wrapper",
                                Error = ex.Message,
                                Destination = remoteAddress.ToString(),
                                AddressFamily = remoteAddress.AddressFamily == AddressFamily.InterNetwork ? "IPv4" : "IPv6"
                            };
                        }
                    }

                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            };

            using var client = new HttpClient(handler);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(7));
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            using var response = client.Send(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token);

            r.ResponseReceived = true;
            r.StatusCode = (int)response.StatusCode;
            bool ordinarySuccess = r.StatusCode >= 200 && r.StatusCode < 400;

            if (url.Contains("msftconnecttest.com/connecttest.txt", StringComparison.OrdinalIgnoreCase))
            {
                string body = response.Content.ReadAsStringAsync(timeoutCts.Token).GetAwaiter().GetResult();
                bool expectedBody = r.StatusCode == 200 &&
                    string.Equals(body.Trim(), "Microsoft Connect Test", StringComparison.Ordinal);
                r.Success = expectedBody;
                if (!expectedBody)
                {
                    string location = response.Headers.Location?.ToString() ?? "";
                    r.Detail = $"NCSI expected HTTP 200 + Microsoft Connect Test; got HTTP {r.StatusCode}" +
                               (string.IsNullOrWhiteSpace(location) ? "" : $", Location={location}");
                }
                else
                {
                    r.Detail = "NCSI content matched";
                }
            }
            else
            {
                r.Success = ordinarySuccess;
                string location = response.Headers.Location?.ToString() ?? "";
                r.Detail = (response.ReasonPhrase ?? "") +
                           (string.IsNullOrWhiteSpace(location) ? "" : $"; Location={location}");
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            r.Detail = "HTTP probe timed out after 7 seconds";
        }
        catch (Exception ex)
        {
            r.Detail = ex.GetBaseException().Message;
        }
        finally
        {
            sw.Stop();
            r.DurationMs = sw.ElapsedMilliseconds;
        }
        return r;
    }

    private static List<DiagnosticStepRecord> RunCustomTargetDiagnostics(
        string root,
        DiagnosticBundleOptions options,
        List<PingProbeResult> pingResults,
        List<HttpProbeResult> httpResults,
        List<string> findings,
        ref int warningCount,
        CancellationToken cancellationToken)
    {
        var records = new List<DiagnosticStepRecord>();
        string raw = (options.CustomTarget ?? "").Trim();
        if (string.IsNullOrWhiteSpace(raw))
            return records;

        string host = raw;
        int port = options.CustomPort is > 0 and <= 65535 ? options.CustomPort.Value : 443;
        string? url = null;

        if (Uri.TryCreate(raw, UriKind.Absolute, out var uri) &&
            (uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
             uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
        {
            host = uri.Host;
            port = uri.IsDefaultPort
                ? (uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ? 443 : 80)
                : uri.Port;
            url = uri.ToString();
        }
        else if (host.StartsWith("[", StringComparison.Ordinal) &&
                 host.EndsWith("]", StringComparison.Ordinal))
        {
            host = host[1..^1];
        }

        var sw = Stopwatch.StartNew();
        var ping = PingTarget(host, "Custom target", 3, 900, cancellationToken);
        pingResults.Add(ping);

        IPAddress? endpointAddress = null;
        if (IPAddress.TryParse(host, out var literal))
        {
            endpointAddress = literal;
        }
        else if (!string.IsNullOrWhiteSpace(ping.ResolvedAddress))
        {
            endpointAddress = ping.ResolvedAddress
                .Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(s => IPAddress.TryParse(s.Trim(), out var ip) ? ip : null)
                .FirstOrDefault(ip => ip != null);
        }

        bool tcpAttempted = endpointAddress != null;
        bool tcpConnected = false;
        string tcpDetail = "";
        string tcpLocalEndpoint = "";
        string tcpRemoteEndpoint = "";
        string tcpActualLocalInterface = "";
        uint? tcpActualLocalInterfaceIndex = null;
        RouteSelectionInfo? tcpRoute = null;
        long tcpMs = 0;

        if (endpointAddress != null)
        {
            try { tcpRoute = RouteSelectionService.Lookup(endpointAddress); }
            catch (Exception ex)
            {
                tcpRoute = new RouteSelectionInfo
                {
                    Success = false,
                    LookupStage = "managed wrapper",
                    Error = ex.Message,
                    Destination = endpointAddress.ToString(),
                    AddressFamily = endpointAddress.AddressFamily == AddressFamily.InterNetwork ? "IPv4" : "IPv6"
                };
            }

            var tcpSw = Stopwatch.StartNew();
            try
            {
                using var tcp = new TcpClient(endpointAddress.AddressFamily);
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(4));
                tcp.ConnectAsync(endpointAddress, port, timeoutCts.Token).AsTask().GetAwaiter().GetResult();
                tcpConnected = tcp.Connected;
                if (tcp.Client.LocalEndPoint is IPEndPoint local)
                {
                    IPAddress localAddress = RouteSelectionService.NormalizeAddress(local.Address);
                    tcpLocalEndpoint = new IPEndPoint(localAddress, local.Port).ToString();
                    var localInterface = RouteSelectionService.FindInterfaceForLocalAddress(localAddress);
                    if (localInterface != null)
                    {
                        tcpActualLocalInterface = localInterface.Display;
                        tcpActualLocalInterfaceIndex = localInterface.InterfaceIndex;
                    }
                }
                if (tcp.Client.RemoteEndPoint is IPEndPoint remote)
                {
                    IPAddress remoteAddress = RouteSelectionService.NormalizeAddress(remote.Address);
                    tcpRemoteEndpoint = new IPEndPoint(remoteAddress, remote.Port).ToString();
                }
                tcpDetail = tcpConnected ? "Connected" : "Connect returned without an established socket";
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                tcpDetail = "TCP connect timed out after 4 seconds";
            }
            catch (Exception ex)
            {
                tcpDetail = ex.GetBaseException().Message;
            }
            finally
            {
                tcpSw.Stop();
                tcpMs = tcpSw.ElapsedMilliseconds;
            }
        }
        else
        {
            tcpDetail = "Skipped because the target did not resolve to an IP address.";
        }

        HttpProbeResult? customDirect = null;
        HttpProbeResult? customProxy = null;
        if (url != null)
        {
            customDirect = HttpProbe(url, useProxy: false, cancellationToken);
            customProxy = HttpProbe(url, useProxy: true, cancellationToken);
            httpResults.Add(customDirect);
            httpResults.Add(customProxy);

            if (!customDirect.ResponseReceived && !customProxy.ResponseReceived && tcpConnected)
            {
                findings.Add($"[警告] 用户指定目标 {host}:{port} TCP 可连接，但 URL {url} 的直连和系统代理 HTTP(S) 均未收到响应：重点检查 TLS、HTTP、SNI、证书或应用层过滤。");
                warningCount++;
            }
        }

        var sb = new StringBuilder();
        sb.AppendLine("# 用户指定故障目标");
        sb.AppendLine($"Input: {raw}");
        sb.AppendLine($"Host: {host}");
        sb.AppendLine($"Port: {port}");
        sb.AppendLine($"DNS status: {(string.IsNullOrWhiteSpace(ping.DnsStatus) ? "literal IP / not required" : ping.DnsStatus)}");
        sb.AppendLine($"Resolved addresses: {ping.ResolvedAddress}");
        sb.AppendLine($"Ping: {(ping.Sent <= 0 ? "not sent" : $"{ping.Received}/{ping.Sent}, loss {(double.IsNaN(ping.LossPercent) ? "unknown" : $"{ping.LossPercent:F0}%")}")}");
        sb.AppendLine($"TCP attempted: {tcpAttempted}");
        sb.AppendLine($"TCP endpoint: {(endpointAddress == null ? "-" : endpointAddress.ToString())}:{port}");
        sb.AppendLine($"TCP connected: {tcpConnected}");
        sb.AppendLine($"TCP actual local endpoint: {(string.IsNullOrWhiteSpace(tcpLocalEndpoint) ? "-" : tcpLocalEndpoint)}");
        sb.AppendLine($"TCP actual local interface: {(string.IsNullOrWhiteSpace(tcpActualLocalInterface) ? "-" : tcpActualLocalInterface)}");
        sb.AppendLine($"TCP actual local interface index: {(tcpActualLocalInterfaceIndex?.ToString() ?? "-")}");
        sb.AppendLine($"TCP actual remote endpoint: {(string.IsNullOrWhiteSpace(tcpRemoteEndpoint) ? "-" : tcpRemoteEndpoint)}");
        sb.AppendLine($"TCP duration: {tcpMs} ms");
        sb.AppendLine($"TCP detail: {tcpDetail}");
        AppendRouteSelection(sb, "TCP route lookup", tcpRoute);
        if (url != null)
        {
            sb.AppendLine($"URL: {url}");
            if (customDirect != null)
            {
                sb.AppendLine($"HTTP direct: response={customDirect.ResponseReceived}, status={customDirect.StatusCode}, success={customDirect.Success}, detail={customDirect.Detail}");
                sb.AppendLine($"HTTP direct transport: {customDirect.TransportLocalEndpoint} -> {customDirect.TransportRemoteEndpoint}");
                sb.AppendLine($"HTTP direct actual local interface: {customDirect.ActualLocalInterface}");
                AppendRouteSelection(sb, "HTTP direct transport route", customDirect.Route);
            }
            if (customProxy != null)
            {
                sb.AppendLine($"HTTP system-proxy: response={customProxy.ResponseReceived}, status={customProxy.StatusCode}, success={customProxy.Success}, detail={customProxy.Detail}");
                sb.AppendLine($"HTTP system-proxy transport: {customProxy.TransportLocalEndpoint} -> {customProxy.TransportRemoteEndpoint}");
                sb.AppendLine($"HTTP system-proxy actual local interface: {customProxy.ActualLocalInterface}");
                AppendRouteSelection(sb, "HTTP proxy/default transport route", customProxy.Route);
            }
        }

        WriteText(root, "05-connectivity/custom-target.txt", sb.ToString());
        sw.Stop();

        records.Add(new DiagnosticStepRecord
        {
            Name = "用户指定目标 DNS/Ping/TCP/HTTP 探测",
            File = "05-connectivity/custom-target.txt",
            Status = "OK",
            ExitCode = 0,
            DurationMs = sw.ElapsedMilliseconds
        });

        if (endpointAddress == null)
        {
            string reason = ping.DnsStatus == "Timeout" ? "DNS 解析超时" : "未获得可用 IP 地址";
            findings.Add($"[警告] 用户指定目标 {raw}：{reason}，因此未执行 TCP/Traceroute。");
            warningCount++;

            WriteText(root, "05-connectivity/custom-target-traceroute-skipped.txt",
                $"Skipped: {reason}. Input={raw}");
            records.Add(new DiagnosticStepRecord
            {
                Name = "用户指定目标 Traceroute",
                File = "05-connectivity/custom-target-traceroute-skipped.txt",
                Status = "SKIP",
                ExitCode = 0,
                Error = reason
            });
            return records;
        }

        if (!tcpConnected)
        {
            findings.Add($"[警告] 用户指定目标 {host} ({endpointAddress}):{port} TCP 连接失败：{tcpDetail}");
            warningCount++;
        }
        else
        {
            findings.Add($"[提示] 用户指定目标 {host} ({endpointAddress}):{port} TCP 可连接（{tcpMs} ms）。");
        }

        string familyArg = endpointAddress.AddressFamily == AddressFamily.InterNetworkV6 ? "-6" : "-4";
        records.Add(RunNativeStep(
            root,
            "05-connectivity/custom-target-traceroute.txt",
            $"用户指定目标 Traceroute {endpointAddress}",
            "tracert.exe",
            $"{familyArg} -d -h 12 -w 400 {endpointAddress}",
            20000,
            cancellationToken));

        return records;
    }

    private static void AppendRouteSelection(StringBuilder sb, string label, RouteSelectionInfo? route)
    {
        sb.AppendLine($"=== {label} ===");
        if (route == null)
        {
            sb.AppendLine("Route lookup: unavailable");
            return;
        }

        sb.AppendLine($"Route lookup success: {route.Success}");
        sb.AppendLine($"Destination: {route.Destination}");
        sb.AppendLine($"Best source: {route.BestSourceAddress}");
        sb.AppendLine($"Interface: {route.InterfaceDisplay}");
        if (!string.IsNullOrWhiteSpace(route.InterfaceDescription))
            sb.AppendLine($"Interface description: {route.InterfaceDescription}");
        sb.AppendLine($"Next hop: {(string.IsNullOrWhiteSpace(route.NextHop) ? "on-link / unspecified" : route.NextHop)}");
        sb.AppendLine($"Destination prefix: {route.DestinationPrefix}");
        sb.AppendLine($"Route metric: {(route.Success ? route.RouteMetric.ToString() : "-")}");
        sb.AppendLine($"Interface metric: {(route.InterfaceMetric?.ToString() ?? "-")}");
        sb.AppendLine($"Effective metric: {(route.EffectiveMetric?.ToString() ?? "-")}");
        if (!string.IsNullOrWhiteSpace(route.Error))
            sb.AppendLine($"Route lookup note/error: {route.Error}");
    }

    private static IPAddress[] ResolveHostWithTimeout(string host, int timeoutMs, CancellationToken cancellationToken = default)
    {
        var task = Dns.GetHostAddressesAsync(host);
        if (!task.Wait(timeoutMs, cancellationToken))
            throw new TimeoutException($"DNS resolution timed out after {timeoutMs} ms: {host}");
        return task.GetAwaiter().GetResult();
    }

    private static DiagnosticStepRecord WriteRouteAttribution(
        string root,
        List<PingProbeResult> pingResults,
        List<HttpProbeResult> httpResults)
    {
        const string relative = "05-connectivity/route-attribution.tsv";
        var sb = new StringBuilder();
        sb.AppendLine("Probe\tMode\tTarget\tRouteDestination\tActualLocalEndpoint\tActualLocalInterfaceIndex\tActualLocalInterface\tActualRemoteEndpoint\tAddressFamily\tRouteLookup\tBestSource\tRouteInterfaceIndex\tRouteInterface\tRouteInterfaceDescription\tNextHop\tDestinationPrefix\tRouteMetric\tInterfaceMetric\tEffectiveMetric\tNote");

        int rows = 0;

        foreach (var p in pingResults)
        {
            var r = p.Route;
            if (r == null)
                continue;

            rows++;
            sb.AppendLine(
                $"Ping\t{EscapeTsv(p.Kind)}\t{EscapeTsv(p.Target)}\t{EscapeTsv(r.Destination)}\t\t\t\t\t" +
                $"{EscapeTsv(r.AddressFamily)}\t{(r.Success ? "OK" : "FAIL")}\t{EscapeTsv(r.BestSourceAddress)}\t{r.InterfaceIndex}\t" +
                $"{EscapeTsv(r.InterfaceName)}\t{EscapeTsv(r.InterfaceDescription)}\t{EscapeTsv(r.NextHop)}\t{EscapeTsv(r.DestinationPrefix)}\t" +
                $"{(r.Success ? r.RouteMetric.ToString() : "")}\t{(r.InterfaceMetric?.ToString() ?? "")}\t{(r.EffectiveMetric?.ToString() ?? "")}\t" +
                $"{EscapeTsv(r.Error)}");
        }

        foreach (var h in httpResults)
        {
            var r = h.Route;
            if (r == null && string.IsNullOrWhiteSpace(h.TransportRemoteEndpoint))
                continue;

            rows++;
            string note = h.Mode.StartsWith("System proxy", StringComparison.Ordinal)
                ? "Actual transport remote may be the system proxy rather than the origin URL."
                : "Actual TCP transport captured by SocketsHttpHandler.";

            if (r != null && !string.IsNullOrWhiteSpace(r.Error))
                note += " " + r.Error;

            sb.AppendLine(
                $"HTTP\t{EscapeTsv(h.Mode)}\t{EscapeTsv(h.Url)}\t{EscapeTsv(r?.Destination ?? "")}\t" +
                $"{EscapeTsv(h.TransportLocalEndpoint)}\t{(h.ActualLocalInterfaceIndex?.ToString() ?? "")}\t{EscapeTsv(h.ActualLocalInterface)}\t{EscapeTsv(h.TransportRemoteEndpoint)}\t{EscapeTsv(r?.AddressFamily ?? "")}\t" +
                $"{(r == null ? "" : r.Success ? "OK" : "FAIL")}\t{EscapeTsv(r?.BestSourceAddress ?? "")}\t{(r?.InterfaceIndex.ToString() ?? "")}\t" +
                $"{EscapeTsv(r?.InterfaceName ?? "")}\t{EscapeTsv(r?.InterfaceDescription ?? "")}\t{EscapeTsv(r?.NextHop ?? "")}\t" +
                $"{EscapeTsv(r?.DestinationPrefix ?? "")}\t{(r?.Success == true ? r.RouteMetric.ToString() : "")}\t" +
                $"{(r?.InterfaceMetric?.ToString() ?? "")}\t{(r?.EffectiveMetric?.ToString() ?? "")}\t{EscapeTsv(note)}");
        }

        WriteText(root, relative, sb.ToString());

        return new DiagnosticStepRecord
        {
            Name = "整理主动探测路由归因",
            File = relative,
            Status = rows > 0 ? "OK" : "EMPTY",
            ExitCode = 0,
            Error = rows > 0
                ? ""
                : "没有可归因的主动探测路由结果（例如 DNS 在发送探测前已失败）。"
        };
    }

    private static int ReadRecentIpConflictCount(string root)
    {
        string path = Path.Combine(root, "10-events", "network-events-48h.txt");
        if (!File.Exists(path))
            return 0;

        const string prefix = "IP_CONFLICT_COUNT=";
        foreach (string line in File.ReadLines(path))
        {
            string value = line.Trim();
            if (value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(value[prefix.Length..].Trim(), out int count))
                return count;
        }
        return 0;
    }

    internal static void AnalyzeConnectivity(
        List<string> findings,
        List<PingProbeResult> pings,
        List<HttpProbeResult> http,
        ref int warningCount)
    {
        var gateways = pings.Where(p => p.Kind == "Gateway").ToList();
        var domesticV4 = pings.Where(p => p.Target is "223.5.5.5" or "119.29.29.29").ToList();
        var publicV4 = pings.Where(p => p.Kind.StartsWith("Public IPv4", StringComparison.Ordinal)).ToList();
        var publicV6 = pings.Where(p => p.Kind.StartsWith("Public IPv6", StringComparison.Ordinal)).ToList();
        var domains = pings.Where(p => p.Kind.StartsWith("Domain", StringComparison.Ordinal)).ToList();

        bool gatewayWorks = gateways.Any(p => p.Received > 0);
        bool domesticWorks = domesticV4.Any(p => p.Received > 0);
        bool anyV4Works = publicV4.Any(p => p.Received > 0);
        bool domainResolutionFailed = domains.Count > 0 && domains.All(p =>
            string.IsNullOrWhiteSpace(p.ResolvedAddress));
        bool allDnsTimedOut = domainResolutionFailed && domains.All(p => p.DnsStatus == "Timeout");

        var directResponses = http.Where(h =>
            h.Mode.StartsWith("Direct", StringComparison.Ordinal) && h.ResponseReceived).ToList();

        if (gateways.Count > 0 && gatewayWorks && domesticV4.Count > 0 && domesticV4.All(p => p.Received == 0))
        {
            if (directResponses.Count > 0)
            {
                findings.Add("[提示] 网关可达、国内公共 IPv4 不响应 ICMP，但直连 HTTP/HTTPS 收到响应：更可能是公网 ICMP 被过滤，不应据此判定出口故障。");
            }
            else
            {
                findings.Add("[警告] 网关可达，但国内公共 IPv4 均不可达且直连 HTTP/HTTPS 未收到响应：故障更可能位于默认路由之后（上游出口、运营商、防火墙或策略路由）。");
                warningCount++;
            }
        }

        if (gateways.Count > 0 && gateways.All(p => p.Received == 0))
        {
            if (anyV4Works)
            {
                findings.Add("[提示] 网关不响应 ICMP，但公共 IPv4 可达：网关很可能只是禁用了 Ping，不应据此判定网关故障。");
            }
            else
            {
                findings.Add("[警告] 网关与公共 IPv4 都不可 Ping：优先检查物理/Wi-Fi 链路、VLAN、DHCP/IP 配置和默认网关；同时注意部分设备可能禁用 ICMP。");
                warningCount++;
            }
        }

        if (domesticWorks && domainResolutionFailed)
        {
            if (allDnsTimedOut)
            {
                findings.Add("[警告] 公共 IPv4 可达，但常用域名的系统 DNS 解析均超时：优先检查 DNS 服务器可达性、UDP/TCP 53、DoH/NRPT 或上游丢包；不能仅凭超时认定为代理接管。");
            }
            else
            {
                findings.Add("[危险] 公共 IPv4 可达，但常用域名均未获得 DNS 地址：重点检查 DNS/NRPT/Hosts/代理接管；请结合 04-dns 的逐服务器结果判断。");
            }
            warningCount++;
        }

        if (publicV6.Count > 0 && anyV4Works && publicV6.All(p => p.Received == 0))
        {
            findings.Add("[警告] IPv4 公网连通，但已配置全局 IPv6 的情况下两个 IPv6 公共目标均不可达：疑似 IPv6 路由/RA/上游问题。");
            warningCount++;
        }

        if (publicV6.Any(p => p.Received > 0) && publicV4.Count > 0 && publicV4.All(p => p.Received == 0))
        {
            findings.Add("[警告] IPv6 公网可达而 IPv4 公共目标均不可达：重点检查 IPv4 DHCP、默认路由、NAT 或运营商 IPv4 出口。");
            warningCount++;
        }

        var direct = http.Where(h => h.Mode.StartsWith("Direct", StringComparison.Ordinal)).ToList();
        var proxied = http.Where(h => h.Mode.StartsWith("System proxy", StringComparison.Ordinal)).ToList();
        int directOk = direct.Count(h => h.ResponseReceived);
        int proxyOk = proxied.Count(h => h.ResponseReceived);

        if (direct.Count > 0 && proxied.Count > 0)
        {
            if (directOk > 0 && proxyOk == 0)
            {
                findings.Add("[警告] HTTP/HTTPS 直连至少部分成功，但系统代理路径全部失败：系统代理/PAC/本地代理端口可能配置错误或代理进程未运行。");
                warningCount++;
            }
            else if (directOk == 0 && proxyOk > 0)
            {
                findings.Add("[提示] 直连 HTTP/HTTPS 全部失败但系统代理路径可用：当前网络可能依赖代理才能出网，排障时不要仅依据代理后的浏览器访问判断物理链路。");
            }
            else if (directOk == 0 && proxyOk == 0 && anyV4Works)
            {
                findings.Add("[警告] ICMP 公网目标可达，但直连和系统代理 HTTP/HTTPS 均失败：重点检查 DNS、TCP/443、TLS、透明过滤或防火墙。");
                warningCount++;
            }
        }
    }

    private static void AddCollectionIntegrityFindings(
        List<string> findings,
        List<DiagnosticStepRecord> records,
        ref int warningCount)
    {
        var subsystem = records.FirstOrDefault(r =>
            string.Equals(r.File, "00-summary/subsystem-health.txt", StringComparison.OrdinalIgnoreCase));
        if (subsystem != null && IsStepError(subsystem.Status))
        {
            findings.Add("[警告] 诊断依赖的 Winmgmt/EventLog/BFE 或核心 Get-Net* cmdlet 存在异常；部分 PowerShell/CIM/WFP/事件采集可能不完整，请优先查看 00-summary/subsystem-health.txt，并以 ipconfig/route/netsh/netstat 等原生命令文件交叉验证。");
            warningCount++;
        }

        int psWarnings = records.Count(r =>
            IsStepError(r.Status) &&
            (r.File.StartsWith("02-adapters/", StringComparison.OrdinalIgnoreCase) ||
             r.File.StartsWith("03-routing/", StringComparison.OrdinalIgnoreCase) ||
             r.File.StartsWith("09-connections/", StringComparison.OrdinalIgnoreCase) ||
             r.File.StartsWith("10-events/", StringComparison.OrdinalIgnoreCase)));

        if (psWarnings >= 5)
        {
            findings.Add($"[提示] 核心采集步骤中有 {psWarnings} 项异常/超时；这更像是采集子系统受限，而不应把空输出直接解读为“配置不存在”。");
        }
    }

    private static void AnalyzeTcpPortPressure(List<string> findings, ref int warningCount)
    {
        try
        {
            var connections = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpConnections();
            int timeWait = connections.Count(c => c.State == TcpState.TimeWait);
            int closeWait = connections.Count(c => c.State == TcpState.CloseWait);
            int synSent = connections.Count(c => c.State == TcpState.SynSent);
            int highUniquePorts = connections
                .Where(c => c.LocalEndPoint.Port >= 49152)
                .Select(c => c.LocalEndPoint.Port)
                .Distinct()
                .Count();

            if (highUniquePorts >= 12000 || timeWait >= 10000)
            {
                findings.Add(
                    $"[警告] TCP 高端口/TimeWait 压力较高：高端口唯一占用 {highUniquePorts}，TIME_WAIT {timeWait}。这不等同于已经耗尽，请结合 09-connections/dynamic-ports-*.txt 与 excluded-ports-*.txt 判断实际动态端口范围。");
                warningCount++;
            }

            if (closeWait >= 1000)
            {
                findings.Add(
                    $"[警告] 当前 CLOSE_WAIT 连接 {closeWait} 条，可能存在应用未及时关闭 socket 的问题；请结合 tcp-connections.csv 和 tcp-state-summary.txt 定位进程。");
                warningCount++;
            }

            if (synSent >= 1000)
            {
                findings.Add(
                    $"[警告] 当前 SYN_SENT 连接 {synSent} 条，可能存在大量连接超时、上游不可达或防火墙静默丢包。");
                warningCount++;
            }
        }
        catch { }
    }

    private static void AddStructuralFindings(List<string> findings, List<PingProbeResult> pingResults, ref int warningCount)
    {
        var adapters = NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.NetworkInterfaceType != NetworkInterfaceType.Loopback &&
                        n.NetworkInterfaceType != NetworkInterfaceType.Tunnel)
            .ToList();
        var up = adapters.Where(n => n.OperationalStatus == OperationalStatus.Up).ToList();

        if (up.Count == 0)
        {
            findings.Add("[危险] 没有检测到处于 Up 状态的非环回网络适配器。");
            warningCount++;
            return;
        }

        bool anyIpv4 = false;
        bool anyIpv4Gateway = false;
        bool anyGlobalIpv6 = false;
        bool anyIpv6Gateway = false;
        bool anyDns = false;

        foreach (var ni in up)
        {
            try
            {
                var props = ni.GetIPProperties();
                var v4 = props.UnicastAddresses
                    .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
                    .Select(a => a.Address)
                    .ToList();

                anyIpv4 |= v4.Count > 0;
                anyIpv4Gateway |= props.GatewayAddresses.Any(g =>
                    g.Address.AddressFamily == AddressFamily.InterNetwork &&
                    !g.Address.Equals(IPAddress.Any));

                anyGlobalIpv6 |= props.UnicastAddresses.Any(a =>
                    IsGlobalUnicastIpv6(a.Address));
                anyIpv6Gateway |= props.GatewayAddresses.Any(g =>
                    g.Address.AddressFamily == AddressFamily.InterNetworkV6 &&
                    !g.Address.Equals(IPAddress.IPv6Any));

                anyDns |= props.DnsAddresses.Count > 0;

                foreach (var ip in v4)
                {
                    byte[] b = ip.GetAddressBytes();
                    if (b.Length == 4 && b[0] == 169 && b[1] == 254)
                    {
                        findings.Add($"[危险] {ni.Name} 获得 APIPA 地址 {ip}，高度提示 DHCP 获取失败。");
                        warningCount++;
                    }
                }
            }
            catch { }
        }

        if (!anyIpv4)
        {
            if (anyGlobalIpv6)
            {
                findings.Add(anyIpv6Gateway
                    ? "[提示] 当前活动网卡没有 IPv4，但存在全局 IPv6 地址和 IPv6 网关；可能是正常的 IPv6-only / IPv6-first 网络。"
                    : "[警告] 当前没有 IPv4，虽存在全局 IPv6 地址，但未检测到 IPv6 网关；需检查 IPv6 RA/默认路由。");
                if (!anyIpv6Gateway) warningCount++;
            }
            else
            {
                findings.Add("[警告] 所有活动网卡均没有可用 IPv4 或全局 IPv6 地址。");
                warningCount++;
            }
        }
        else if (!anyIpv4Gateway)
        {
            findings.Add("[警告] 存在 IPv4 地址，但活动网卡没有检测到 IPv4 默认网关。");
            warningCount++;
        }
        if (!anyDns)
        {
            findings.Add("[警告] 活动网卡没有检测到 DNS 服务器。");
            warningCount++;
        }

        var baiduProbe = pingResults.FirstOrDefault(p =>
            string.Equals(p.Target, "www.baidu.com", StringComparison.OrdinalIgnoreCase));
        if (baiduProbe != null && string.IsNullOrWhiteSpace(baiduProbe.ResolvedAddress))
        {
            string reason = baiduProbe.DnsStatus == "Timeout" ? "解析超时" : "解析失败";
            findings.Add($"[警告] Windows 系统解析器对 www.baidu.com {reason}；请重点查看 04-dns 与 network-health.tsv。");
            warningCount++;
        }
    }

    public static bool IsElevated => IsAdministrator();

    private static bool IsAdministrator()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    private static DiagnosticStepRecord CapturePktMon(string root, int seconds, CancellationToken cancellationToken)
    {
        string dir = EnsureDirectory(root, "11-packet-capture");

        if (!IsAdministrator())
        {
            const string message = "PktMon 需要管理员权限；当前进程未提升，已跳过抓包。";
            WriteText(root, "11-packet-capture/pktmon-control.txt", message);
            return new DiagnosticStepRecord
            {
                Name = "PktMon 抓包",
                File = "11-packet-capture/pktmon-control.txt",
                Status = "SKIP",
                ExitCode = 0,
                Error = message
            };
        }

        string pktmonExe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "pktmon.exe");
        if (!File.Exists(pktmonExe))
        {
            const string message = "系统中未找到 pktmon.exe；可能是旧版/精简版 Windows，已跳过抓包。";
            WriteText(root, "11-packet-capture/pktmon-control.txt", message);
            return new DiagnosticStepRecord
            {
                Name = "PktMon 抓包",
                File = "11-packet-capture/pktmon-control.txt",
                Status = "SKIP",
                ExitCode = 0,
                Error = message
            };
        }
        cancellationToken.ThrowIfCancellationRequested();
        string etl = Path.Combine(dir, "pktmon.etl");
        string txt = Path.Combine(dir, "pktmon.txt");
        string pcapng = Path.Combine(dir, "pktmon.pcapng");
        var sw = Stopwatch.StartNew();
        var log = new StringBuilder();
        var captureWarnings = new List<string>();

        // Record pre-existing state. We intentionally do not call "pktmon stop" here:
        // another administrator may already be using an active capture.
        string filterOutput = ProcessRunner.RunNative(
            pktmonExe, "filter list", out string filterError, out int filterCode, 10000, cancellationToken);
        WriteCommandResult(
            root,
            "11-packet-capture/pktmon-filters-before.txt",
            "PktMon 活动过滤器（抓包前）",
            "pktmon filter list",
            filterOutput,
            filterError,
            filterCode,
            TimeSpan.Zero);
        if (filterCode != 0)
            captureWarnings.Add("无法读取 PktMon 现有过滤器状态。");

        string statusOutput = ProcessRunner.RunNative(
            pktmonExe, "status", out string statusError, out int statusCode, 10000, cancellationToken);
        log.AppendLine("=== pktmon status before start ===");
        log.AppendLine(statusOutput);
        log.AppendLine(statusError);
        log.AppendLine($"status exit={statusCode}");

        string startArgs = $"start --capture --pkt-size 128 --file-name \"{etl}\" --file-size 32";
        string startOutput = ProcessRunner.RunNative(pktmonExe, startArgs, out string startError, out int startCode, 15000, cancellationToken);
        log.AppendLine("=== pktmon start ===");
        log.AppendLine(startOutput);
        log.AppendLine(startError);

        if (startCode != 0)
        {
            sw.Stop();
            WriteText(root, "11-packet-capture/pktmon-control.txt", log.ToString());
            return new DiagnosticStepRecord
            {
                Name = "PktMon 抓包",
                File = "11-packet-capture/pktmon.etl",
                Status = "WARN",
                ExitCode = startCode,
                DurationMs = sw.ElapsedMilliseconds,
                Error = string.IsNullOrWhiteSpace(startError)
                    ? "PktMon 启动失败。请查看 pktmon-control.txt；可能已有抓包正在运行，或当前 Windows 版本不支持所需参数。"
                    : startError
            };
        }

        // We own this newly-started capture, so reset its counters to create a clean
        // baseline. The final counters then represent this capture window rather than
        // a cumulative value inherited from earlier monitoring.
        string resetOutput = ProcessRunner.RunNative(
            pktmonExe, "reset", out string resetError, out int resetCode, 10000, cancellationToken);
        bool countersReset = resetCode == 0;
        if (!countersReset)
            captureWarnings.Add("PktMon counters reset 失败，drop counters 可能包含抓包前累计值。");
        log.AppendLine("=== pktmon reset ===");
        log.AppendLine(resetOutput);
        log.AppendLine(resetError);
        log.AppendLine($"reset exit={resetCode}");

        try
        {
            if (cancellationToken.WaitHandle.WaitOne(TimeSpan.FromSeconds(seconds)))
                throw new OperationCanceledException(cancellationToken);

            string counters = ProcessRunner.RunNative(
                pktmonExe,
                "counters --type drop --json",
                out string countersError,
                out int countersCode,
                15000,
                cancellationToken);
            var countersText = new StringBuilder();
            countersText.AppendLine($"CountersResetAtCaptureStart: {countersReset}");
            countersText.AppendLine(countersReset
                ? "Interpretation: counters represent drops accumulated during this capture window."
                : "Interpretation: pktmon reset failed; counters may include values accumulated before this capture.");
            countersText.AppendLine($"ExitCode: {countersCode}");
            if (!string.IsNullOrWhiteSpace(counters))
                countersText.AppendLine(counters.TrimEnd());
            if (!string.IsNullOrWhiteSpace(countersError))
            {
                countersText.AppendLine();
                countersText.AppendLine("=== STDERR / ERROR ===");
                countersText.AppendLine(countersError.TrimEnd());
            }
            WriteText(root, "11-packet-capture/pktmon-drop-counters-window.json.txt", countersText.ToString());
            if (countersCode != 0)
                captureWarnings.Add("PktMon drop counters 查询失败。");
        }
        finally
        {
            // Always stop the capture even when the user cancelled the bundle.
            string stopOutput = ProcessRunner.RunNative(pktmonExe, "stop", out string stopError, out int stopCode, 15000, CancellationToken.None);
            log.AppendLine("=== pktmon stop ===");
            log.AppendLine(stopOutput);
            log.AppendLine(stopError);
            log.AppendLine($"stop exit={stopCode}");
            if (stopCode != 0)
                captureWarnings.Add("PktMon stop 返回失败，ETL 可能不完整。");
        }

        if (File.Exists(etl))
        {
            string txtArgs = $"etl2txt \"{etl}\" --out \"{txt}\"";
            string conv = ProcessRunner.RunNative(pktmonExe, txtArgs, out string convErr, out int convCode, 30000, cancellationToken);
            log.AppendLine("=== pktmon etl2txt ===");
            log.AppendLine(conv);
            log.AppendLine(convErr);
            log.AppendLine($"exit={convCode}");
            if (convCode != 0)
                captureWarnings.Add("PktMon etl2txt 转换失败。");

            string pcapArgs = $"etl2pcap \"{etl}\" --out \"{pcapng}\"";
            string pcap = ProcessRunner.RunNative(pktmonExe, pcapArgs, out string pcapErr, out int pcapCode, 30000, cancellationToken);
            log.AppendLine("=== pktmon etl2pcap ===");
            log.AppendLine(pcap);
            log.AppendLine(pcapErr);
            log.AppendLine($"exit={pcapCode}");
            if (pcapCode != 0)
                captureWarnings.Add("PktMon etl2pcap 转换失败；ETL 原始文件仍保留。");
        }

        sw.Stop();
        WriteText(root, "11-packet-capture/pktmon-control.txt", log.ToString());
        bool etlExists = File.Exists(etl);
        return new DiagnosticStepRecord
        {
            Name = "PktMon 抓包",
            File = "11-packet-capture/pktmon.etl",
            Status = !etlExists ? "WARN" : captureWarnings.Count > 0 ? "WARN" : "OK",
            ExitCode = etlExists ? 0 : 1,
            DurationMs = sw.ElapsedMilliseconds,
            Error = !etlExists
                ? "PktMon 未生成 ETL 文件"
                : string.Join(" ", captureWarnings)
        };
    }

    private static void WriteSummary(
        string root,
        DateTimeOffset started,
        List<string> findings,
        List<NetworkHealthItem> healthItems,
        List<PingProbeResult> pingResults,
        List<HttpProbeResult> httpResults,
        List<TrafficDelta> trafficDeltas,
        List<DiagnosticStepRecord> records,
        DiagnosticBundleOptions options)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# WinNetManager 深度网络诊断报告");
        sb.AppendLine();
        sb.AppendLine($"- 采集时间：{started:yyyy-MM-dd HH:mm:ss zzz}");
        sb.AppendLine($"- 计算机名：{Environment.MachineName}");
        sb.AppendLine($"- WinNetManager：{Assembly.GetExecutingAssembly().GetName().Version}");
        sb.AppendLine($"- 管理员权限：{(IsAdministrator() ? "是" : "否（部分系统级采集可能降级）")}");
        sb.AppendLine($"- PktMon 抓包：{(options.IncludePacketCapture ? $"是（{options.PacketCaptureSeconds} 秒）" : "否")}");
        sb.AppendLine($"- 总时间预算：{options.TotalBudgetSeconds} 秒");
        if (!string.IsNullOrWhiteSpace(options.CustomTarget))
            sb.AppendLine($"- 用户指定故障目标：{options.CustomTarget}" + (options.CustomPort.HasValue ? $" / 端口 {options.CustomPort}" : ""));
        sb.AppendLine();

        sb.AppendLine("## 自动判读");
        if (findings.Count == 0)
            sb.AppendLine("- 未发现明确的结构性故障。请结合 ping、traceroute、DNS、事件日志和网络健康扫描继续判断。");
        else
            foreach (string finding in findings.Distinct())
                sb.AppendLine($"- {finding}");
        sb.AppendLine();

        var risky = healthItems.Where(i => i.Risk is "Danger" or "Warn").ToList();
        sb.AppendLine("## 网络健康扫描中的危险 / 警告");
        if (risky.Count == 0)
            sb.AppendLine("- 无。");
        else
            foreach (var i in risky)
                sb.AppendLine($"- [{i.Risk}] {i.Category} / {i.Name}：{i.Status} — {i.Detail}");
        sb.AppendLine();

        sb.AppendLine("## Ping 摘要");
        sb.AppendLine("| 目标 | 类型 | DNS | 路由源地址 | 出口网卡 | 下一跳 | 收/发 | 丢包 | 平均延迟 |");
        sb.AppendLine("|---|---|---|---|---|---|---:|---:|---:|");
        foreach (var p in pingResults)
        {
            string loss = double.IsNaN(p.LossPercent) ? "-" : $"{p.LossPercent:F0}%";
            string sentReceived = p.Sent <= 0 ? "未发送" : $"{p.Received}/{p.Sent}";
            string source = p.Route?.BestSourceAddress ?? "-";
            string iface = p.Route?.InterfaceDisplay ?? "-";
            string nextHop = string.IsNullOrWhiteSpace(p.Route?.NextHop) ? "on-link" : p.Route!.NextHop;
            sb.AppendLine($"| {Md(p.Target)} | {Md(p.Kind)} | {Md(string.IsNullOrWhiteSpace(p.DnsStatus) ? "-" : p.DnsStatus)} | {Md(source)} | {Md(iface)} | {Md(nextHop)} | {sentReceived} | {loss} | {(p.Received > 0 ? $"{p.AvgMs:F1} ms" : "-")} |");
        }
        sb.AppendLine();

        sb.AppendLine("## HTTP / HTTPS 摘要");
        sb.AppendLine("| 路径 | URL | 实际本地端点 | 实际源接口 | 实际远端端点 | 路由出口网卡 | 结果 | 耗时 |");
        sb.AppendLine("|---|---|---|---|---|---|---|---:|");
        foreach (var h in httpResults)
        {
            string result = h.ResponseReceived
                ? (h.Success ? $"HTTP {h.StatusCode}（正常）" : $"HTTP {h.StatusCode}（有响应但语义异常：{Md(h.Detail)}）")
                : Md(h.Detail);
            sb.AppendLine($"| {Md(h.Mode)} | {Md(h.Url)} | {Md(string.IsNullOrWhiteSpace(h.TransportLocalEndpoint) ? "-" : h.TransportLocalEndpoint)} | {Md(string.IsNullOrWhiteSpace(h.ActualLocalInterface) ? "-" : h.ActualLocalInterface)} | {Md(string.IsNullOrWhiteSpace(h.TransportRemoteEndpoint) ? "-" : h.TransportRemoteEndpoint)} | {Md(h.Route?.InterfaceDisplay ?? "-")} | {result} | {h.DurationMs} ms |");
        }
        sb.AppendLine();

        sb.AppendLine("## 路由选择 / 源接口证据");
        sb.AppendLine("- Ping 的源地址、接口、下一跳来自探测时刻的 Windows IP Helper 路由选择（GetBestInterfaceEx + GetBestRoute2）；它表示操作系统当时将选择的路径，不等同于抓包确认的 ICMP 源地址。");
        sb.AppendLine("- HTTP/HTTPS 额外记录了实际建立 TCP 连接后的 LocalEndPoint / RemoteEndPoint；路由归因针对这个实际远端。系统代理路径中的实际远端可能是代理服务器，而不是 URL 原站。");
        sb.AppendLine("- 完整的目标前缀、Route Metric、Interface Metric、Effective Metric 与接口描述见 05-connectivity/route-attribution.tsv；用户指定目标的 TCP 实际端点也写入 custom-target.txt。");
        sb.AppendLine();

        sb.AppendLine("## 5 秒接口流量采样");
        sb.AppendLine("| 网卡 | RX | TX | RX pps | 非单播 RX pps | 错误 | 丢弃 |");
        sb.AppendLine("|---|---:|---:|---:|---:|---:|---:|");
        foreach (var d in trafficDeltas)
            sb.AppendLine($"| {Md(d.Name)} | {d.RxMbps:F2} Mbps | {d.TxMbps:F2} Mbps | {d.RxPacketsPerSecond:F0} | {d.NonUnicastRxPerSecond:F0} | {d.ErrorDelta} | {d.DiscardDelta} |");
        sb.AppendLine();

        sb.AppendLine("## 采集步骤");
        sb.AppendLine("状态说明：OK=成功且有内容；EMPTY=成功但无数据；SKIP=条件不适用而跳过；WARN=有部分结果但存在采集警告；FAIL=采集失败。");
        sb.AppendLine();
        sb.AppendLine("| 状态 | 项目 | 文件 | 耗时 |");
        sb.AppendLine("|---|---|---|---:|");
        foreach (var r in records)
            sb.AppendLine($"| {r.Status} | {Md(r.Name)} | {Md(r.File)} | {r.DurationMs / 1000.0:F1}s |");
        sb.AppendLine();
        sb.AppendLine("> 诊断包可能包含 IP/MAC、SSID/BSSID、DNS/代理/VPN 地址、活动连接、应用路径、SID、WFP 配置和网络事件。若启用 PktMon，128 字节截断仍可能包含 DNS 查询名、TLS SNI、HTTP 请求头片段等。发送给第三方前请确认接收方可信。不会主动采集 Wi-Fi 密码、浏览器 Cookie、VPN 密码或文件内容；DNS 缓存也默认不采集。");

        WriteText(root, "SUMMARY.md", sb.ToString());
    }

    private static void WriteManifest(
        string root,
        DateTimeOffset started,
        List<DiagnosticStepRecord> records,
        DiagnosticBundleOptions options)
    {
        var manifest = new
        {
            schema = 2,
            generated_at = started,
            completed_at = DateTimeOffset.Now,
            total_duration_ms = (long)(DateTimeOffset.Now - started).TotalMilliseconds,
            computer_name = Environment.MachineName,
            os_version = Environment.OSVersion.VersionString,
            app_version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(),
            elevated = IsAdministrator(),
            packet_capture = options.IncludePacketCapture,
            packet_capture_seconds = options.PacketCaptureSeconds,
            total_budget_seconds = options.TotalBudgetSeconds,
            custom_target = string.IsNullOrWhiteSpace(options.CustomTarget) ? null : options.CustomTarget,
            custom_port = options.CustomPort,
            steps = records.Select(r =>
            {
                var metrics = GetArtifactMetrics(root, r.File);
                return new
                {
                    r.Name,
                    r.File,
                    r.Status,
                    r.ExitCode,
                    r.DurationMs,
                    r.PowerShellErrorCount,
                    r.Error,
                    file_bytes = metrics.Bytes,
                    file_lines = metrics.Lines
                };
            }).ToList()
        };

        WriteText(root, "manifest.json", JsonSerializer.Serialize(manifest, new JsonSerializerOptions
        {
            WriteIndented = true
        }));
    }

    private static void WritePackageReadme(string root, DiagnosticBundleOptions options)
    {
        var sb = new StringBuilder();
        sb.AppendLine("WinNetManager 深度网络诊断包");
        sb.AppendLine("============================");
        sb.AppendLine();
        sb.AppendLine("用途：在无法远程连接目标电脑时，一次性采集网络故障定位所需的本机状态与链路证据。");
        sb.AppendLine("此模式默认只读，不修改 DNS、IP、路由、防火墙，不重启网卡和服务；默认总时间预算 180 秒，可随时取消。");
        sb.AppendLine();
        sb.AppendLine("主要内容：");
        sb.AppendLine("- Windows / 更新 / 时间同步");
        sb.AppendLine("- 全部网卡、驱动、绑定、高级属性、IPv4/IPv6、DHCP、网关、MTU、跃点");
        sb.AppendLine("- 活动与持久路由、ARP/IPv6 Neighbor");
        sb.AppendLine("- DNS、NRPT、Hosts、系统解析与逐 DNS 服务器解析测试");
        sb.AppendLine("- 网关/公共 IPv4/IPv6/常用域名 Ping 与丢包，并记录 Windows 路由选择的源地址/出口网卡/下一跳/Metric");
        sb.AppendLine("- HTTP/HTTPS 直连与系统代理路径，并记录实际 TCP LocalEndPoint/RemoteEndPoint 和对应出口路由");
        sb.AppendLine("- IPv4/IPv6 条件化并发 Traceroute；如界面填写了目标/端口，还会额外测试该故障目标的 DNS/Ping/TCP/HTTP/Traceroute");
        sb.AppendLine("- TCP 动态/排除端口范围、连接表、监听端点");
        sb.AppendLine("- WinINET/PAC、VPN、网络接管软件、Winsock、完整 WFP state/filters、驱动线索");
        sb.AppendLine("- 防火墙配置、启用规则、阻止规则的地址/端口/程序过滤条件，以及 WFP/Firewall 事件");
        sb.AppendLine("- DHCP 租约注册表、DHCP trace、最近 48 小时 DHCP/DNS/NLA/WLAN/802.1X/WFP/网络/IP 冲突事件");
        sb.AppendLine("- 5 秒网卡流量/错误/丢弃/非单播采样，用于发现拥塞或疑似广播风暴");
        sb.AppendLine(options.IncludePacketCapture
            ? $"- 额外包含 {options.PacketCaptureSeconds} 秒 PktMon 抓包（128 字节截断）。"
            : "- 未包含抓包；如需要分析广播/ARP/异常流量，可在生成时勾选 PktMon。");
        sb.AppendLine();
        sb.AppendLine("隐私：包内可能出现 IP、MAC、SSID/BSSID、代理/VPN 服务器、进程名、应用路径、SID、活动连接和网络事件。");
        sb.AppendLine("WFP XML 与事件日志可能包含本机应用路径或安全主体信息。PktMon 的 128 字节截断仍可能包含 DNS 查询名、TLS SNI、HTTP 请求头片段、端口和 IP/MAC。不会主动采集 Wi-Fi 密码、浏览器 Cookie、VPN 密码、文档内容或环境变量；DNS Cache 默认不采集。");
        WriteText(root, "README.txt", sb.ToString());
    }

    private static (long? Bytes, long? Lines) GetArtifactMetrics(string root, string relative)
    {
        try
        {
            string path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(path))
                return (null, null);

            long bytes = new FileInfo(path).Length;
            string ext = Path.GetExtension(path);
            bool textLike = ext.Equals(".txt", StringComparison.OrdinalIgnoreCase) ||
                            ext.Equals(".csv", StringComparison.OrdinalIgnoreCase) ||
                            ext.Equals(".tsv", StringComparison.OrdinalIgnoreCase) ||
                            ext.Equals(".json", StringComparison.OrdinalIgnoreCase) ||
                            ext.Equals(".md", StringComparison.OrdinalIgnoreCase) ||
                            ext.Equals(".xml", StringComparison.OrdinalIgnoreCase);
            if (!textLike)
                return (bytes, null);

            long lines = 0;
            using var reader = new StreamReader(path, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            while (reader.ReadLine() != null)
                lines++;
            return (bytes, lines);
        }
        catch
        {
            return (null, null);
        }
    }

    private static void PreflightDiskSpace(string workDir, string zipPath, bool includesCapture)
    {
        long minimum = includesCapture ? 160L * 1024 * 1024 : 64L * 1024 * 1024;

        static long? FreeBytesForPath(string path)
        {
            try
            {
                string? root = Path.GetPathRoot(Path.GetFullPath(path));
                if (string.IsNullOrWhiteSpace(root) || root.StartsWith(@"\\", StringComparison.Ordinal))
                    return null;
                return new DriveInfo(root).AvailableFreeSpace;
            }
            catch { return null; }
        }

        long? tempFree = FreeBytesForPath(workDir);
        if (tempFree.HasValue && tempFree.Value < minimum)
            throw new IOException($"临时目录所在磁盘可用空间不足：至少需要约 {minimum / 1024 / 1024} MiB。");

        long? destFree = FreeBytesForPath(zipPath);
        if (destFree.HasValue && destFree.Value < minimum)
            throw new IOException($"诊断包目标磁盘可用空间不足：至少需要约 {minimum / 1024 / 1024} MiB。");
    }

    private static void WriteText(string root, string relative, string text)
    {
        string path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);
        // Text artifacts pass through the same credential/query-token redactor used
        // by the automation audit log. This retains host/path/network evidence while
        // removing obvious URL query secrets, proxy credentials and auth headers.
        File.WriteAllText(path, Redactor.Redact(text ?? ""), Utf8);
    }

    private static string EnsureDirectory(string root, string relative)
    {
        string path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(path);
        return path;
    }

    internal static string BuildBlockRulesDetailScript() => """
$rules = @(Get-NetFirewallRule -Enabled True -Action Block -ErrorAction SilentlyContinue)
if ($rules.Count -eq 0) { return }
$addrById = @{}
foreach ($f in @(Get-NetFirewallAddressFilter -ErrorAction SilentlyContinue)) {
  if ($f -and $f.InstanceID) { $addrById[$f.InstanceID] = $f }
}
$portById = @{}
foreach ($f in @(Get-NetFirewallPortFilter -ErrorAction SilentlyContinue)) {
  if ($f -and $f.InstanceID) { $portById[$f.InstanceID] = $f }
}
$appById = @{}
foreach ($f in @(Get-NetFirewallApplicationFilter -ErrorAction SilentlyContinue)) {
  if ($f -and $f.InstanceID) { $appById[$f.InstanceID] = $f }
}
foreach ($r in $rules) {
  $id = $r.InstanceID
  $addr = if ($id) { $addrById[$id] } else { $null }
  $port = if ($id) { $portById[$id] } else { $null }
  $app = if ($id) { $appById[$id] } else { $null }
  "===== $($r.DisplayName) ====="
  $r | Select-Object Name,DisplayName,Direction,Action,Profile,InterfaceType,PolicyStoreSource | Format-List | Out-String -Width 4096
  "----- Address Filter -----"
  if ($addr) { $addr | Format-List * | Out-String -Width 4096 }
  "----- Port Filter -----"
  if ($port) { $port | Format-List * | Out-String -Width 4096 }
  "----- Application Filter -----"
  if ($app) {
    $app |
      Select-Object Program,Package |
      Format-List * | Out-String -Width 4096
  }
}
""";

    private static string EscapeTsv(string? value) =>
        (value ?? "").Replace("\r", " ").Replace("\n", " ").Replace("\t", " ");

    private static string Md(string? value) =>
        (value ?? "").Replace("|", "\\|").Replace("\r", " ").Replace("\n", " ");
}
