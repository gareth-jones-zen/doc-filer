using WinBackground;

namespace DocFiler;

/// <summary>
/// Watch mode: stays running, and files whatever lands in the staging folders.
///
/// It lists the folders the rules read from on a timer and compares sizes and modified
/// times. File-change events are not used: on OneDrive-synced folders they are unreliable,
/// and a missed event means a file that never gets filed. A change starts a settle
/// period, and the run happens only once the folders have stopped changing, so a file
/// OneDrive is still writing is not caught half-done.
///
/// The tool's own output also lives in the staging tree (the markdown intermediates), so
/// the listing is retaken after every run: only changes made by something else count.
///
/// A file that fails is tried again a few minutes later, up to MaxRetries times, before the
/// hook hears of it. A settle period can't catch everything: on 2 Nov 2026 a run on waking
/// from sleep read a weekly update OneDrive was still downloading, and pandoc failed on it.
/// Without a retry it would have waited for the next change to that file.
///
/// 1.9.0: each run (the first, a change's, a retry's, a new day's) goes through background-tools-lib's Settle, so a
/// run that throws a transient failure (a folder OneDrive or an antivirus had locked, say) in the first minutes after
/// the laptop wakes or GJ logs on is logged as held and tried again inside the pass (after 15 s, then every 30 s)
/// until the window (top-level settle_minutes, default 5) has passed. Before, the first run's failure at logon stopped
/// the watcher, and a later run's left the change unfiled until the next one. A failure that isn't transient, or still
/// fails once the window has passed, is handled as before (the first run's stops the watcher; a later run's is
/// logged), with "(also failing since HH:mm, just after waking)" on its line.
/// </summary>
public sealed class Watcher(string configPath)
{
    /// <summary>Exit code: another watcher already holds this config's watch lock.</summary>
    public const int AlreadyRunning = 4;

    private static readonly TimeSpan LockWait = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan Heartbeat = TimeSpan.FromHours(1);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMinutes(5);
    private const int MaxRetries = 3;

    private HashSet<string> _knownUnmatched = new(StringComparer.OrdinalIgnoreCase);
    private string _unmatchedState = "";
    private int _retries;
    private DateTime? _retryAt;
    // Unmatched files recorded as reported but not yet handed to a run that finished: a run that throws (and is
    // tried again by Settle) still passes them on.
    private readonly List<string> _pendingFresh = [];

    // Seams for the tests: the clock, the wait between passes, one filing run, and where the
    // unmatched-file record lives. The defaults are the real ones.
    internal Func<DateTime> Now { get; init; } = () => DateTime.Now;
    internal Action<TimeSpan> Sleep { get; init; } = Thread.Sleep;
    internal Func<FilerConfig, IReadOnlyList<string>, bool, int> RunFiler { get; init; } =
        (config, fresh, reportFailures) => Filer.Run(config, dryRun: false, hook: true, fresh, LockWait, reportFailures, by: ActivityJournal.By.Auto);
    internal string StateFolder { get; init; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "doc-filer");
    /// <summary>How a run's transient failure is retried after a wake or logon: the machine's wakes and Task.Delay
    /// when null (tests give a fake clock and wake).</summary>
    internal SettleOptions? Settling { get; init; }

    public int Run()
    {
        // One watcher per config. A second one (a console --watch while the task's is running,
        // or the task started twice) says so and exits, rather than both filing.
        using var single = Locks.SingleInstance(RunLock.WatchName(configPath));
        if (single is null)
        {
            Log.Warn($"Another doc-filer watcher is already running for {Path.GetFullPath(configPath)}; not starting a second.");
            return AlreadyRunning;
        }

        var config = FilerConfig.Load(configPath);
        var configStamp = File.GetLastWriteTimeUtc(configPath);
        Log.Info($"Watching {config.SourceRoot} for {config.ResolvedRepoRoot} " +
                 $"(every {config.Watch.CheckEverySeconds}s, settle {config.Watch.SettleSeconds}s; config {config.ConfigPath})");

        // Each unmatched file is reported once, ever, not once per start (which would be every
        // logon), so what has been reported is kept between runs. Anything saved while the
        // watcher was down is caught by the first run, below.
        _unmatchedState = Path.Combine(StateFolder, $"unmatched-{RunLock.Key(config.ConfigPath)}.txt");
        if (File.Exists(_unmatchedState))
        {
            _knownUnmatched = new HashSet<string>(File.ReadAllLines(_unmatchedState), StringComparer.OrdinalIgnoreCase);
        }

        try
        {
            Pass(config);
        }
        catch (Exception exception)
        {
            // As before 1.9.0, a first run that fails stops the watcher (exit 2, as a config error does), now once any
            // transient failure just after logon has had its retries.
            Log.Error($"First run failed, not watching: {FailureText.Line(exception)}{Settle.Note(exception)}");
            return 2;
        }

        var snapshot = Snapshot(config);
        DateTime? changedAt = null;
        var beat = Now();
        // Archiving depends on the date, not on files arriving, so a new day gets its own run.
        // It waits for the settle like any change: a new day is usually a laptop waking, which is
        // when OneDrive has the most to catch up on.
        var ranOn = Now().Date;

        while (true)
        {
            Sleep(TimeSpan.FromSeconds(Math.Max(5, config.Watch.CheckEverySeconds)));
            try
            {
                // A line an hour, so a silent log means a stuck watcher rather than a quiet day.
                if (Now() - beat >= Heartbeat)
                {
                    beat = Now();
                    Log.Info("alive");
                }

                // A config edit (a new person, a new rule) takes effect without a restart. A
                // broken edit keeps the old config running rather than stopping the watch.
                var stamp = File.GetLastWriteTimeUtc(configPath);
                if (stamp != configStamp)
                {
                    configStamp = stamp;
                    try
                    {
                        config = FilerConfig.Load(configPath);
                        snapshot = [];
                        Log.Info("Config changed; reloaded");
                    }
                    catch (Exception exception)
                    {
                        Log.Error($"Config changed but didn't load, so the old one stays in use: {exception.Message}");
                    }
                }

                // [schedule] hours, days and end_date (1.6.0; by default always): outside them nothing is filed. What
                // arrived meanwhile is caught once they open again, as a change to the staging folders.
                if (!config.ResolvedSchedule.IsActive(Now()))
                {
                    continue;
                }

                if (config.Archive.Count > 0 && Now().Date != ranOn)
                {
                    ranOn = Now().Date;
                    Log.Info("New day: running the archive rules once the folders settle");
                    changedAt ??= Now();
                    continue;
                }

                var current = Snapshot(config);
                if (!SameSnapshot(current, snapshot))
                {
                    snapshot = current;
                    changedAt = Now();
                    continue;
                }

                // A failed file's retry, when nothing else is waiting to run.
                if (changedAt is null && _retryAt is not null && Now() >= _retryAt)
                {
                    Pass(config);
                    snapshot = Snapshot(config);
                    continue;
                }

                if (changedAt is null || Now() - changedAt < TimeSpan.FromSeconds(config.Watch.SettleSeconds))
                {
                    continue;
                }

                changedAt = null;
                Pass(config);
                snapshot = Snapshot(config);
                ranOn = Now().Date;
            }
            catch (Exception exception)
            {
                Log.Error($"Watch pass failed, will try again: {FailureText.Line(exception)}{Settle.Note(exception)}");
            }
        }
    }

