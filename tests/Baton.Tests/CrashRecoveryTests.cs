using System.Diagnostics;
using Baton.Core;
using Microsoft.Data.Sqlite;

namespace Baton.Tests;

/// <summary>
/// A real download in a separate process (tests/Baton.CrashHost: real DownloadService, real SQLite store, checkpoints every 200 ms) is killed at
/// a random moment after its first saved progress, and a new service resumes from what the database says. The file must be identical.
/// A kill keeps what the system has already accepted, so this proves the saved state never claims bytes that were not written, which is
/// the property saving less often must keep; it does not prove anything about a power cut, which the flush before each save is for.
/// The proof needs a download still running at the kill. The served file is long enough (about 6 s) for the kill window (about 1 s); when a
/// kill still comes after the download ended (a loaded PC) that attempt is not a proof and is made again, and the test fails, saying so,
/// if too few rounds had a part file at the kill.
/// </summary>
public sealed class CrashRecoveryTests(Xunit.Abstractions.ITestOutputHelper output) : IAsyncLifetime
{
    /// <summary>Written in the failure message: the same seed gives the same kill delays.</summary>
    private const int Seed = 20261125;

    private const int Rounds = 20;

    /// <summary>Rounds that must have killed a download in progress (a part file at the kill) for the test to prove anything.</summary>
    private const int MinProofRounds = 15;

    /// <summary>A round whose kill came after the download ended is made again, this many times at most.</summary>
    private const int AttemptsPerRound = 3;

    /// <summary>At the 1 MB/s per connection of <see cref="Slow"/>, four connections take about 6 s: well over the 200 ms to first save plus the 500 ms of kill delay.</summary>
    private const int FileSize = 24_000_000;

