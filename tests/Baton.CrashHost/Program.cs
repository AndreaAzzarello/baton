using Baton.Core;

// CrashHost <database> <folder> <url> <checkpointMs> <connections>
// Downloads the address with a real DownloadService and a real store, saving its progress every checkpointMs, and never ends by itself:
// the test kills it at an instant of its choosing and then resumes from the database it left.
if (args.Length != 5)
    return 2;

var (databasePath, folder, url) = (args[0], args[1], args[2]);
var checkpoint = TimeSpan.FromMilliseconds(int.Parse(args[3]));
var engine = new EngineOptions
{
    MaxConnections = int.Parse(args[4]),
    MinSegmentSize = 128 * 1024,   // so the 128 KiB write buffer of O6 is not cut to a smaller one
    BufferSize = 16 * 1024,
    ReadTimeout = TimeSpan.FromSeconds(10),
    MaxRetries = 3,
    RetryBaseDelay = TimeSpan.FromMilliseconds(50),
    CheckpointInterval = checkpoint,
};
using var store = new DownloadStore(databasePath);
await using var service = new DownloadService(store, engineTemplate: engine);
service.Add(url, folder, Path.GetFileName(new Uri(url).AbsolutePath), startNow: true, skipDuplicateCheck: true);
await Task.Delay(Timeout.Infinite);
return 0;
