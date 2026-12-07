using System.Text.Json.Nodes;
using M365Graph;
using WinBackground;

namespace TeamsChannelSync.Tests;

/// <summary>watch, with a fake clock: one tick is 30 seconds.</summary>
public class WatchTests
{
    private sealed class Clock
    {
        public double Now = 1_000_000;
    }

    private sealed class ScriptedGraph(Func<int, JsonArray> reply) : IGraph
    {
        public int Calls;

        public JsonObject Get(string url, IReadOnlyList<string> scopes) => new() { ["value"] = reply(++Calls) };

        public IEnumerable<JsonNode?> Pages(string url, IReadOnlyList<string> scopes) => [];

        public void Token(IReadOnlyList<string> scopes)
        {
        }
    }

    /// <summary>A wake (or none) on the test's own clock, so the machine's real wakes never reach a test.</summary>
    private sealed class FakeWakes(Func<DateTime?> wake) : IWakeSource
    {
        public DateTime? LastWakeUtc() => wake();

        public DateTime? LogonUtc() => null;
    }

    private static DateTime Utc(Clock clock) => DateTime.UnixEpoch.AddSeconds(clock.Now);

    private static (WatchHost Host, List<string> Log, List<string> Notified) Host(Clock clock, IGraph graph, int ticks,
        Func<string, DateTime>? modified = null, double? wokeAt = null, Func<Func<(TimeSpan Awake, TimeSpan Asleep)>>? timer = null)
    {
        var log = new List<string>();
        var notified = new List<string>();
        var host = new WatchHost
        {
            Now = () => clock.Now,
            Sleep = seconds => clock.Now += seconds,
            SyncTimer = timer ?? (() =>
            {
                var began = clock.Now;   // the tests' clock: it never sleeps
                return () => (TimeSpan.FromSeconds(clock.Now - began), TimeSpan.Zero);
            }),
            Graph = _ => graph,
            Notify = (title, lines) => notified.Add(title + ": " + string.Join(" ", lines)),
            Logger = _ => log.Add,
            ModifiedTime = modified ?? (_ => new DateTime(2026, 11, 12)),
            Ticks = ticks,
            Settling = new Settling(new FakeWakes(() => wokeAt is { } at ? DateTime.UnixEpoch.AddSeconds(at) : null),
                () => Utc(clock), TimeSpan.Zero),
        };
        return (host, log, notified);
    }

    [Fact]
    public void Just_after_a_wake_a_network_failure_is_retried_in_the_loop_and_not_reported()
    {
        using var temp = new Golden.TempFolder();
        var config = RunTests.Setup(temp);
        var graph = new ScriptedGraph(n => n <= 2
            ? throw new HttpRequestException(HttpRequestError.NameResolutionError, "No such host is known.")
            : []);
        var clock = new Clock();
        var (host, log, notified) = Host(clock, graph, ticks: 1, wokeAt: clock.Now - 20);
        Watch.Run(config.Path, host);
        Assert.Equal(3, graph.Calls);   // failed, held 15 s, failed, held 30 s, worked: all in the first pass
        Assert.Empty(notified);
        Assert.Equal(2, log.Count(line => line.StartsWith("settle: held, not notified: sync failed ", StringComparison.Ordinal)));
        Assert.Contains(log, line => line.StartsWith("settle: sync worked on try 3", StringComparison.Ordinal));
        Assert.DoesNotContain(log, line => line.StartsWith("sync failed", StringComparison.Ordinal));
    }

