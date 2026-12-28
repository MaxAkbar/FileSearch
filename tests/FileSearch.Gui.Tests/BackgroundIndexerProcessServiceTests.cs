using FileSearch.Core.Indexing;
using FileSearch.Core.Walker;
using FileSearch.Gui.Services;

namespace FileSearch.Gui.Tests;

public sealed class BackgroundIndexerProcessServiceTests
{
    [Fact]
    public async Task SendsQuickCommandsWithShortTimeout()
    {
        var calls = new List<IpcCall>();
        var service = CreateService(calls);

        await service.GetStatusAsync(TestContext.Current.CancellationToken);

        var call = Assert.Single(calls);
        Assert.Equal(BackgroundIndexerCommand.GetStatus, call.Command);
        Assert.Equal(TimeSpan.FromSeconds(1), call.Timeout);
    }

    [Fact]
    public async Task SendsMutationCommandsWithLongerTimeout()
    {
        var calls = new List<IpcCall>();
        var service = CreateService(calls);

        await service.RemoveLocationAsync(@"C:\Code", TestContext.Current.CancellationToken);

        var call = Assert.Single(calls);
        Assert.Equal(BackgroundIndexerCommand.RemoveLocation, call.Command);
        Assert.Equal(TimeSpan.FromSeconds(10), call.Timeout);
    }

    [Fact]
    public async Task SendsMaintenanceCommandsWithMaintenanceTimeout()
    {
        var calls = new List<IpcCall>();
        var service = CreateService(calls);

        await service.CompactDatabaseAsync(TestContext.Current.CancellationToken);
        await service.ValidateRootAsync(
            new IndexedLocation(Path.GetTempPath(), new WalkerOptions(), WatchEnabled: false),
            TestContext.Current.CancellationToken);
        await service.RefreshSemanticRootAsync(
            new IndexedLocation(Path.GetTempPath(), new WalkerOptions(), WatchEnabled: false),
            TestContext.Current.CancellationToken);

        Assert.Contains(calls, call =>
            call.Command == BackgroundIndexerCommand.CompactDatabase &&
            call.Timeout == TimeSpan.FromSeconds(90));
        Assert.Contains(calls, call =>
            call.Command == BackgroundIndexerCommand.ValidateRoot &&
            call.Timeout == TimeSpan.FromSeconds(90));
        Assert.Contains(calls, call =>
            call.Command == BackgroundIndexerCommand.RefreshSemanticRoot &&
            call.Timeout == TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task AbsentWorkerSkipsShutdownAndPolling()
    {
        var name = $@"Local\FileSearch.Tests.{Guid.NewGuid():N}";
        var service = new BackgroundIndexerProcessService(
            (_, _, _) => throw new InvalidOperationException("Unexpected IPC request."),
            (_, _) => throw new InvalidOperationException("Unexpected polling delay."),
            () => BackgroundIndexerProcessService.WorkerPresent(name));

        Assert.True(await service.ShutdownIfRunningAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ShutdownWaitsForWorkerMutexEvenAfterAcknowledgment()
    {
        var name = $@"Local\FileSearch.Tests.{Guid.NewGuid():N}";
        using var worker = new Mutex(false, name);
        var elapsed = TimeSpan.Zero;
        var service = new BackgroundIndexerProcessService(
            (request, _, _) =>
            {
                Assert.Equal(BackgroundIndexerCommand.Shutdown, request.Command);
                return Task.FromResult<BackgroundIndexerResponse?>(new(true, "Shutting down."));
            },
            (delay, _) =>
            {
                elapsed += delay;
                if (elapsed >= TimeSpan.FromSeconds(5))
                    worker.Dispose();
                return Task.CompletedTask;
            },
            () => BackgroundIndexerProcessService.WorkerPresent(name));

        Assert.True(await service.ShutdownIfRunningAsync(TestContext.Current.CancellationToken));
        Assert.Equal(TimeSpan.FromSeconds(5), elapsed);
        Assert.False(BackgroundIndexerProcessService.WorkerPresent(name));
    }

    [Fact]
    public async Task StartingWorkerWithoutPipeIsNotTreatedAsStopped()
    {
        var name = $@"Local\FileSearch.Tests.{Guid.NewGuid():N}";
        using var worker = new Mutex(false, name);
        var service = new BackgroundIndexerProcessService(
            (_, _, _) => Task.FromResult<BackgroundIndexerResponse?>(null),
            (_, _) => Task.CompletedTask,
            () => BackgroundIndexerProcessService.WorkerPresent(name));

        Assert.False(await service.ShutdownIfRunningAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ShutdownReturnsFalseWhenWorkerStillPresentAfterPolling()
    {
        var calls = new List<IpcCall>();
        var service = CreateService(calls);

        var stopped = await service.ShutdownIfRunningAsync(TestContext.Current.CancellationToken);

        Assert.False(stopped);
        Assert.Equal(1, calls.Count(call => call.Command == BackgroundIndexerCommand.Shutdown));
        Assert.DoesNotContain(calls, call => call.Command == BackgroundIndexerCommand.Ping);
        Assert.Contains(calls, call =>
            call.Command == BackgroundIndexerCommand.Shutdown &&
            call.Timeout == TimeSpan.FromSeconds(5));
    }

    private static BackgroundIndexerProcessService CreateService(List<IpcCall> calls) =>
        new(
            (request, timeout, _) =>
            {
                calls.Add(new IpcCall(request.Command, timeout));
                var validation = request.Command == BackgroundIndexerCommand.ValidateRoot
                    ? IndexValidationResult.Create(
                        request.Location?.Root ?? string.Empty,
                        DateTime.UtcNow,
                        filesChecked: 0,
                        filesMatched: 0,
                        missingFromIndex: 0,
                        changedSinceIndex: 0,
                        missingFromDisk: 0,
                        failedChecks: 0)
                    : null;

                return Task.FromResult<BackgroundIndexerResponse?>(new BackgroundIndexerResponse(
                    true,
                    "ok",
                    ValidationResult: validation));
            },
            (_, _) => Task.CompletedTask,
            () => true);

    private sealed record IpcCall(BackgroundIndexerCommand Command, TimeSpan Timeout);
}
