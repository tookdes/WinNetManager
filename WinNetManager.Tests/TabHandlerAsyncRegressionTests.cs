using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Xunit;

namespace WinNetManager.Tests;

public class TabHandlerAsyncRegressionTests
{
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

    private static string ReadView(string fileName) =>
        File.ReadAllText(Path.Combine(RepoRoot(), "Views", fileName));

    private static string ExtractMethodBody(string source, string signaturePattern)
    {
        var match = Regex.Match(source, signaturePattern, RegexOptions.Multiline);
        Assert.True(match.Success, $"Expected method matching pattern: {signaturePattern}");

        int braceStart = source.IndexOf('{', match.Index + match.Length - 1);
        Assert.True(braceStart >= 0, $"Opening brace not found for: {signaturePattern}");

        int depth = 0;
        for (int i = braceStart; i < source.Length; i++)
        {
            if (source[i] == '{') depth++;
            else if (source[i] == '}')
            {
                depth--;
                if (depth == 0)
                    return source.Substring(braceStart, i - braceStart + 1);
            }
        }

        throw new InvalidOperationException($"Unbalanced braces for: {signaturePattern}");
    }

    [Theory]
    [InlineData("PersistentRouteTab.xaml.cs", @"private\s+async\s+void\s+BtnNew_Click\s*\(")]
    [InlineData("PersistentRouteTab.xaml.cs", @"private\s+async\s+void\s+BtnEdit_Click\s*\(")]
    [InlineData("FirewallTab.xaml.cs", @"private\s+async\s+void\s+BtnNew_Click\s*\(")]
    [InlineData("FirewallTab.xaml.cs", @"private\s+async\s+void\s+BtnEdit_Click\s*\(")]
    [InlineData("ConnectionNameTab.xaml.cs", @"private\s+async\s+void\s+BtnRename_Click\s*\(")]
    [InlineData("GhostAdapterTab.xaml.cs", @"private\s+async\s+void\s+BtnRemove_Click\s*\(")]
    public void TargetTabHandlers_UseAsyncVoidBusyGuardStatusAndIsLoaded(string fileName, string signaturePattern)
    {
        string source = ReadView(fileName);
        string body = ExtractMethodBody(source, signaturePattern);

        Assert.Contains("using var operation = _mutations.TryEnter();", body, StringComparison.Ordinal);
        Assert.Contains("if (operation is null) return;", body, StringComparison.Ordinal);
        Assert.Contains("override bool IsEnabledCore", source, StringComparison.Ordinal);
        Assert.Contains("SetStatus(", body, StringComparison.Ordinal);
        Assert.Contains("if (!IsLoaded) return;", body, StringComparison.Ordinal);
        Assert.DoesNotContain("ConfigureAwait(false)", source, StringComparison.Ordinal);
    }