    [Fact]
    public void Just_after_a_wake_graph_throttling_is_held_not_reported_and_not_taken_for_a_refusal()
    {
        // 2.7.2 (background-tools-lib e359e59): a 429 is Transient's Throttled, so Settle holds it like the network;
        // it isn't a channel this person can't read, so no access item is raised.
        using var temp = new Golden.TempFolder();
        var queue = Path.Combine(temp.Path, "review.json");
        var config = RunTests.Setup(temp, "[review]\nfile = \"review.json\"\nsource = \"teams-channel-sync\"\n");
        var graph = new ScriptedGraph(n => n switch
        {
            <= 2 => throw new GraphRequestException(System.Net.HttpStatusCode.TooManyRequests, "GET", "/teams/t/channels/c/messages",
                "{\"error\":{\"code\":\"TooManyRequests\",\"message\":\"Too many requests\"}}"),
            _ => RunTests.Messages(("ExCo Notes - 2026-10-09", "2026-10-12T08:00:00Z", "<ul><li>a</li></ul>")),
        });
        var clock = new Clock();
        var (host, log, notified) = Host(clock, graph, ticks: 1, wokeAt: clock.Now - 20);
        Watch.Run(config.Path, host);
        Assert.Equal(3, graph.Calls);   // throttled, held 15 s, throttled, held 30 s, worked: all in the first pass
        Assert.Empty(notified);
        Assert.Equal(2, log.Count(line => line.StartsWith("settle: held, not notified: sync failed ", StringComparison.Ordinal)
                                          && line.Contains("(throttled: ", StringComparison.Ordinal)));
        Assert.Contains(log, line => line.StartsWith("settle: sync worked on try 3", StringComparison.Ordinal));
        Assert.DoesNotContain(log, line => line.Contains("access refused", StringComparison.Ordinal) || line.StartsWith("sync ", StringComparison.Ordinal));
        Assert.True(File.Exists(Path.Combine(config.Sources[0].Folder, "2026-10-09.md")));
        Assert.False(File.Exists(queue) && new ReviewQueue.QueueFile(queue).Items("access").Any());
    }

    [Fact]
    public void A_sign_in_still_failing_after_the_window_is_notified_once_with_since_when()
    {
        using var temp = new Golden.TempFolder();
        var config = RunTests.Setup(temp);
        var graph = new ScriptedGraph(_ => throw new SignInNeededException("No cached sign-in. At a console, run: teams-channel-sync sign-in"));
        var clock = new Clock();
        var (host, log, notified) = Host(clock, graph, ticks: 1, wokeAt: clock.Now - 10);
        Watch.Run(config.Path, host);
        var note = Assert.Single(notified);
        Assert.StartsWith("Teams channel notes needs a sign-in: No cached sign-in", note);
        Assert.Contains("(also failing since ", note);
        Assert.Contains(", just after waking)", note);
        Assert.True(clock.Now - 1_000_000 >= 290);   // it kept trying until the five minutes were up
        Assert.True(graph.Calls > 5);
    }

    [Fact]
    public void Settle_minutes_0_turns_the_retry_off()
    {
        using var temp = new Golden.TempFolder();
        var config = RunTests.Setup(temp);
        File.WriteAllText(config.Path, "settle_minutes = 0\n" + File.ReadAllText(config.Path));
        var graph = new ScriptedGraph(_ => throw new SignInNeededException("No cached sign-in. At a console, run: teams-channel-sync sign-in"));
        var clock = new Clock();
        var (host, _, notified) = Host(clock, graph, ticks: 1, wokeAt: clock.Now - 10);
        Watch.Run(config.Path, host);
        Assert.Equal(1, graph.Calls);
        Assert.Single(notified);
        Assert.DoesNotContain("also failing", notified[0]);
    }

