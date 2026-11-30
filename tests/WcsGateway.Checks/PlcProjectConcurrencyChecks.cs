using Microsoft.Extensions.Logging.Abstractions;
using WcsGateway.Configuration;
using WcsGateway.S7;
using WcsGateway.S7.Profiles;
using WcsGateway.S7.Transport;

internal static class PlcProjectConcurrencyChecks
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    public static async Task RunAsync(string root)
    {
        const string leftProject = "plc-left";
        const string rightProject = "plc-right";
        const string lateProject = "plc-late";
        var directory = Directory.CreateTempSubdirectory("wcs-plc-projects-");
        var profiles = new S7ProfileRegistry(Path.Combine(root, "backend", "WcsGateway", "config", "plc-profiles.json"));
        var options = new GatewayOptions { ConfigFile = Path.Combine(directory.FullName, "connections.json") };
        var stores = new ProjectConnectionStores(options, root, profiles);
        var left = new FakeClient(blockDisposal: true);
        var right = new FakeClient();
        var late = new FakeClient();
        var manager = new S7ConnectionManager(stores, profiles, new FakeFactory(left, right, late),
            new S7PollingOptions(), NullLoggerFactory.Instance);
        try
        {
            await manager.StartAsync(CancellationToken.None);
            var leftDevice = await manager.CreateAsync(leftProject, Request("left", 1102));
            await left.Opened.Task.WaitAsync(Timeout);
            var disconnect = manager.DisconnectAsync(leftProject, leftDevice.Id);
            await left.Disposing.Task.WaitAsync(Timeout);

            var reconnect = manager.ConnectAsync(leftProject, leftDevice.Id);
            Check(!reconnect.IsCompleted && !stores.For(leftProject).Load().Single().Enabled,
                "A second write in the same project must wait for disconnect to finish");

            var rightDevice = await manager.CreateAsync(rightProject, Request("right", 1103)).WaitAsync(Timeout);
            await right.Opened.Task.WaitAsync(Timeout);
            Check(stores.For(rightProject).Load().Single().Id == rightDevice.Id && !disconnect.IsCompleted,
                "A blocked project must not delay persistence or session start in another project");

            using var shutdownWait = new CancellationTokenSource();
            var canceledWait = manager.StopAsync(shutdownWait.Token);
            Check(!canceledWait.IsCompleted, "Shutdown must await earlier admitted writes");
            shutdownWait.Cancel();
            try
            {
                await canceledWait;
                throw new InvalidOperationException("Canceling the wait must cancel the caller's shutdown task");
            }
            catch (OperationCanceledException) when (shutdownWait.IsCancellationRequested) { }

            var shutdown = manager.StopAsync(CancellationToken.None);
            Check(!shutdown.IsCompleted, "Canceling one wait must not abandon the shared shutdown");
            try
            {
                await manager.CreateAsync(rightProject, Request("late", 1104));
                throw new InvalidOperationException("Shutdown must refuse new writes");
            }
            catch (S7GatewayStoppingException) { }

            stores.For(lateProject).Save([ConnectionRequestValidator.Validate(Request("late", 1104), profiles)]);
            Check(manager.List(lateProject).Single().State == "offline",
                "A project first read during shutdown must not start its configured sessions");
            left.ReleaseDisposal.TrySetResult();
            await disconnect.WaitAsync(Timeout);
            var reconnected = await reconnect.WaitAsync(Timeout);
            await shutdown.WaitAsync(Timeout);
            Check(stores.For(leftProject).Load().Single().Enabled,
                "An already admitted reconnect must persist after the earlier disconnect");
            Check(reconnected?.State == "offline" && left.OpenCount == 1 && late.OpenCount == 0 &&
                    right.Disposed.Task.IsCompletedSuccessfully &&
                    manager.List(rightProject).Single().State == "offline",
                "Shutdown must close other sessions and prevent any new run");
        }
        finally
        {
            left.ReleaseDisposal.TrySetResult();
            await manager.StopAsync(CancellationToken.None).WaitAsync(Timeout);
            directory.Delete(recursive: true);
        }
        Console.WriteLine("PASS: PLC writes are serialized per project, run independently between projects, and drain safely on shutdown.");
    }

    private static ConnectionRequest Request(string name, int port) => new()
    {
        Name = name,
        IpAddress = "127.0.0.1",
        Port = port,
        Blocks = [new() { Name = "Raw", Decoder = "raw", ReadLength = 2 }]
    };

    private static void Check(bool result, string message)
    {
        if (!result) throw new InvalidOperationException(message);
    }

    private sealed class FakeFactory(FakeClient left, FakeClient right, FakeClient late) : IPlcClientFactory
    {
        public IPlcClient Create(ConnectionConfig config) => config.Name switch
        {
            "left" => left,
            "right" => right,
            "late" => late,
            _ => throw new InvalidOperationException($"Unexpected test device {config.Name}")
        };
    }

    private sealed class FakeClient(bool blockDisposal = false) : IPlcClient
    {
        private int _openCount;
        public TaskCompletionSource Opened { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Disposing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseDisposal { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int OpenCount => Volatile.Read(ref _openCount);
        public bool IsConnected { get; private set; }

        public Task OpenAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _openCount);
            IsConnected = true;
            Opened.TrySetResult();
            return Task.CompletedTask;
        }

        public Task<byte[]> ReadAsync(string area, int dbNumber, int startAddress, int lengthBytes,
            CancellationToken cancellationToken) => Task.FromResult(new byte[lengthBytes]);

        public void Dispose()
        {
            Disposing.TrySetResult();
            if (blockDisposal) ReleaseDisposal.Task.GetAwaiter().GetResult();
            IsConnected = false;
            Disposed.TrySetResult();
        }
    }
}