    [Fact]
    public void PersistentRouteTab_OffloadsGetInterfacesToTaskRun()
    {
        string source = ReadView("PersistentRouteTab.xaml.cs");

        foreach (string sig in new[]
        {
            @"private\s+async\s+void\s+BtnNew_Click\s*\(",
            @"private\s+async\s+void\s+BtnEdit_Click\s*\("
        })
        {
            string body = ExtractMethodBody(source, sig);
            Assert.Contains("await Task.Run(() => _manager.GetInterfaces())", body, StringComparison.Ordinal);
            string withoutTaskRun = body.Replace("Task.Run(() => _manager.GetInterfaces())", "", StringComparison.Ordinal);
            Assert.DoesNotContain("_manager.GetInterfaces()", withoutTaskRun, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void FirewallTab_OffloadsGetInterfacesToTaskRunViaAsyncHelper()
    {
        string source = ReadView("FirewallTab.xaml.cs");
        string helperBody = ExtractMethodBody(source, @"private\s+async\s+Task<List<string>>\s+GetInterfaceAliasesAsync\s*\(");

        Assert.Contains("await Task.Run(() => _routing.GetInterfaces()", helperBody, StringComparison.Ordinal);
        Assert.DoesNotContain("GetInterfaceAliases()", source, StringComparison.Ordinal);

        string newBody = ExtractMethodBody(source, @"private\s+async\s+void\s+BtnNew_Click\s*\(");
        string editBody = ExtractMethodBody(source, @"private\s+async\s+void\s+BtnEdit_Click\s*\(");
        Assert.Contains("await GetInterfaceAliasesAsync()", newBody, StringComparison.Ordinal);
        Assert.Contains("await GetInterfaceAliasesAsync()", editBody, StringComparison.Ordinal);
    }

    [Fact]
    public void ConnectionNameTab_OffloadsRenameConnectionToTaskRun()
    {
        string source = ReadView("ConnectionNameTab.xaml.cs");
        string body = ExtractMethodBody(source, @"private\s+async\s+void\s+BtnRename_Click\s*\(");

        Assert.Matches(@"await\s+Task\.Run\(\(\)\s*=>\s*ConnectionNameService\.RenameConnection\(", body);
        string withoutTaskRun = Regex.Replace(body, @"Task\.Run\(\(\)\s*=>\s*ConnectionNameService\.RenameConnection\([^)]*\)\)", "");
        Assert.DoesNotContain("ConnectionNameService.RenameConnection(", withoutTaskRun, StringComparison.Ordinal);
        int notification = body.IndexOf("ConnectionNameService.RaiseConnectionsChanged();", StringComparison.Ordinal);
        Assert.True(notification > body.IndexOf("await Task.Run", StringComparison.Ordinal));
        Assert.True(notification < body.IndexOf("if (!IsLoaded) return;", StringComparison.Ordinal));
        Assert.Contains("if (ok && owner?.IsLoaded == true)", body, StringComparison.Ordinal);
    }

    [Fact]
    public void GhostAdapterTab_OffloadsRemoveDeviceLoopToTaskRunWithoutUiAccess()
    {
        string source = ReadView("GhostAdapterTab.xaml.cs");
        string body = ExtractMethodBody(source, @"private\s+async\s+void\s+BtnRemove_Click\s*\(");

        int taskRunIndex = body.IndexOf("await Task.Run(", StringComparison.Ordinal);
        Assert.True(taskRunIndex >= 0, "Expected await Task.Run(...) in BtnRemove_Click.");

        string taskRunBlock = ExtractMethodBody(body[taskRunIndex..], @"await\s+Task\.Run\s*\(");
        Assert.Contains("GhostAdapterService.RemoveDevice(", taskRunBlock, StringComparison.Ordinal);
        Assert.DoesNotContain("AdapterGrid", taskRunBlock, StringComparison.Ordinal);
        Assert.DoesNotContain("_adapters", taskRunBlock, StringComparison.Ordinal);
        Assert.DoesNotContain("CopyableMessageBox", taskRunBlock, StringComparison.Ordinal);
        Assert.DoesNotContain("SetStatus(", taskRunBlock, StringComparison.Ordinal);

        string outsideTaskRun = body.Replace(taskRunBlock, "", StringComparison.Ordinal);
        Assert.DoesNotContain("GhostAdapterService.RemoveDevice(", outsideTaskRun, StringComparison.Ordinal);
    }

    [Fact]
    public void OffloadedWork_PreservesDispatcherThreadAndStaysResponsive()
    {
        int dispatcherThreadId = -1;
        int backgroundThreadId = -1;
        int continuationThreadId = -1;
        int uiTicksWhileBackgroundRunning = 0;

        var backgroundStarted = new ManualResetEventSlim(false);
        var allowBackgroundFinish = new ManualResetEventSlim(false);
        var done = new ManualResetEventSlim(false);
        Exception? failure = null;

        var uiThread = new Thread(() =>
        {
            var syncCtx = new SingleThreadSynchronizationContext();
            SynchronizationContext.SetSynchronizationContext(syncCtx);
            dispatcherThreadId = Environment.CurrentManagedThreadId;

            async void RunHandler()
            {
                try
                {
                    await Task.Run(() =>
                    {
                        backgroundThreadId = Environment.CurrentManagedThreadId;
                        backgroundStarted.Set();
                        Assert.True(allowBackgroundFinish.Wait(TimeSpan.FromSeconds(5)), "Background work was not released by dispatcher loop.");
                    });
                    continuationThreadId = Environment.CurrentManagedThreadId;
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
                finally
                {
                    syncCtx.Complete();
                    done.Set();
                }
            }

            RunHandler();

            while (syncCtx.TryRunNext(10))
            {
                if (backgroundStarted.IsSet && !allowBackgroundFinish.IsSet)
                {
                    uiTicksWhileBackgroundRunning++;
                    if (uiTicksWhileBackgroundRunning >= 3)
                        allowBackgroundFinish.Set();
                }
            }
        });

        uiThread.Start();
        Assert.True(done.Wait(TimeSpan.FromSeconds(5)), "Dispatcher loop did not complete in time.");
        uiThread.Join();

        Assert.Null(failure);
        Assert.NotEqual(dispatcherThreadId, backgroundThreadId);
        Assert.Equal(dispatcherThreadId, continuationThreadId);
        Assert.True(uiTicksWhileBackgroundRunning >= 3, $"Expected >= 3 dispatcher ticks while background work was blocked, observed {uiTicksWhileBackgroundRunning}.");
    }

    [Fact]
    public async Task MutationGate_HoldsAcrossAwaitAndReleasesAfterException()
    {
        var changes = new List<bool>();
        WinNetManager.Views.TabMutationGate gate = null!;
        gate = new(() => changes.Add(gate.IsBusy));
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task Mutate()
        {
            using var lease = gate.TryEnter();
            Assert.NotNull(lease);
            await done.Task;
            throw new InvalidOperationException("test");
        }
        var pending = Mutate();
        Assert.True(gate.IsBusy);
        Assert.Null(gate.TryEnter());
        done.SetResult();
        await Assert.ThrowsAsync<InvalidOperationException>(() => pending);
        Assert.False(gate.IsBusy);
        var first = gate.TryEnter();
        Assert.NotNull(first);
        first!.Dispose();
        using var next = gate.TryEnter();
        first.Dispose(); // Old leases must not release a newer operation.
        Assert.True(gate.IsBusy);
        Assert.Equal(new[] { true, false, true, false, true }, changes);
    }

    [Theory]
    [InlineData("ConnectionNameTab.xaml.cs", "BtnDelete_Click")]
    [InlineData("FirewallTab.xaml.cs", "BtnDelete_Click")]
    [InlineData("FirewallTab.xaml.cs", "SetEnabledAsync")]
    [InlineData("PersistentRouteTab.xaml.cs", "BtnDelete_Click")]
    [InlineData("PersistentRouteTab.xaml.cs", "BtnApply_Click")]
    [InlineData("PersistentRouteTab.xaml.cs", "BtnCancelChanges_Click")]
    [InlineData("PersistentRouteTab.xaml.cs", "BtnImport_Click")]
    [InlineData("PersistentRouteTab.xaml.cs", "BtnSourceReturn_Click")]
    [InlineData("PersistentRouteTab.xaml.cs", "MenuSyncDynamicGateway_Click")]
    public void CompetingMutations_UseTheSameLease(string file, string name)
    {
        string body = ExtractMethodBody(ReadView(file), @"private\s+(?:async\s+)?(?:void|Task)\s+" + name + @"\s*\(");
        Assert.Contains("using var operation = _mutations.TryEnter();", body, StringComparison.Ordinal);
        Assert.Contains("if (operation is null) return;", body, StringComparison.Ordinal);
    }

    private sealed class SingleThreadSynchronizationContext : SynchronizationContext
    {
        private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = new();

        public override void Post(SendOrPostCallback d, object? state)
        {
            if (!_queue.IsAddingCompleted)
                _queue.Add((d, state));
        }

        public void Complete() => _queue.CompleteAdding();

        public bool TryRunNext(int timeoutMs)
        {
            if (_queue.IsCompleted)
                return false;

            if (_queue.TryTake(out var item, timeoutMs))
                item.Callback(item.State);

            return !_queue.IsCompleted;
        }
    }
}
