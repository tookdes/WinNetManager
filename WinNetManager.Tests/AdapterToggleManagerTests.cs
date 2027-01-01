using System.Text.Json;
using WinNetManager.Services;
using Xunit;

namespace WinNetManager.Tests;

public class AdapterToggleManagerTests
{
    [Fact]
    public void GetAdapterToggleSnapshot_MultiAdapter_RunsSinglePowerShellAndMergesRegistryWithNaturalSort()
    {
        string payload = JsonSerializer.Serialize(new
        {
            Bindings = new object[]
            {
                new { Name = "Ethernet 10", Enabled = true },
                new { Name = "Ethernet 2", Enabled = false },
                new { Name = "Wi-Fi", Enabled = true }
            },
            Interfaces = new object[]
            {
                new { InterfaceAlias = "Ethernet 10", RandomizeIdentifiers = "Enabled" },
                new { InterfaceAlias = "Wi-Fi", RandomizeIdentifiers = "Disabled" }
            },
            Adapters = new object[]
            {
                new
                {
                    Name = "Ethernet 10",
                    InterfaceGuid = "{AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE}",
                    Status = "Up",
                    InterfaceDescription = "Intel I225-V"
                },
                new
                {
                    Name = "Ethernet 2",
                    InterfaceGuid = "11111111-2222-3333-4444-555555555555",
                    Status = "Disconnected",
                    InterfaceDescription = "Realtek PCIe"
                },
                new
                {
                    Name = "Wi-Fi",
                    InterfaceGuid = "{99999999-8888-7777-6666-555555555555}",
                    Status = "Up",
                    InterfaceDescription = "Intel Wi-Fi 6E"
                }
            },
            GlobalProtocol = new
            {
                RandomizeIdentifiers = "Enabled",
                UseTemporaryAddresses = "Always"
            },
            GlobalProtocolError = ""
        });

        int psCalls = 0;
        string capturedScript = "";
        int registryCalls = 0;

        var manager = new AdapterToggleManager(
            (string script, out string err, out int code, int _) =>
            {
                psCalls++;
                capturedScript = script;
                err = "";
                code = 0;
                return payload;
            },
            () =>
            {
                registryCalls++;
                // Intentionally use case-sensitive dictionary with mixed-case GUIDs
                // to verify AdapterToggleManager matches Tcpip_{GUID} case-insensitively.
                return new Dictionary<string, int>
                {
                    ["Tcpip_{aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee}"] = 2,
                    ["Tcpip_{11111111-2222-3333-4444-555555555555}"] = 1
                };
            });

        var snapshot = manager.GetAdapterToggleSnapshot();

        Assert.Equal(1, psCalls);
        Assert.Equal(1, registryCalls);
        Assert.Contains("ConvertTo-Json -Depth 4 -Compress", capturedScript, StringComparison.Ordinal);
        Assert.Contains("@($bindings)", capturedScript, StringComparison.Ordinal);
        Assert.Contains("@($interfaces)", capturedScript, StringComparison.Ordinal);
        Assert.Contains("@($adapters)", capturedScript, StringComparison.Ordinal);
        Assert.DoesNotContain("NetBT", capturedScript, StringComparison.OrdinalIgnoreCase);

        Assert.Equal(3, snapshot.Adapters.Count);
        // NaturalStringComparer puts "Ethernet 2" before "Ethernet 10"
        Assert.Equal("Ethernet 2", snapshot.Adapters[0].Name);
        Assert.False(snapshot.Adapters[0].IPv6Enabled);
        Assert.Equal("N/A", snapshot.Adapters[0].IPv6PrivacyState);
        Assert.Equal(1, snapshot.Adapters[0].NetBiosOption);
        Assert.Equal("Disconnected", snapshot.Adapters[0].Status);
        Assert.Equal("Realtek PCIe", snapshot.Adapters[0].Description);

        Assert.Equal("Ethernet 10", snapshot.Adapters[1].Name);
        Assert.True(snapshot.Adapters[1].IPv6Enabled);
        Assert.Equal("Enabled", snapshot.Adapters[1].IPv6PrivacyState);
        Assert.Equal(2, snapshot.Adapters[1].NetBiosOption);

        Assert.Equal("Wi-Fi", snapshot.Adapters[2].Name);
        Assert.True(snapshot.Adapters[2].IPv6Enabled);
        Assert.Equal("Disabled", snapshot.Adapters[2].IPv6PrivacyState);
        Assert.Equal(0, snapshot.Adapters[2].NetBiosOption); // Missing registry key defaults to 0

        Assert.True(snapshot.GlobalIPv6Privacy.Success);
        Assert.Equal("Enabled", snapshot.GlobalIPv6Privacy.Message);
        Assert.True(snapshot.GlobalUseTemporaryAddresses.Success);
        Assert.Equal("Always", snapshot.GlobalUseTemporaryAddresses.Message);
    }