    /// <summary>One run, retried by Settle while a transient failure comes just after a wake or logon.</summary>
    private void Pass(FilerConfig config) =>
        Settle.Run(() => RunOnce(config), Log.Info, Settling ?? new SettleOptions { What = "filing run" });

    private void RunOnce(FilerConfig config)
    {
        var unmatched = DirectoryProcessor.FindUnmatched(config);
        var known = new HashSet<string>(_knownUnmatched, StringComparer.OrdinalIgnoreCase);
        var fresh = unmatched.Where(known.Add).ToList();
        // Forget files that have gone, so one saved again under the same name is reported again.
        known.IntersectWith(unmatched);
        if (!known.SetEquals(_knownUnmatched))
        {
            // Replaced in one step, retried while another program has it open, and named if it still can't be (1.9.0).
            var text = string.Concat(known.Order().Select(file => file + Environment.NewLine));
            AtomicFile.Write(_unmatchedState, new System.Text.UTF8Encoding(false).GetBytes(text), "doc-filer's record of unmatched staging files");
        }
        _knownUnmatched = known;

        foreach (var file in fresh)
        {
            Log.Warn($"No rule matches {file}");
        }
        _pendingFresh.AddRange(fresh);

        // The last try reports the failure; the ones before it don't, as a retry may well fix it.
        var willRetry = _retries < MaxRetries;
        var result = RunFiler(config, [.. _pendingFresh], !willRetry);
        _pendingFresh.Clear();
        if (result == 1 && willRetry)
        {
            _retries++;
            _retryAt = Now() + RetryDelay;
            Log.Warn($"Trying the failed file(s) again at {_retryAt:HH:mm} (retry {_retries} of {MaxRetries})");
        }
        else
        {
            _retries = 0;
            _retryAt = null;
        }
    }

    /// <summary>Size and modified time of every file in every folder a rule reads from.</summary>
    private static Dictionary<string, (long Length, DateTime Modified)> Snapshot(FilerConfig config)
    {
        var folders = config.AllConvertRules.Select(rule => (rule.From, rule.Recurse))
            .Concat(config.AllCopyRules.Select(rule => (rule.From, rule.Recurse)))
            .GroupBy(folder => Path.GetFullPath(Path.Combine(config.SourceRoot, folder.From)), StringComparer.OrdinalIgnoreCase)
            .Select(group => (Path: group.Key, Recurse: group.Any(folder => folder.Recurse)));

        var files = new Dictionary<string, (long, DateTime)>(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, recurse) in folders)
        {
            if (!Directory.Exists(path))
            {
                continue;
            }

            try
            {
                var option = recurse ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
                foreach (var file in new DirectoryInfo(path).EnumerateFiles("*", option))
                {
                    files[file.FullName] = (file.Length, file.LastWriteTimeUtc);
                }
            }
            catch (IOException)
            {
                // OneDrive briefly locking a folder; the next pass sees it.
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        return files;
    }

    private static bool SameSnapshot(
        Dictionary<string, (long Length, DateTime Modified)> left,
        Dictionary<string, (long Length, DateTime Modified)> right) =>
        left.Count == right.Count &&
        left.All(entry => right.TryGetValue(entry.Key, out var other) && other == entry.Value);
}
