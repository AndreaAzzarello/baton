using System.Security.Cryptography;
using Baton.Core;
using Baton.Core.Net;

namespace Baton.Tests;

/// <summary>
/// The adaptive number of connections: a download starts with four and climbs to the user's number, which is the most it uses and
/// which stands in doubt. The policy is pure (time and counters are arguments), so most tests run a small simulated network.
/// </summary>
public sealed class ConnectionRampTests
{
    private const double Step = 0.025;

    /// <summary>
    /// A simulated network: <paramref name="speed"/> gives the speed of connection i (MB/s) from the number of connections that
    /// are open and the age of that connection (for a slow start). Runs until the climb is over or time runs out.
    /// </summary>
    private static ConnectionRamp Run(int maximum, Func<int, int, double, double> speed, double seconds = 30, int start = 4)
    {
        var ramp = new ConnectionRamp(maximum, start);
        var bytes = new long[maximum];
        var openedAt = new double?[maximum];
        long total = 0;
        for (var now = 0.0; now < seconds && !ramp.Done; now += Step)
        {
            var target = ramp.Target;
            for (var i = 0; i < target; i++)
            {
                openedAt[i] ??= now;
                var rate = speed(i, target, now - openedAt[i]!.Value) * 1_000_000;
                var delta = (long)(rate * Step);
                bytes[i] += delta;
                total += delta;
            }
            ramp.Sample(now, total, bytes);
        }
        return ramp;
    }

    private static double SlowStart(double age, double rampSeconds = 0.3) => Math.Min(1, 0.1 + 0.9 * age / rampSeconds);

    [Fact]
    public void StartsWithFour_AndNeverMoreThanTheUsersNumber()
    {
        Assert.Equal(4, new ConnectionRamp(8).Target);
        Assert.Equal(6, Run(6, (_, _, _) => 2).Target); // 4 -> min(8, 6)
        var fixedNumber = new ConnectionRamp(4);
        Assert.True(fixedNumber.Done);
        Assert.Equal(4, fixedNumber.Target);
        Assert.Equal(2, new ConnectionRamp(2).Target);
        Assert.Equal(16, Run(16, (_, _, _) => 2).Target);
    }

    [Fact]
    public void NothingHappensBeforeEveryStartingConnectionHasWarmedUp()
    {
        var ramp = new ConnectionRamp(8);
        var bytes = new long[8];
        for (var now = 0.0; now < 2.5; now += Step)
        {
            bytes[0] += 100_000;
            bytes[1] += 100_000;
            bytes[2] += 100_000;
            bytes[3] += 1_000; // this one never gets going
            ramp.Sample(now, bytes.Sum(), bytes);
        }
        Assert.Equal(4, ramp.Target); // the timeout is 3 s
        for (var now = 2.5; now < 3.5; now += Step)
        {
            bytes[0] += 100_000;
            ramp.Sample(now, bytes.Sum(), bytes);
        }
        Assert.Equal(8, ramp.Target); // a measure that cannot be taken compares nothing: the user's number stands
    }

    [Fact]
    public void ConnectionsLimitedOneByOne_ClimbToEight()
    {
        // S1: every connection has its own limit: eight go twice as fast as four.
        var ramp = Run(8, (_, _, _) => 2);
        Assert.Equal(8, ramp.Target);
        Assert.True(ramp.Done);
    }

    [Fact]
    public void ASharedLink_KeepsEight_ItIsNotWorthMoreButItDoesNoHarm()
    {
        // S2: one link of 40 MB/s: four connections already fill it, eight give the same.
        var ramp = Run(8, (_, target, _) => 40.0 / target);
        Assert.Equal(8, ramp.Target);
        Assert.True(ramp.Done);
    }

    [Fact]
    public void ASmallGain_DoesNotBringItBackToFour()
    {
        // Eight connections give 20 % more than four (less than the 40 % that four more connections must bring, but no loss).
        var ramp = Run(8, (_, target, _) => target == 4 ? 4.0 : 2.4);
        Assert.Equal(8, ramp.Target);
        Assert.True(ramp.Done);
    }