    [Fact]
    public void GetAdapterToggleSnapshot_SingleAdapter_HandlesArrayAndUnrolledObjectJson()
    {
        // PowerShell 5.1 can occasionally emit an unrolled object instead of a 1-element array
        // if not wrapped; verify parser handles single-object properties defensively as well.
        string singleObjectJson = JsonSerializer.Serialize(new
        {
            Bindings = new { Name = "Ethernet", Enabled = true },
            Interfaces = new { InterfaceAlias = "Ethernet", RandomizeIdentifiers = "Disabled" },
            Adapters = new
            {
                Name = "Ethernet",
                InterfaceGuid = "{12345678-1234-1234-1234-1234567890AB}",
                Status = "Up",
                InterfaceDescription = "Single NIC"
            },
            GlobalProtocol = new
            {
                RandomizeIdentifiers = "Disabled",
                UseTemporaryAddresses = "Disabled"
            },
            GlobalProtocolError = ""
        });

        int psCalls = 0;
        var manager = new AdapterToggleManager(
            (string _, out string err, out int code, int _) =>
            {
                psCalls++;
                err = "";
                code = 0;
                return singleObjectJson;
            },
            () => new Dictionary<string, int>
            {
                ["Tcpip_{12345678-1234-1234-1234-1234567890AB}"] = 2
            });

        var snapshot = manager.GetAdapterToggleSnapshot();

        Assert.Equal(1, psCalls);
        var adapter = Assert.Single(snapshot.Adapters);
        Assert.Equal("Ethernet", adapter.Name);
        Assert.True(adapter.IPv6Enabled);
        Assert.Equal("Disabled", adapter.IPv6PrivacyState);
        Assert.Equal(2, adapter.NetBiosOption);
        Assert.True(snapshot.GlobalIPv6Privacy.Success);
        Assert.Equal("Disabled", snapshot.GlobalIPv6Privacy.Message);
        Assert.True(snapshot.GlobalUseTemporaryAddresses.Success);
        Assert.Equal("Disabled", snapshot.GlobalUseTemporaryAddresses.Message);
    }

    [Fact]
    public void GetAdapterToggleSnapshot_EmptyOrRegistryFailure_DefaultsGracefullyInSingleCall()
    {
        string emptyJson = JsonSerializer.Serialize(new
        {
            Bindings = Array.Empty<object>(),
            Interfaces = Array.Empty<object>(),
            Adapters = Array.Empty<object>(),
            GlobalProtocol = (object?)null,
            GlobalProtocolError = "Protocol query unavailable"
        });

        int psCalls = 0;
        var manager = new AdapterToggleManager(
            (string _, out string err, out int code, int _) =>
            {
                psCalls++;
                err = "";
                code = 0;
                return emptyJson;
            },
            () => throw new UnauthorizedAccessException("HKLM NetBT denied"));

        var snapshot = manager.GetAdapterToggleSnapshot();

        Assert.Equal(1, psCalls);
        Assert.Empty(snapshot.Adapters);
        Assert.False(snapshot.GlobalIPv6Privacy.Success);
        Assert.Equal("Protocol query unavailable", snapshot.GlobalIPv6Privacy.Message);
        Assert.False(snapshot.GlobalUseTemporaryAddresses.Success);
        Assert.Equal("Protocol query unavailable", snapshot.GlobalUseTemporaryAddresses.Message);
    }