    [Fact]
    public void Syncs_every_n_minutes_and_logs_alive_hourly()
    {
        using var temp = new Golden.TempFolder();
        var config = RunTests.Setup(temp);
        var clock = new Clock();
        var graph = new ScriptedGraph(n =>
        {
            clock.Now += n == 5 ? 1.3 : 0.6;   // Graph's answer takes a moment: the sync's time is logged (2.7.4)
            return n == 1
                ? RunTests.Messages(("ExCo Notes - 2026-10-09", "2026-10-12T08:00:00Z", "<ul><li>a</li></ul>"))
                : RunTests.Messages(("ExCo Notes - 2026-10-09", "2026-10-12T08:00:00Z", "<ul><li>a</li></ul>"),
                    ("ExCo Notes - 2026-10-16", "2026-10-19T08:00:00Z", "<ul><li>b</li></ul>"));
        });
        var (host, log, notified) = Host(clock, graph, ticks: 125);   // 62.5 minutes
        Assert.Equal(0, Watch.Run(config.Path, host));
        Assert.Equal(5, graph.Calls);   // at 0, 15, 30, 45 and 60 minutes
        Assert.Equal($"watching 1 source(s) every 15 min (settings {config.Path})", log[0]);
        Assert.Equal(["exco: 2026-10-09.md new", "1 written, 0 adopted, 0 untracked, 0 unchanged (took 0.6 s)",
            "exco: 2026-10-16.md new", "1 written, 0 adopted, 0 untracked, 1 unchanged (took 0.6 s)",
            "alive (last sync took 1.3 s)"], log[1..]);   // the quiet syncs log nothing; alive says how long the last took
        Assert.Empty(notified);
    }

    [Fact]
    public void A_sync_the_machine_slept_through_is_timed_awake_and_says_how_long_it_slept()
    {
        // 2.7.5: on 6 Dec 2026 a sync frozen by a weekend's sleep logged "alive (last sync took 127767.0 s)".
        using var temp = new Golden.TempFolder();
        var config = RunTests.Setup(temp);
        var clock = new Clock();
        var graph = new ScriptedGraph(_ =>
        {
            clock.Now += 127_908;   // the wall clock runs on through the sleep
            return RunTests.Messages(("ExCo Notes - 2026-10-09", "2026-10-12T08:00:00Z", "<ul><li>a</li></ul>"));
        });
        var started = 0;
        var (host, log, _) = Host(clock, graph, ticks: 1, timer: () =>
        {
            started++;
            return () => (TimeSpan.FromSeconds(12.4), new TimeSpan(35, 31, 36));
        });
        Assert.Equal(0, Watch.Run(config.Path, host));
        Assert.Equal(1, started);   // one timer a sync
        Assert.Equal(["exco: 2026-10-09.md new", "1 written, 0 adopted, 0 untracked, 0 unchanged (took 12.4 s, plus 35 h 31 min asleep)",
            "alive (last sync took 12.4 s, plus 35 h 31 min asleep)"], log[1..]);
    }

    [Fact]
    public void A_lapsed_sign_in_is_notified_once_per_message()
    {
        using var temp = new Golden.TempFolder();
        var config = RunTests.Setup(temp);
        var graph = new ScriptedGraph(n => n switch
        {
            1 or 2 => throw new SignInNeededException("No cached sign-in. At a console, run: teams-channel-sync sign-in"),
            3 => throw new SignInNeededException("Sign-in failed: invalid_grant"),
            4 => throw new HttpRequestException(new string('x', 400)),
            _ => [],
        });
        var (host, log, notified) = Host(new Clock(), graph, ticks: 30 * 4 + 1);
        Watch.Run(config.Path, host);
        Assert.Equal(5, graph.Calls);
        Assert.Equal(2, notified.Count);
        Assert.StartsWith("Teams channel notes needs a sign-in: No cached sign-in", notified[0]);
        Assert.Equal(["sign-in needed: No cached sign-in. At a console, run: teams-channel-sync sign-in",
            "sign-in needed: No cached sign-in. At a console, run: teams-channel-sync sign-in",
            "sign-in needed: Sign-in failed: invalid_grant",
            "sync failed, will try again: " + ("HttpRequestException: " + new string('x', 400))[..300],
            "working again", "alive (last sync took 0.0 s)"], log[1..]);
    }