    [Fact]
    public void ARealFall_GoesBackToFour()
    {
        // S9: above four open requests the server halves the total (16 -> 8 MB/s).
        var ramp = Run(8, (_, target, _) => target > 4 ? 1.0 : 4.0);
        Assert.Equal(4, ramp.Target);
        Assert.True(ramp.Done);
    }

    [Fact]
    public void AFallOfTwoPercent_IsNotAFall_ButItEndsTheClimbAtEight()
    {
        var ramp = Run(8, (_, target, _) => target > 4 ? 4.0 * 0.49 : 4.0); // eight give 2 % less than four
        Assert.Equal(8, ramp.Target);
        Assert.True(ramp.Done);
    }

    [Fact]
    public void ASlowStart_IsNotReadAsAFall_ButARealFallStillIs()
    {
        // The speed of a new connection grows from 10 % to its limit in 300 ms (the warm-up of 256 KiB and the 1 s before the
        // second measure keep the slow start of the added connections out of it).
        Assert.Equal(8, Run(8, (_, _, age) => 2 * SlowStart(age)).Target); // S1r
        Assert.Equal(8, Run(8, (_, target, age) => Math.Min(4, 40.0 / target) * SlowStart(age)).Target);
        Assert.Equal(4, Run(8, (_, target, age) => (target > 4 ? 1.0 : 4.0) * SlowStart(age)).Target); // S9r
    }

    [Fact]
    public void TheSecondMeasureWaitsOneSecondEvenWhenTheNewConnectionsWarmUpAtOnce()
    {
        var ramp = new ConnectionRamp(8);
        var bytes = new long[8];
        long total = 0;
        double now = 0;
        // Four fast connections: warm and measured, the target doubles.
        for (; ramp.Target == 4 && now < 5; now += Step)
        {
            for (var i = 0; i < 4; i++)
            {
                bytes[i] += 100_000;
                total += 100_000;
            }
            ramp.Sample(now, total, bytes);
        }
        Assert.Equal(8, ramp.Target);
        var stepAt = now;
        // The new ones deliver a lot at once: still nothing for one second, whatever they do.
        for (; now < stepAt + 0.95; now += Step)
        {
            for (var i = 0; i < 8; i++)
            {
                bytes[i] += 10_000_000; // a huge gain
                total += 10_000_000;
            }
            ramp.Sample(now, total, bytes);
            Assert.False(ramp.Done, $"decided {now - stepAt:N2} s after the step");
        }
        for (; now < stepAt + 1.5; now += Step)
        {
            for (var i = 0; i < 8; i++)
            {
                bytes[i] += 10_000_000;
                total += 10_000_000;
            }
            ramp.Sample(now, total, bytes);
        }
        Assert.True(ramp.Done);
    }

    [Fact]
    public void ARefusalOfAnAddedConnection_EndsTheClimbAtTheOnesThatDeliver()
    {
        var ramp = new ConnectionRamp(8);
        var bytes = new long[8];
        long total = 0;
        for (var now = 0.0; ramp.Target == 4 && now < 5; now += Step)
        {
            for (var i = 0; i < 4; i++)
            {
                bytes[i] += 100_000;
                total += 100_000;
            }
            ramp.Sample(now, total, bytes);
        }
        Assert.Equal(8, ramp.Target);
        ramp.Refused(4);
        Assert.Equal(4, ramp.Target);
        Assert.True(ramp.Done);
        ramp.Refused(1); // after the end nothing changes
        Assert.Equal(4, ramp.Target);
    }

    [Fact]
    public void ARefusal_NeverGoesBelowOneConnection()
    {
        var ramp = new ConnectionRamp(8);
        ramp.Refused(0);
        Assert.Equal(1, ramp.Target);
    }