    [Fact]
    public void GetAdapterToggles_DelegatesToSinglePowerShellSnapshot()
    {
        string payload = JsonSerializer.Serialize(new
        {
            Bindings = new[] { new { Name = "LAN", Enabled = true } },
            Interfaces = new[] { new { InterfaceAlias = "LAN", RandomizeIdentifiers = "Enabled" } },
            Adapters = new[]
            {
                new { Name = "LAN", InterfaceGuid = "{AAAA}", Status = "Up", InterfaceDescription = "NIC" }
            },
            GlobalProtocol = new { RandomizeIdentifiers = "Enabled", UseTemporaryAddresses = "Always" }
        });

        int psCalls = 0;
        var manager = new AdapterToggleManager(
            (string _, out string err, out int code, int _) =>
            {
                psCalls++;
                err = "";
                code = 0;
                return payload;
            },
            () => throw new InvalidOperationException("Registry unavailable"));

        var adapters = manager.GetAdapterToggles();

        Assert.Equal(1, psCalls);
        var adapter = Assert.Single(adapters);
        Assert.Equal("LAN", adapter.Name);
        Assert.True(adapter.IPv6Enabled);
        Assert.Equal("Enabled", adapter.IPv6PrivacyState);
        Assert.Equal(0, adapter.NetBiosOption);
    }

    [Fact]
    public void SetGlobalPrivacy_RunsSinglePowerShellAndReportsPartialFailureWithElevationTranslation()
    {
        string partialJson = JsonSerializer.Serialize(new
        {
            RandomizeIdentifiers = new { Success = true, Message = "" },
            UseTemporaryAddresses = new { Success = false, Message = "Access is denied" }
        });

        int psCalls = 0;
        string capturedScript = "";
        var manager = new AdapterToggleManager(
            (string script, out string err, out int code, int _) =>
            {
                psCalls++;
                capturedScript = script;
                err = "";
                code = 0;
                return partialJson;
            });

        var (randomize, tempAddr) = manager.SetGlobalPrivacy(true);

        Assert.Equal(1, psCalls);
        Assert.Contains("Set-NetIPv6Protocol -RandomizeIdentifiers Enabled", capturedScript, StringComparison.Ordinal);
        Assert.Contains("Set-NetIPv6Protocol -UseTemporaryAddresses Always", capturedScript, StringComparison.Ordinal);
        Assert.Contains("ConvertTo-Json -Depth 4 -Compress", capturedScript, StringComparison.Ordinal);

        Assert.True(randomize.Success);
        Assert.False(tempAddr.Success);
        Assert.Equal("错误：需要以管理员身份运行本程序。", tempAddr.Message);
    }

    [Fact]
    public void SetIPv6BindingBatch_RunsSinglePowerShellAndReportsPerAdapterPartialFailures()
    {
        string batchJson = JsonSerializer.Serialize(new
        {
            Results = new object[]
            {
                new { Name = "Ethernet", Success = true, Message = "" },
                new { Name = "Wi-Fi", Success = false, Message = "Adapter not found" },
                new { Name = "VPN", Success = true, Message = "" }
            }
        });

        int psCalls = 0;
        string capturedScript = "";
        var manager = new AdapterToggleManager(
            (string script, out string err, out int code, int _) =>
            {
                psCalls++;
                capturedScript = script;
                err = "";
                code = 0;
                return batchJson;
            });

        var results = manager.SetIPv6Binding(new[] { "Ethernet", "Wi-Fi", "VPN" }, enabled: false);

        Assert.Equal(1, psCalls);
        Assert.Contains("Get-NetAdapterBinding -ComponentId ms_tcpip6", capturedScript, StringComparison.Ordinal);
        Assert.Contains("Disable-NetAdapterBinding -InputObject $target[0]", capturedScript, StringComparison.Ordinal);
        Assert.Equal(3, results.Count);

        Assert.Equal("Ethernet", results[0].AdapterName);
        Assert.True(results[0].Success);

        Assert.Equal("Wi-Fi", results[1].AdapterName);
        Assert.False(results[1].Success);
        Assert.Equal("Adapter not found", results[1].Message);

        Assert.Equal("VPN", results[2].AdapterName);
        Assert.True(results[2].Success);
    }

