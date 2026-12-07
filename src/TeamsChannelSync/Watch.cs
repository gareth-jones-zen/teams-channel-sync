using PyCompat;
using M365Graph;
using WinBackground;

namespace TeamsChannelSync;

/// <summary>Everything watch touches outside itself, so tests can run it with a fake clock and recorded Graph.</summary>
public sealed class WatchHost
{
    /// <summary>Seconds since some fixed point (Python's time.time()).</summary>
    public Func<double> Now { get; init; } = () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
    public Action<double> Sleep { get; init; } = seconds => Thread.Sleep(TimeSpan.FromSeconds(seconds));
    /// <summary>The Graph client, logging its retries and slow calls to the settings' log (2.7.4; until then to stderr,
    /// which a windowless watcher has nowhere to show).</summary>
    public Func<Config, IGraph> Graph { get; init; } = config =>
        M365GraphClient.For(config, interactive: false, WinBackground.Logger.Create(config.LogFile));
    public Action<string, IReadOnlyList<string>> Notify { get; init; } = Toast.Notify;
    public Func<Config, Action<string>> Logger { get; init; } = config => WinBackground.Logger.Create(config.LogFile);
    public Func<string, DateTime> ModifiedTime { get; init; } = path => File.GetLastWriteTimeUtc(path) is var t && File.Exists(path)
        ? t
        : throw new FileNotFoundException($"[WinError 2] The system cannot find the file specified: '{path}'");
    public Func<IReadOnlyList<string>, string, string, TimeSpan, Completed>? HookRunner { get; init; }

    /// <summary>Where wakes and the logon come from for the settling retry; the machine's own when null (tests give a
    /// fake one on their clock).</summary>
    public Settling? Settling { get; init; }

    /// <summary>Starts a sync's timer (2.7.5): what it returns gives the sync's time awake and asleep so far, for the
    /// "took" in the summary and alive lines. Null is background-tools-lib's AwakeClock, which doesn't count sleep:
    /// timed by the wall clock, a sync frozen by a weekend's sleep logged "alive (last sync took 127767.0 s)"
    /// (6 Dec 2026). Tests give one on their own clock.</summary>
    public Func<Func<(TimeSpan Awake, TimeSpan Asleep)>>? SyncTimer { get; init; }

    /// <summary>For tests: stop after this many ticks (null: never).</summary>
    public int? Ticks { get; init; }
}

/// <summary>Watch mode: sync on a timer, so notes are filed soon after they're posted, not when someone runs it.
///
/// - Every watch_every_minutes (default 15) it syncs every source and runs the after-run hook. Graph has no push
///   for channel posts without a public endpoint to receive it, so it polls; a sync with nothing new costs one
///   Graph call per source.
/// - One watcher per settings file. A second one exits at once (code 3).
/// - The settings file is re-read when it changes, so a new source needs no restart.
/// - It never opens a browser. A lapsed sign-in is logged and notified once, and it keeps trying, so it carries on
///   by itself once someone signs in again (`teams-channel-sync sign-in`).
/// - Just after a wake or logon (settle_minutes, default 5), a sync that fails for a passing reason (the network, a
///   file lock, a sign-in not ready) is retried in the loop, after 15 s then every 30 s, and logged as held rather
///   than notified; only a failure after the window is handled as below, with "(also failing since ...)" (2.6.0).
/// - It logs `alive` once an hour, so a silent log means a stuck watcher, not a quiet channel; from 2.7.4 with how long
///   the last sync took ("alive (last sync took 0.6 s)"), and a sync that wrote something says so on its summary line.
///   That time is time awake, with ", plus 35 h 31 min asleep" after it when the machine slept during the sync (2.7.5).</summary>
public static class Watch
{
    public const int AlreadyRunning = 3;