    [Fact]
    public void Settings_are_reloaded_when_they_change()
    {
        using var temp = new Golden.TempFolder();
        var config = RunTests.Setup(temp);
        var stamp = new DateTime(2026, 11, 12);
        var graph = new ScriptedGraph(_ => []);
        var clock = new Clock();
        var (host, log, _) = Host(clock, graph, ticks: 4, modified: _ => clock.Now > 1_000_040 ? stamp.AddDays(1) : stamp);
        Watch.Run(config.Path, host);
        Assert.Equal(["settings changed; reloaded"], log[1..]);
        Assert.Equal(2, graph.Calls);   // and it synced again at once
    }

    [Fact]
    public void A_second_watcher_exits_with_3()
    {
        using var temp = new Golden.TempFolder();
        var config = RunTests.Setup(temp);
        var ready = new ManualResetEventSlim();
        var done = new ManualResetEventSlim();
        var holder = new Thread(() =>
        {
            using var held = Locks.SingleInstance(Run.WatchLockName(config));
            ready.Set();
            done.Wait();
        });
        holder.Start();
        ready.Wait(TestContext.Current.CancellationToken);
        var (host, log, _) = Host(new Clock(), new ScriptedGraph(_ => []), ticks: 1);
        Assert.Equal(3, Watch.Run(config.Path, host));
        Assert.Equal(["another watcher is already running for these settings; not starting a second"], log);
        done.Set();
        holder.Join();
    }

    [Fact]
    public void A_missing_permission_says_which_kind_and_the_fix()
    {
        using var temp = new Golden.TempFolder();
        var config = RunTests.Setup(temp);
        var notConsented = new SignInNeededException("ChannelMessage.Read.All isn't consented for this sign-in (AADSTS65001).",
            PermissionProblems.FromMsal("invalid_grant", "ConsentRequired", "AADSTS65001: not consented", [], new PermissionContext("x")));
        var graph = new ScriptedGraph(n => n switch
        {
            1 or 2 => throw notConsented,
            3 => throw new GraphRequestException(System.Net.HttpStatusCode.Forbidden, "GET", "/teams/t/channels/c/messages",
                "{\"error\":{\"code\":\"Forbidden\",\"message\":\"No access\"}}"),
            _ => [],
        });
        var (host, log, notified) = Host(new Clock(), graph, ticks: 30 * 3 + 1);
        Watch.Run(config.Path, host);
        Assert.StartsWith("Teams channel notes: ChannelMessage.Read.All not consented (it may need an admin): run `teams-channel-sync sign-in` at a console",
            Assert.Single(notified));
        Assert.StartsWith("permission missing: ChannelMessage.Read.All not consented (it may need an admin) (AADSTS65001): run `teams-channel-sync sign-in`", log[1]);
        Assert.Equal(log[1], log[2]);
        // 2.7.0: a 403 with the permission held is a channel this person can't read: a skip, not a failure.
        Assert.Equal("exco: access refused, skipped: Graph refused /teams/t/channels/c/messages with 403 Forbidden: No access", log[3]);
    }

    [Fact]
    public void A_channel_you_cant_read_is_skipped_with_one_access_item_never_notified_and_cleared_when_it_reads()
    {
        using var temp = new Golden.TempFolder();
        var queue = Path.Combine(temp.Path, "review.json");
        var config = RunTests.Setup(temp, $"[review]\nfile = \"review.json\"\nsource = \"teams-channel-sync\"\n");
        var graph = new ScriptedGraph(n => n switch
        {
            <= 3 => throw new GraphRequestException(System.Net.HttpStatusCode.Forbidden, "GET", "/teams/t/channels/c/messages",
                "{\"error\":{\"code\":\"Forbidden\",\"message\":\"User is not a member of the team\"}}"),
            _ => RunTests.Messages(("ExCo Notes - 2026-10-09", "2026-10-12T08:00:00Z", "<ul><li>a</li></ul>")),
        });
        var (host, log, notified) = Host(new Clock(), graph, ticks: 30 * 4 + 1);
        Watch.Run(config.Path, host);
        Assert.Empty(notified);
        Assert.Single(log, line => line.StartsWith("exco: access refused, skipped", StringComparison.Ordinal));
        Assert.Contains(log, line => line.StartsWith("exco: readable again", StringComparison.Ordinal));
        Assert.True(File.Exists(Path.Combine(config.Sources[0].Folder, "2026-10-09.md")));
        Assert.Empty(new ReviewQueue.QueueFile(queue).Items("access"));
    }