    [Fact]
    public void SetIPv6PrivacyBatch_RunsSinglePowerShellAndReportsPerAdapterPartialFailures()
    {
        string batchJson = JsonSerializer.Serialize(new
        {
            Results = new object[]
            {
                new { Name = "Ethernet", Success = false, Message = "This operation requires elevation." },
                new { Name = "Wi-Fi", Success = true, Message = "" }
            }
        });

        int psCalls = 0;
        string capturedScript = "";
        var manager = new AdapterToggleManager(
            (string script, out string err, out int code, int _) =>
            {
                psCalls++;
                capturedScript = script;
                err = "";
                code = 0;
                return batchJson;
            });

        var results = manager.SetIPv6Privacy(new[] { "Ethernet", "Wi-Fi" }, enabled: true);

        Assert.Equal(1, psCalls);
        Assert.Contains("Set-NetIPInterface -InputObject $target[0] -RandomizeIdentifiers Enabled", capturedScript, StringComparison.Ordinal);
        Assert.Equal(2, results.Count);

        Assert.False(results[0].Success);
        Assert.Equal("错误：需要以管理员身份运行本程序。", results[0].Message);
        Assert.True(results[1].Success);
    }

    [Fact]
    public void SetNetBiosBatch_RunsSinglePowerShellPreservesBracedGuidAndReportsPartialFailures()
    {
        string batchJson = JsonSerializer.Serialize(new
        {
            Results = new object[]
            {
                new { Name = "Ethernet", Success = true, Message = "" },
                new { Name = "VirtualBox", Success = false, Message = "NetBIOS registry key not found: HKLM:\\...\\Tcpip_{deadbeef}" }
            }
        });

        int psCalls = 0;
        string capturedScript = "";
        var manager = new AdapterToggleManager(
            (string script, out string err, out int code, int _) =>
            {
                psCalls++;
                capturedScript = script;
                err = "";
                code = 0;
                return batchJson;
            });

        var results = manager.SetNetBios(new[] { "Ethernet", "VirtualBox" }, option: 2);

        Assert.Equal(1, psCalls);
        Assert.Contains("Tcpip_{$guid}", capturedScript, StringComparison.Ordinal);
        Assert.DoesNotContain("Tcpip_$guid", capturedScript, StringComparison.Ordinal);
        Assert.Contains("-Name 'NetbiosOptions' -Value 2 -Type DWord", capturedScript, StringComparison.Ordinal);

        Assert.Equal(2, results.Count);
        Assert.True(results[0].Success);
        Assert.False(results[1].Success);
        Assert.Contains("NetBIOS registry key not found", results[1].Message, StringComparison.Ordinal);
    }

    [Fact]
    public void BatchWrites_EmptyAdapterList_SkipsPowerShellInvocation()
    {
        int psCalls = 0;
        var manager = new AdapterToggleManager(
            (string _, out string err, out int code, int _) =>
            {
                psCalls++;
                err = "";
                code = 0;
                return "";
            });

        Assert.Empty(manager.SetIPv6Binding(Array.Empty<string>(), true));
        Assert.Empty(manager.SetIPv6Privacy(Array.Empty<string>(), true));
        Assert.Empty(manager.SetNetBios(Array.Empty<string>(), 2));
        Assert.Equal(0, psCalls);
    }