    [Fact]
    public void TheTargetOnlyMovesAtDoublings_AndNeverPassesTheMaximum()
    {
        var seen = new HashSet<int>();
        var ramp = new ConnectionRamp(16);
        var bytes = new long[16];
        long total = 0;
        for (var now = 0.0; now < 30 && !ramp.Done; now += Step)
        {
            for (var i = 0; i < ramp.Target; i++)
            {
                bytes[i] += 50_000;
                total += 50_000;
            }
            ramp.Sample(now, total, bytes);
            seen.Add(ramp.Target);
        }
        Assert.Subset(new HashSet<int> { 4, 8, 16 }, seen);
        Assert.Equal(16, ramp.Target);
    }
}

/// <summary>The same policy inside the engine, against a server that caps the connections.</summary>
public sealed class ConnectionRampJobTests : IAsyncLifetime
{
    private TestFileServer _server = null!;
    private readonly HttpClient _http = DownloadService.CreateHttpClient();
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dm-tests", Guid.NewGuid().ToString("N"));

    public async Task InitializeAsync() => _server = await TestFileServer.StartAsync();

    public async Task DisposeAsync()
    {
        await _server.DisposeAsync();
        _http.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private static EngineOptions Options(bool adaptive) => new()
    {
        MaxConnections = 8,
        MinSegmentSize = 256 * 1024,
        BufferSize = 16 * 1024,
        ReadTimeout = TimeSpan.FromSeconds(10),
        MaxRetries = 6,
        RetryBaseDelay = TimeSpan.FromMilliseconds(100),
        CheckpointInterval = TimeSpan.FromMilliseconds(200),
        AdaptiveConnections = adaptive,
    };

    private async Task<(ServedFile File, int Peak)> RunAsync(string name, ServedFile file, bool adaptive)
    {
        var job = new DownloadJob(new DownloadRecord { Id = 1, Url = _server.Add(name, file), Directory = _dir }, _http, new RateLimiter(), Options(adaptive));
        var run = job.RunAsync(CancellationToken.None);
        var peak = 0;
        while (!run.IsCompleted)
        {
            peak = Math.Max(peak, job.ActiveConnections);
            await Task.Delay(5);
        }
        await run.WaitAsync(TimeSpan.FromSeconds(120));
        Assert.Equal(file.Sha256, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(_dir, name)))));
        return (file, peak);
    }

    private static ServedFile Big(int megabytes, int perConnection) => new()
    {
        Content = TestFileServer.RandomBytes(megabytes * 1024 * 1024, 11),
        Throttle = _ => perConnection,
    };

    [Fact]
    public async Task AServerThatAllowsFour_RefusesOnlyTheFourAddedConnections_AndTheFileIsComplete()
    {
        var file = Big(24, 4 * 1024 * 1024);
        file.MaxConcurrent = 4;
        var (served, _) = await RunAsync("cap4.bin", file, adaptive: true);
        Assert.InRange(served.CapRefusals, 1, 4); // each added connection asks once and is not sent again
    }

    [Fact]
    public async Task WithoutTheClimb_TheAddedConnectionsAskAgainAndAgain()
    {
        var file = Big(24, 4 * 1024 * 1024);
        file.MaxConcurrent = 4;
        var (served, _) = await RunAsync("cap4-old.bin", file, adaptive: false);
        Assert.True(served.CapRefusals > 4, $"{served.CapRefusals} refusals");
    }

    [Fact]
    public async Task AServerWithoutLimits_SeesEightConnections()
    {
        var (_, peak) = await RunAsync("free.bin", Big(32, 2 * 1024 * 1024), adaptive: true);
        Assert.Equal(8, peak);
    }

    [Fact]
    public async Task ASmallFile_StartsWithAllItsConnectionsAtOnce()
    {
        var (_, peak) = await RunAsync("small.bin", Big(8, 1024 * 1024), adaptive: true);
        Assert.Equal(8, peak);
    }
}
