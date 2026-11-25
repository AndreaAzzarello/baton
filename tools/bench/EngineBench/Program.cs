using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Baton.Core;

namespace Baton.Bench;

/// <summary>
/// One run of the engine against BenchServer, one JSON line on standard output.
///   EngineBench --url URL [--url URL ...] [--connections N] [--pause-at FRACTION] [--data DIR] [--timeout SECONDS] [--keep]
/// Several --url run at the same time (scenario S7: many downloads from one host). --pause-at pauses a single download once that fraction is
/// on disk and starts it again at once (scenario S6). The exit code is 0 when every download completed and its SHA-256 is the server's.
/// </summary>
public static partial class Program
{
    private sealed record Run(
        string Scenario, int Downloads, long Bytes, double Seconds, double FirstByteMs, double MeanMBps, double P50MBps, double P95MBps,
        double CpuSeconds, double PeakMB, long WrittenBytes, long WriteOps, long OtherOps, long DbCommits, bool HashOk, string? Error,
        double LastFirstByteMs, double FirstDoneMs, int PeakConnections);

    public static async Task<int> Main(string[] args)
    {
        var urls = new List<string>();
        var connections = 8;
        var pauseAt = 0.0;
        var timeout = TimeSpan.FromMinutes(20);
        string? data = null;
        var keep = false;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--url": urls.Add(args[++i]); break;
                case "--connections": connections = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
                case "--pause-at": pauseAt = double.Parse(args[++i], CultureInfo.InvariantCulture); break;
                case "--timeout": timeout = TimeSpan.FromSeconds(double.Parse(args[++i], CultureInfo.InvariantCulture)); break;
                case "--data": data = args[++i]; break;
                case "--keep": keep = true; break;
                default:
                    Console.Error.WriteLine($"unknown option {args[i]}");
                    return 2;
            }
        }
        if (urls.Count == 0)
        {
            Console.Error.WriteLine("EngineBench --url URL [--url URL ...] [--connections N] [--pause-at FRACTION] [--data DIR] [--timeout SECONDS] [--keep]");
            return 2;
        }

        var root = data ?? Path.Combine(Path.GetTempPath(), "baton-bench-engine", Guid.NewGuid().ToString("N"));
        var folder = Path.Combine(root, "files");
        Directory.CreateDirectory(folder);
        Run result;
        try
        {
            result = await RunAsync(urls, connections, pauseAt, timeout, root, folder);
        }
        finally
        {
            if (!keep)
            {
                // a run that fails must not leave gigabytes behind
                try { Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
        Console.WriteLine(JsonSerializer.Serialize(result));
        return result.Error is null && result.HashOk ? 0 : 1;
    }

    private static async Task<Run> RunAsync(List<string> urls, int connections, double pauseAt, TimeSpan timeout, string root, string folder)
    {
        using var store = new DownloadStore(Path.Combine(root, "downloads.db"));
        HookCommits(store);
        await using var service = new DownloadService(store);
        var settings = service.Settings;
        settings.MaxConnections = connections;
        settings.MaxConcurrentDownloads = Math.Max(settings.MaxConcurrentDownloads, urls.Count);
        service.UpdateSettings(settings);

        var cpuBefore = Process.GetCurrentProcess().TotalProcessorTime;
        var ioBefore = WrittenBytes();
        var (writeOpsBefore, otherOpsBefore) = Operations();
        var commitsBefore = Interlocked.Read(ref _commits);
        var watch = Stopwatch.StartNew();
        var ids = urls.Select(u => service.Add(u, folder, Path.GetFileName(new Uri(u).AbsolutePath), startNow: true, skipDuplicateCheck: true)).ToList();

        var samples = new List<double>();
        var firstByteMs = -1.0;
        var firstByteOf = new double[ids.Count];
        var doneAt = new double[ids.Count];
        var peakConnections = 0;
        var lastBytes = 0L;
        var lastTime = 0.0;
        var paused = pauseAt <= 0;
        string? error = null;
        while (true)
        {
            await Task.Delay(20);
            var snapshots = ids.Select(id => service.GetSnapshot(id)).ToList();
            var downloaded = snapshots.Sum(s => s?.Downloaded ?? 0);
            var now = watch.Elapsed.TotalSeconds;
            // Fairness (S7): when each download got its first byte and when each finished; the connections open at once.
            for (var k = 0; k < snapshots.Count; k++)
            {
                if (firstByteOf[k] == 0 && snapshots[k]?.Downloaded > 0)
                    firstByteOf[k] = now * 1000;
                if (doneAt[k] == 0 && snapshots[k]?.Status == DownloadStatus.Completed)
                    doneAt[k] = now * 1000;
            }
            peakConnections = Math.Max(peakConnections, snapshots.Sum(s => s?.Connections ?? 0));
            if (firstByteMs < 0 && downloaded > 0)
                firstByteMs = now * 1000;
            if (now - lastTime >= 0.25)
            {
                samples.Add((downloaded - lastBytes) / (now - lastTime) / 1e6);
                lastBytes = downloaded;
                lastTime = now;
            }
            if (!paused && snapshots[0] is { TotalSize: > 0 } first && first.Downloaded >= first.TotalSize * pauseAt)
            {
                paused = true;
                await service.PauseAsync(ids[0]);
                while (service.GetSnapshot(ids[0])?.Status == DownloadStatus.Downloading)
                    await Task.Delay(10);
                service.Start(ids[0]);
            }
            if (snapshots.Any(s => s?.Status == DownloadStatus.Failed))
            {
                error = snapshots.First(s => s?.Status == DownloadStatus.Failed)?.Error ?? "failed";
                break;
            }
            if (snapshots.All(s => s?.Status == DownloadStatus.Completed))
                break;
            if (watch.Elapsed > timeout)
            {
                error = "timeout";
                break;
            }
        }
        var seconds = watch.Elapsed.TotalSeconds;
        var cpu = (Process.GetCurrentProcess().TotalProcessorTime - cpuBefore).TotalSeconds;
        var written = WrittenBytes() - ioBefore;
        var (writeOpsAfter, otherOpsAfter) = Operations();
        var commits = Interlocked.Read(ref _commits) - commitsBefore;

        var hashOk = error is null;
        long bytes = 0;
        if (error is null)
        {
            using var http = new HttpClient();
            for (var i = 0; i < ids.Count; i++)
            {
                var path = service.GetSnapshot(ids[i])?.FinalPath;
                var uri = new Uri(urls[i]);
                var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
                var expected = await http.GetStringAsync($"{uri.GetLeftPart(UriPartial.Authority)}/sha?size={query["size"]}&seed={query["seed"] ?? "42"}");
                if (path is null || !File.Exists(path))
                {
                    hashOk = false;
                    continue;
                }
                bytes += new FileInfo(path).Length;
                await using var file = File.OpenRead(path);
                hashOk &= Convert.ToHexStringLower(await SHA256.HashDataAsync(file)) == expected;
            }
        }
        // Samples while a download was starting or finishing are not the steady rate: p50/p95 describe the middle of the run.
        var ordered = samples.Skip(1).Take(Math.Max(0, samples.Count - 2)).Order().ToList();
        return new Run(
            Scenario: new Uri(urls[0]).Query, Downloads: urls.Count, Bytes: bytes, Seconds: seconds, FirstByteMs: firstByteMs,
            MeanMBps: seconds > 0 ? bytes / seconds / 1e6 : 0, P50MBps: Percentile(ordered, 0.50), P95MBps: Percentile(ordered, 0.95),
            CpuSeconds: cpu, PeakMB: Process.GetCurrentProcess().PeakWorkingSet64 / 1048576.0, WrittenBytes: written,
            WriteOps: writeOpsAfter - writeOpsBefore, OtherOps: otherOpsAfter - otherOpsBefore, DbCommits: commits, HashOk: hashOk, Error: error,
            LastFirstByteMs: firstByteOf.Max(), FirstDoneMs: doneAt.Where(v => v > 0).DefaultIfEmpty(0).Min(), PeakConnections: peakConnections);
    }

    private static double Percentile(List<double> ordered, double p) =>
        ordered.Count == 0 ? 0 : ordered[Math.Min(ordered.Count - 1, (int)(p * ordered.Count))];

    // Transactions committed on the store's connection, counted with SQLite's own commit hook. The store's connection is private and the
    // same in 1.4.2 and in HEAD, so reflection reads both without touching the product code.
    private static long _commits;
    private static SQLitePCL.delegate_commit? _commitHook;

    private static void HookCommits(DownloadStore store)
    {
        var field = typeof(DownloadStore).GetField("_db", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        if (field?.GetValue(store) is not Microsoft.Data.Sqlite.SqliteConnection connection) return;
        _commitHook = _ => { Interlocked.Increment(ref _commits); return 0; };
        SQLitePCL.raw.sqlite3_commit_hook(connection.Handle, _commitHook, null);
    }

    // Write calls of the whole process (downloaded data and database alike) and "other" operations, which include flushes to disk.
    private static (long Writes, long Other) Operations() =>
        GetProcessIoCounters(Process.GetCurrentProcess().Handle, out var counters) ? ((long)counters.WriteOperationCount, (long)counters.OtherOperationCount) : (0, 0);

    private static long WrittenBytes() => GetProcessIoCounters(Process.GetCurrentProcess().Handle, out var counters) ? (long)counters.WriteTransferCount : 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetProcessIoCounters(IntPtr process, out IoCounters counters);
}