    [Fact]
    public void PrivilegedBatchMutations_RequireExactlyOneLiteralMatch()
    {
        string[] names = { "LAN [2]", "local* adapter" };
        foreach (string script in new[] { AdapterToggleManager.BuildSetIPv6BindingBatchScript(names, false),
            AdapterToggleManager.BuildSetIPv6PrivacyBatchScript(names, false),
            AdapterToggleManager.BuildSetNetBiosBatchScript(names, 2) })
        {
            Assert.Contains("-eq $name", script);
            Assert.Contains("if ($target.Count -ne 1) { throw", script);
            Assert.DoesNotContain("-Name $name", script);
            Assert.DoesNotContain("-InterfaceAlias $name", script);
        }
        string privacy = AdapterToggleManager.BuildSetIPv6PrivacyBatchScript(names, true);
        Assert.Contains("Parameters.ContainsKey('RandomizeIdentifiers')", privacy);
        Assert.DoesNotContain("Set-NetIPv6Protocol", privacy); // never widen to a global change
    }

    [Fact]
    public void BindingBatch_MockedPowerShellSelectsLiteralAliasAndRejectsMissingOrAmbiguousTargets()
    {
        if (!OperatingSystem.IsWindows()) return;
        // Override both network cmdlets with inert test functions in a child PowerShell.
        const string mocks = """
            function Get-NetAdapterBinding {
                [CmdletBinding()] param([string]$ComponentId)
                foreach ($n in @('LAN [1]', 'LAN 1', 'Duplicate', 'Duplicate')) {
                    [PSCustomObject]@{ Name = $n }
                }
            }
            function Disable-NetAdapterBinding {
                [CmdletBinding()] param([object]$InputObject)
                if ($InputObject.Name -ne 'LAN [1]') { throw 'wrong adapter' }
            }
            """;
        var manager = new AdapterToggleManager(
            (string script, out string err, out int code, int timeout) =>
                ProcessRunner.RunPowerShell(mocks + Environment.NewLine + script, out err, out code, timeout));
        var rows = manager.SetIPv6Binding(new[] { "LAN [1]", "Duplicate", "Missing" }, false);
        Assert.Collection(rows, row => Assert.True(row.Success, row.Message),
            row => Assert.False(row.Success), row => Assert.False(row.Success));
    }

    [Fact]
    public void MissingInterfacePrivacyValue_IsUnknownRatherThanBlank()
    {
        var manager = new AdapterToggleManager(
            (string _, out string err, out int code, int _) =>
            {
                err = "";
                code = 0;
                return """{"Interfaces":[{"InterfaceAlias":"LAN","RandomizeIdentifiers":""}],"Adapters":[{"Name":"LAN"}]}""";
            }, () => new Dictionary<string, int>());
        Assert.Equal("N/A", Assert.Single(manager.GetAdapterToggles()).IPv6PrivacyState);
    }

    [Fact]
    public void BatchScripts_EscapeSingleQuotesSmartQuotesAndSpecialCharacters()
    {
        string[] trickyNames =
        {
            "O'Brien LAN",
            "Lab\u2018Smart\u2019Adapter",
            "Special \u201A\u201B $env:PATH; Remove-Item `n"
        };

        string bindingScript = AdapterToggleManager.BuildSetIPv6BindingBatchScript(trickyNames, true);
        string privacyScript = AdapterToggleManager.BuildSetIPv6PrivacyBatchScript(trickyNames, false);
        string netBiosScript = AdapterToggleManager.BuildSetNetBiosBatchScript(trickyNames, 2);

        foreach (string script in new[] { bindingScript, privacyScript, netBiosScript })
        {
            Assert.Contains("'O''Brien LAN'", script, StringComparison.Ordinal);
            Assert.Contains("'Lab\u2018\u2018Smart\u2019\u2019Adapter'", script, StringComparison.Ordinal);
            Assert.Contains("'Special \u201A\u201A\u201B\u201B $env:PATH; Remove-Item `n'", script, StringComparison.Ordinal);
            Assert.Contains("ConvertTo-Json -Depth 4 -Compress", script, StringComparison.Ordinal);
        }
    }
}