    [Fact]
    public void While_refused_the_access_item_stays_one_and_other_channels_carry_on()
    {
        using var temp = new Golden.TempFolder();
        var queue = Path.Combine(temp.Path, "review.json");
        var config = RunTests.Setup(temp, "[review]\nfile = \"review.json\"\nsource = \"teams-channel-sync\"\n"
            + "\n[[source]]\nname = \"other\"\nteam = \"team-2\"\nchannel = \"d\"\ntitle = '" + RunTests.Title + "'\nfolder = \"other\"\nformat = \"bullets\"\n");
        var graph = new FakeGraph(team => team == "team-1"
            ? throw new GraphRequestException(System.Net.HttpStatusCode.NotFound, "GET", "/teams/team-1/channels/c/messages", "{\"error\":{\"code\":\"NotFound\"}}")
            : RunTests.Messages(("ExCo Notes - 2026-10-09", "2026-10-12T08:00:00Z", "<ul><li>a</li></ul>")));
        var log = new List<string>();
        var report = Notes.Sync(config, graph, log: log.Add);
        Assert.Equal(["exco"], report.Refused);
        Assert.Single(report.Written);
        Notes.Sync(config, graph, log: log.Add);
        var item = Assert.Single(new ReviewQueue.QueueFile(queue).Items("access"));
        Assert.Equal("teams-channel-sync: can't read the exco channel", (string?)item["title"]);
        Assert.Equal("not found, or not shared with you (404 NotFound)", (string?)item["reason"]);
        Assert.Equal(0, Notes.Check(config, graph, log.Add));
        Assert.Contains("exco: can't be read, skipped: not found, or not shared with you (404 NotFound)", log);
    }

    [Fact]
    public void A_dry_run_only_logs_a_refused_channel()
    {
        using var temp = new Golden.TempFolder();
        var config = RunTests.Setup(temp, "[review]\nfile = \"review.json\"\nsource = \"teams-channel-sync\"\n");
        var graph = new FakeGraph(_ => throw new GraphRequestException(System.Net.HttpStatusCode.Forbidden, "GET", "/x", "{}"));
        var log = new List<string>();
        Notes.Sync(config, graph, dryRun: true, log: log.Add);
        Assert.StartsWith("exco: access refused, skipped (dry run): Graph refused", Assert.Single(log));
        Assert.False(File.Exists(Path.Combine(temp.Path, "review.json")));
        Assert.False(File.Exists(Path.Combine(temp.Path, "teams-channel-sync-access-refused.json")));
    }

    [Fact]
    public void A_missing_permission_on_the_channel_is_still_a_failure()
    {
        using var temp = new Golden.TempFolder();
        var config = RunTests.Setup(temp);
        var graph = new ExplainingGraph(new GraphRequestException(System.Net.HttpStatusCode.Forbidden, "GET", "/x", "{}"),
            PermissionProblems.NotConsented(["ChannelMessage.Read.All"], null, new PermissionContext("teams-channel-sync"), mayNeedAdmin: true));
        Assert.Throws<GraphRequestException>(() => Notes.Sync(config, graph));
    }

    private sealed class ExplainingGraph(Exception error, PermissionProblem why) : IGraph
    {
        public JsonObject Get(string url, IReadOnlyList<string> scopes) => throw error;

        public IEnumerable<JsonNode?> Pages(string url, IReadOnlyList<string> scopes) => [];

        public void Token(IReadOnlyList<string> scopes)
        {
        }

        public PermissionProblem? Explain(Exception e, IReadOnlyList<string> scopes) => why;
    }
}