    private TestFileServer _server = null!;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "dm-tests", Guid.NewGuid().ToString("N"));

    public async Task InitializeAsync() => _server = await TestFileServer.StartAsync();

    public async Task DisposeAsync()
    {
        await _server.DisposeAsync();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private static string HostPath()
    {
        // tests\Baton.Tests\bin\<configuration>\net10.0\  ->  tests\Baton.CrashHost\bin\<configuration>\net10.0\
        var tfm = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd('\\', '/'));
        var configuration = tfm.Parent!.Name;
        var tests = tfm.Parent!.Parent!.Parent!.Parent!;
        return Path.Combine(tests.FullName, "Baton.CrashHost", "bin", configuration, tfm.Name, "Baton.CrashHost.exe");
    }

    private static long SavedBytes(string databasePath)
    {
        try
        {
            using var db = new SqliteConnection($"Data Source={databasePath};Mode=ReadOnly;Pooling=False");
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT COALESCE(SUM(written), 0) FROM segments;";
            return (long)cmd.ExecuteScalar()!;
        }
        catch (SqliteException)
        {
            return 0;   // not created yet, or locked for a moment
        }
    }

    private static void AssertSavedBytesAreOnDisk(DownloadRecord record, byte[] content, int round)
    {
        Assert.True(record.PartPath is not null && File.Exists(record.PartPath), $"round {round}: no part file left");
        using var part = new FileStream(record.PartPath!, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        foreach (var segment in record.Segments.Where(s => s.Written > 0))
        {
            var data = new byte[segment.Written];
            part.Position = segment.Start;
            part.ReadExactly(data);
            Assert.True(data.AsSpan().SequenceEqual(content.AsSpan((int)segment.Start, (int)segment.Written)),
                $"round {round} (seed {Seed}): the database says {segment.Written} bytes from {segment.Start} were written, the part file differs");
        }
    }

    /// <summary>The hash is read from the file as a stream: the test does not load a 24 MB file into memory next to the timing tests that run with it.</summary>
    private static string Sha256Of(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream));
    }

    /// <summary>1 MB/s per request; the served file is the same bytes each time, so the resumed part can be checked against it.</summary>
    private static ServedFile Slow(int size) => new() { Content = TestFileServer.RandomBytes(size, seed: 7), Throttle = _ => 1_000_000 };

    /// <summary>
    /// The download ended before the kill: the database says completed, or the part file was already moved to its final name (the kill came between
    /// the move and the save). Anything else without a part file is a real loss and fails.
    /// </summary>
    private static bool EndedBeforeTheKill(DownloadRecord record, string folder) =>
        record.Status == DownloadStatus.Completed
        || (record.PartPath is { } part && !File.Exists(part) && Directory.EnumerateFiles(folder).Any(f => !f.EndsWith(".part", StringComparison.Ordinal)));

    [Fact]
    public async Task KilledAtRandomMoments_ResumesToTheSameFile() =>
        await KillAndResume(Slow(FileSize), Rounds, AttemptsPerRound, MinProofRounds, extraKillDelayMs: (_, _) => 0);

    /// <summary>The injected late kill (a loaded PC): those attempts end after the download, are not counted and are made again.</summary>
    [Fact]
    public async Task AKillAfterTheDownloadEnded_IsNotAProof_AndTheRoundIsMadeAgain()
    {
        // 6 MB at 4 x 1 MB/s lasts about 1.5 s: a kill 4 s late finds it finished.
        var (proofs, late) = await KillAndResume(Slow(6_000_000), rounds: 3, attemptsPerRound: 2, minProofRounds: 3,
            extraKillDelayMs: (round, attempt) => round == 1 && attempt == 0 ? 4000 : 0);
        Assert.Equal(1, late);   // the injected kill really came after the end, and was made again
        Assert.Equal(3, proofs);
    }

    [Fact]
    public async Task TooFewRoundsKilledInProgress_FailTheTestWithAClearMessage()
    {
        // Every kill is late: no round proves anything, and the test must say so instead of passing.
        var failure = await Assert.ThrowsAnyAsync<Xunit.Sdk.XunitException>(() => KillAndResume(Slow(6_000_000), rounds: 2, attemptsPerRound: 1, minProofRounds: 1,
            extraKillDelayMs: (_, _) => 4000));
        Assert.Contains("had a part file at the kill", failure.Message);
        Assert.Contains("the test proves nothing", failure.Message);
    }

    /// <summary>Returns the number of rounds that killed a download in progress and resumed it to the same file, and the kills that came after the end.</summary>
    private async Task<(int Proofs, int LateKills)> KillAndResume(ServedFile file, int rounds, int attemptsPerRound, int minProofRounds, Func<int, int, int> extraKillDelayMs)
    {
        var host = HostPath();
        Assert.True(File.Exists(host), $"build tests/Baton.CrashHost first: {host}");
        var url = _server.Add("crash.bin", file);
        var random = new Random(Seed);
        var delays = new List<int>();
        var resumedFrom = new List<long>();
        var lateKills = 0;

        for (var round = 0; round < rounds; round++)
        {
            for (var attempt = 0; attempt < attemptsPerRound; attempt++)
            {
                var folder = Path.Combine(_root, $"r{round}-{attempt}");
                var databasePath = Path.Combine(_root, $"r{round}-{attempt}.db");
                Directory.CreateDirectory(folder);

                var start = new ProcessStartInfo(host) { UseShellExecute = false, CreateNoWindow = true };
                foreach (var argument in new[] { databasePath, folder, url, "200", "4" })
                    start.ArgumentList.Add(argument);
                using var process = Process.Start(start)!;
                try
                {
                    var watch = Stopwatch.StartNew();
                    while (SavedBytes(databasePath) == 0)
                    {
                        Assert.False(process.HasExited, $"the host ended by itself in round {round}");
                        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30), $"no progress saved in 30 s (round {round})");
                        await Task.Delay(5);
                    }
                    var delay = random.Next(0, 500);
                    delays.Add(delay);
                    await Task.Delay(delay + extraKillDelayMs(round, attempt));
                }
                finally
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit();
                }

                // A new life, from the database the dead one left.
                using var store = new DownloadStore(databasePath);
                var record = Assert.Single(store.LoadAll());
                if (EndedBeforeTheKill(record, folder))
                {
                    // Not a kill in the middle of a download: no proof of resuming, the round is made again. It still proves that a download
                    // that ended did end whole: a completion (or a move of the part file) before every byte was written must not pass as "late".
                    var ended = Directory.EnumerateFiles(folder).Where(f => !f.EndsWith(".part", StringComparison.Ordinal)).ToList();
                    Assert.True(ended.Count == 1, $"round {round}: the download ended before the kill but the folder holds {ended.Count} finished files (seed {Seed})");
                    Assert.True(file.Sha256 == Sha256Of(ended[0]),
                        $"round {round}: the download ended before the kill but the file differs (seed {Seed})");
                    lateKills++;
                    continue;
                }

                resumedFrom.Add(record.Segments.Sum(s => s.Written));
                // O6: whatever the dead process saved as written is on disk and equal to the file (it never saved a byte that was still in its buffer).
                AssertSavedBytesAreOnDisk(record, file.Content, round);
                var engine = new EngineOptions
                {
                    MaxConnections = 4, MinSegmentSize = 128 * 1024, BufferSize = 16 * 1024, ReadTimeout = TimeSpan.FromSeconds(10),
                    MaxRetries = 3, RetryBaseDelay = TimeSpan.FromMilliseconds(50), CheckpointInterval = TimeSpan.FromMilliseconds(200),
                };
                await using var service = new DownloadService(store, engineTemplate: engine);
                var fast = new ServedFile { Content = file.Content };   // the resumed part need not be slow
                _server.Add("crash.bin", fast);
                service.Start(record.Id);
                var finish = Stopwatch.StartNew();
                while (service.GetSnapshot(record.Id) is not { Status: DownloadStatus.Completed })
                {
                    Assert.True(finish.Elapsed < TimeSpan.FromSeconds(60), $"round {round} did not finish after the kill (seed {Seed}, delays {string.Join(',', delays)})");
                    await Task.Delay(20);
                }

                var path = service.GetSnapshot(record.Id)!.FinalPath!;
                Assert.True(file.Sha256 == Sha256Of(path),
                    $"round {round}: the resumed file differs (seed {Seed}, kill delays so far {string.Join(',', delays)}, saved {resumedFrom[^1]} of {file.Content.Length} bytes)");
                _server.Add("crash.bin", file);   // slow again for the next round
                break;
            }
        }

        var proofs = resumedFrom.Count;
        var fractions = resumedFrom.Select(b => 100.0 * b / file.Content.Length).DefaultIfEmpty(0).ToList();
        output.WriteLine($"proof rounds: {proofs} of {rounds}, kills after the download ended: {lateKills}, saved at the kill {fractions.Min():0.0}% to {fractions.Max():0.0}% of the file");
        Assert.True(proofs >= minProofRounds,
            $"only {proofs} of {rounds} rounds had a part file at the kill ({lateKills} kills came after the download ended): the test proves nothing about a kill in the middle of a download (needed {minProofRounds}); the PC is too slow for the served file");
        // The rounds really resumed from saved progress, not from nothing.
        Assert.True(resumedFrom.Count(b => b > 0) >= proofs * 9 / 10, $"too few rounds had saved progress: {string.Join(',', resumedFrom)}");
        return (proofs, lateKills);
    }
}