    public static int Run(string? configPath, WatchHost host, Func<string, string?>? env = null)
    {
        var config = Config.Load(configPath, env);
        Settling.Window = TimeSpan.FromMinutes(config.SettleMinutes);
        var log = host.Logger(config);
        SettleOptions SettleFor(Config current) => new()
        {
            Settling = host.Settling,
            Window = TimeSpan.FromMinutes(current.SettleMinutes),
            What = "sync",
            Delay = (wait, _) =>
            {
                host.Sleep(wait.TotalSeconds);
                return Task.CompletedTask;
            },
        };
        using var held = WinBackground.Locks.SingleInstance(TeamsChannelSync.Run.WatchLockName(config));
        if (held is null)
        {
            log("another watcher is already running for these settings; not starting a second");
            return AlreadyRunning;
        }
        log($"watching {config.Sources.Count} source(s) every {config.WatchEveryMinutes} min (settings {config.Path})");
        foreach (var note in config.Deprecations)
            log($"settings: {note}");
        var stamp = host.ModifiedTime(config.Path);
        double nextSync = 0, beat = host.Now();
        string? alerted = null, idle = null;
        string? lastTook = null;   // how long the last sync took ("0.6 s", time awake), for the summary and alive lines
        IGraph? graph = null;
        Config? graphFor = null;
        for (var tick = 0; host.Ticks is not { } limit || tick < limit; tick++)
        {
            try
            {
                if (host.ModifiedTime(config.Path) != stamp)
                {
                    stamp = host.ModifiedTime(config.Path);
                    try
                    {
                        config = Config.Load(config.Path, env);
                        Settling.Window = TimeSpan.FromMinutes(config.SettleMinutes);
                        log("settings changed; reloaded");
                        nextSync = 0;
                    }
                    catch (Exception error)
                    {
                        log($"settings changed but didn't load, so the old ones stay in use: {error.Message}");
                    }
                }
                // [schedule] hours and days: outside them a due sync is skipped (logged once each time it starts).
                string? why = null;
                if (host.Now() >= nextSync
                    && !config.Schedule.IsActive(DateTimeOffset.FromUnixTimeMilliseconds((long)(host.Now() * 1000)).LocalDateTime, out why))
                {
                    nextSync = host.Now() + config.WatchEveryMinutes * 60;
                    if (idle is null)
                        log($"not syncing: {why}");
                    idle = why;
                }
                else if (host.Now() >= nextSync)
                {
                    nextSync = host.Now() + config.WatchEveryMinutes * 60;
                    if (idle is not null)
                        log("inside the schedule again; syncing");
                    idle = null;
                    if (!ReferenceEquals(graphFor, config))
                    {
                        graph = host.Graph(config);   // one client per settings, so its token is reused between syncs
                        graphFor = config;
                    }
                    // Just after a wake, a passing failure is retried here (held, not notified) until the window ends;
                    // the run lock is taken inside, so it's free while it waits.
                    var current = config;
                    var client = graph!;
                    using var awake = host.SyncTimer is null ? AwakeClock.StartNew() : null;
                    var timer = host.SyncTimer?.Invoke() ?? (() => (awake!.Elapsed, awake.Asleep));
                    var report = Settle.Run(() => TeamsChannelSync.Run.Once(current, client, hook: true, log: log, runner: host.HookRunner, notify: host.Notify),
                        log, SettleFor(current));
                    var (syncAwake, syncAsleep) = timer();
                    lastTook = Took(syncAwake.TotalSeconds) + AwakeClock.AsleepNote(syncAsleep);
                    if (report.Written.Count > 0 || report.Untracked.Count > 0)
                        log($"{report.Summary()} (took {lastTook})");
                    if (alerted is not null)
                        log("working again");
                    alerted = null;
                }
                if (host.Now() - beat >= 3600)
                {
                    beat = host.Now();
                    log(lastTook is { } took ? $"alive (last sync took {took})" : "alive");
                }
            }
            catch (SignInNeededException error)
            {
                // A permission not consented or needing an admin says so, with the fix (2.5.1); the sign-in itself
                // is "sign-in needed" as before.
                var why = graph?.Explain(error, Config.Scopes);
                var note = Settle.Note(error);
                if (why is { Kind: PermissionProblemKind.NotConsented or PermissionProblemKind.NeedsAdmin })
                {
                    log($"permission missing: {why.Message}{note}");
                    if (alerted != why.Message)
                        host.Notify($"Teams channel notes: {why.Summary}", [why.Fix + note]);
                    alerted = why.Message;
                }
                else
                {
                    log($"sign-in needed: {error.Message}{note}");
                    if (alerted != error.Message)
                        host.Notify("Teams channel notes needs a sign-in", [error.Message + note]);
                    alerted = error.Message;
                }
            }
            catch (GraphRequestException error) when (graph?.Explain(error, Config.Scopes) is { } why)
            {
                log($"sync refused, will try again: {why.Message}");
            }
            catch (Exception error)
            {
                log($"sync failed, will try again: {PyStr.Head(FailureText.Line(error), 300)}{Settle.Note(error)}");
            }
            host.Sleep(30);
        }
        return 0;
    }

    /// <summary>"0.6 s": how long a sync took (2.7.4).</summary>
    internal static string Took(double seconds) => $"{seconds.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)} s";
}
