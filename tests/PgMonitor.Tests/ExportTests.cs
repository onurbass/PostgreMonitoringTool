using System.Text;
using Microsoft.Data.Sqlite;
using PgMonitor.Core.Incidents;
using PgMonitor.Core.Model;
using PgMonitor.Core.Simulation;
using PgMonitor.Infrastructure.Export;
using PgMonitor.Infrastructure.Runtime;
using PgMonitor.Infrastructure.Storage;
using static PgMonitor.Tests.TestData;

namespace PgMonitor.Tests;

/// <summary>CSV and HTML exports, and the online backup. They only read stored data; nothing is changed or lost.</summary>
public sealed class ExportTests : IDisposable
{
    private static readonly IReadOnlyDictionary<string, string> Apps = new Dictionary<string, string>(StringComparer.Ordinal) { ["app_orchid_db"] = "Orchid" };
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pgmonitor-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_dir, true);
        }
        catch (IOException)
        {
        }
    }

    /// <summary>Minimal reader for the CSV the writer produces (quotes, doubled quotes, CRLF).</summary>
    private static List<List<string>> Parse(string csv)
    {
        var rows = new List<List<string>>();
        var row = new List<string>();
        var cell = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < csv.Length; i++)
        {
            var c = csv[i];
            if (quoted)
            {
                if (c == '"' && i + 1 < csv.Length && csv[i + 1] == '"')
                {
                    cell.Append('"');
                    i++;
                }
                else if (c == '"')
                {
                    quoted = false;
                }
                else
                {
                    cell.Append(c);
                }
            }
            else if (c == '"')
            {
                quoted = true;
            }
            else if (c == ';')
            {
                row.Add(cell.ToString());
                cell.Clear();
            }
            else if (c == '\r' && i + 1 < csv.Length && csv[i + 1] == '\n')
            {
                row.Add(cell.ToString());
                cell.Clear();
                rows.Add(row);
                row = [];
                i++;
            }
            else
            {
                cell.Append(c);
            }
        }
        return rows;
    }

    private static SqliteMonitorStore RunScenario(string path, Scenario scenario)
    {
        var store = new SqliteMonitorStore(path);
        var source = new SimulatedSampleSource(scenario);
        var loop = new MonitorLoop(source, store, new MonitorOptions(), null, null, new ManualTime(scenario.Start), new ListLogger<MonitorLoop>());
        while (!source.IsExhausted)
        {
            loop.TickAsync(CancellationToken.None).GetAwaiter().GetResult();
        }
        return store;
    }

    // ------------------------------------------------------------------ CSV writer

    [Fact]
    public void Csv_quotes_separators_quotes_and_line_breaks_and_round_trips()
    {
        var csv = CsvWriter.Build(["a", "b;c"], [["x;y", "he said \"hi\"\nnext"], ["", null]]);
        var rows = Parse(csv);

        Assert.Equal(["a", "b;c"], rows[0]);
        Assert.Equal(["x;y", "he said \"hi\"\nnext"], rows[1]);
        Assert.Equal(["", ""], rows[2]);
        Assert.EndsWith("\r\n", csv, StringComparison.Ordinal);
    }

    [Fact]
    public void Csv_cells_that_look_like_formulas_are_neutralised_but_numbers_are_not()
    {
        var rows = Parse(CsvWriter.Build(["v"], [["=cmd|' /C calc'!A0"], ["+1+1"], ["@SUM(A1)"], ["-- comment"], ["-5"], ["12"], ["normal"]]));

        Assert.Equal("'=cmd|' /C calc'!A0", rows[1][0]);
        Assert.Equal("'+1+1", rows[2][0]);
        Assert.Equal("'@SUM(A1)", rows[3][0]);
        Assert.Equal("'-- comment", rows[4][0]);
        Assert.Equal("-5", rows[5][0]);
        Assert.Equal("12", rows[6][0]);
        Assert.Equal("normal", rows[7][0]);
    }

    [Fact]
    public void Csv_file_is_utf8_with_bom_and_keeps_turkish_characters()
    {
        var path = Path.Combine(_dir, "t.csv");
        CsvWriter.Save(path, CsvWriter.Build(["ad"], [["ığüşöç İĞÜŞÖÇ"]]));

        var bytes = File.ReadAllBytes(path);
        Assert.Equal([0xEF, 0xBB, 0xBF], bytes[..3]);
        Assert.Contains("ığüşöç İĞÜŞÖÇ", Encoding.UTF8.GetString(bytes), StringComparison.Ordinal);
        Assert.False(File.Exists(path + ".tmp"));
    }

    // ------------------------------------------------------------------ incident exports

    [Fact]
    public void Incident_list_events_and_sessions_exports_are_complete_and_consistent()
    {
        using var store = RunScenario(Path.Combine(_dir, "s05.db"), Scenarios.S05LockChain);
        var incidents = store.ListIncidents(100_000);
        var detail = store.GetIncident(Assert.Single(incidents).Id)!;

        var list = Parse(Exports.IncidentList(incidents, Apps, TimeZoneInfo.Utc));
        Assert.Equal(2, list.Count);
        Assert.All(list, r => Assert.Equal(list[0].Count, r.Count));
        Assert.Equal("Kapandı", list[1][4]);
        Assert.Equal("Yüksek", list[1][5]);
        Assert.Equal("app_orchid_db", list[1][6]);
        Assert.Equal("Orchid", list[1][7]);

        var events = Parse(Exports.IncidentEvents(detail, TimeZoneInfo.Utc));
        Assert.Equal(detail.Events.Count + 1, events.Count);
        Assert.All(events, r => Assert.Equal(5, r.Count));
        Assert.Equal("Olay açıldı", events[1][2]);
        Assert.Equal("Olay kapandı", events[^1][2]);

        var sessions = Parse(Exports.IncidentSessions(detail, Apps, TimeZoneInfo.Utc));
        Assert.Equal(detail.Samples.Sum(s => s.Sessions.Count) + 1, sessions.Count); // every stored session of every sample
        Assert.All(sessions, r => Assert.Equal(sessions[0].Count, r.Count));
        Assert.Contains(sessions.Skip(1), r => r[9] == "idle in transaction" && r[19].StartsWith("UPDATE \"orchid$customer\"", StringComparison.Ordinal));
        Assert.Contains(sessions.Skip(1), r => r[11] == "Evet" && r[12].Length > 0);
        Assert.Contains(sessions.Skip(1), r => r[2] == "olay öncesi");
        Assert.All(sessions.Skip(1).Where(r => r[16].Length > 0), r => Assert.True(long.TryParse(r[16], out _), "durations are plain seconds"));
    }

    [Fact]
    public void Full_sql_text_is_never_truncated_in_the_exports()
    {
        var path = Path.Combine(_dir, "long.db");
        var sql = "SELECT " + string.Join(", ", Enumerable.Range(1, 600).Select(i => $"c{i}")) + " FROM t";
        using var store = new SqliteMonitorStore(path);
        var incident = new IncidentInfo { Id = 1, OpenedAt = T0, Severity = Severity.Warning, Signals = [SignalKind.Lock] };
        store.UpsertIncident(incident, IncidentStatus.Active);
        var sample = Sample(T0, Blocked(T0, TimeSpan.FromSeconds(45)).Sessions.Select(r => r with { Query = sql }).ToArray());
        store.WriteSamples(1, SamplePhase.Active, [sample]);

        var csv = Parse(Exports.IncidentSessions(store.GetIncident(1)!, Apps, TimeZoneInfo.Utc));

        Assert.True(sql.Length > 3000);
        Assert.All(csv.Skip(1), r => Assert.Equal(sql, r[19]));
    }

    [Fact]
    public void Html_report_has_the_facts_the_root_blocker_and_encodes_everything_from_the_database()
    {
        var path = Path.Combine(_dir, "html.db");
        using var store = new SqliteMonitorStore(path);
        store.UpsertIncident(new IncidentInfo { Id = 7, OpenedAt = T0, ClosedAt = T0.AddMinutes(9), Severity = Severity.Critical, Signals = [SignalKind.Lock] }, IncidentStatus.Closed);
        var hostile = "SELECT '</td><script>alert(1)</script>' AS \"x\" -- & more";
        var rows = Blocked(T0, TimeSpan.FromMinutes(2), waiters: 3).Sessions
            .Select(r => r.Pid == 100 ? r with { Query = hostile, UserName = "<b>svc</b>" } : r).ToArray();
        store.WriteSamples(7, SamplePhase.Active, [Sample(T0, rows)]);
        store.AppendEvents([new IncidentEvent(IncidentEventKind.Opened, 7, T0, Severity.Warning, "<img src=x onerror=alert(1)>")]);

        var html = IncidentReport.Build(store.GetIncident(7)!, Apps, TimeZoneInfo.Utc, T0.AddDays(1));

        Assert.StartsWith("<!doctype html>", html, StringComparison.Ordinal);
        Assert.Contains("Olay #7", html, StringComparison.Ordinal);
        Assert.Contains("Kritik", html, StringComparison.Ordinal);
        Assert.Contains("app_orchid_db (Orchid)", html, StringComparison.Ordinal);
        Assert.Contains("Kök bloklayıcılar", html, StringComparison.Ordinal);
        Assert.Contains("idle in transaction", html, StringComparison.Ordinal);
        Assert.Contains("SELECT &#39;&lt;/td&gt;&lt;script&gt;alert(1)&lt;/script&gt;&#39; AS &quot;x&quot; -- &amp; more", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<script>", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<img src=x", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<b>svc</b>", html, StringComparison.Ordinal);
        Assert.Contains("&lt;b&gt;svc&lt;/b&gt;", html, StringComparison.Ordinal);
        Assert.Contains("şüpheli", html, StringComparison.Ordinal);
    }

    [Fact]
    public void Html_report_for_a_real_scenario_lists_the_whole_chain_at_the_worst_moment()
    {
        using var store = RunScenario(Path.Combine(_dir, "s05h.db"), Scenarios.S05LockChain);
        var detail = store.GetIncident(1)!;
        var html = IncidentReport.Build(detail, Apps, TimeZoneInfo.Utc);
        var worstWaiters = detail.Samples.Max(s => s.Sessions.Count(r => r.IsWaitingOnLock));

        Assert.True(worstWaiters >= 8); // the whole chain: 3 direct and 5 indirect waiters
        Assert.Contains("Olay #1", html, StringComparison.Ordinal);
        Assert.Contains($"{worstWaiters} lock bekleyen", html, StringComparison.Ordinal);
        Assert.Equal(worstWaiters, System.Text.RegularExpressions.Regex.Count(html, "<tr class=\"wait\">")); // every waiter of the worst sample is listed
        Assert.Contains("Örneklerin özeti", html, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ lock wait and long transaction exports

    [Fact]
    public void Lock_wait_and_long_transaction_exports_have_matching_columns_and_both_statements()
    {
        using var store = RunScenario(Path.Combine(_dir, "lw.db"), Scenarios.S05LockChain);

        var waits = Parse(Exports.LockWaits(store.ListLockWaits(100_000), Apps, TimeZoneInfo.Utc));
        Assert.All(waits, r => Assert.Equal(waits[0].Count, r.Count));
        Assert.True(waits.Count > 8);
        Assert.Contains(waits.Skip(1), r => r[12].Length > 0 && r[18].StartsWith("UPDATE", StringComparison.Ordinal) && r[19].StartsWith("UPDATE", StringComparison.Ordinal));
        Assert.Contains(waits.Skip(1), r => r[6] == "Orchid");

        var tx = Parse(Exports.LongTransactions(store.ListLongTransactions(100_000), Apps, TimeZoneInfo.Utc));
        Assert.All(tx, r => Assert.Equal(tx[0].Count, r.Count));
        var row = Assert.Single(tx.Skip(1));
        Assert.Equal("idle in transaction", row[9]);
        Assert.Equal("Orchid", row[6]);
        Assert.True(long.Parse(row[12], System.Globalization.CultureInfo.InvariantCulture) >= 600);
    }

    // ------------------------------------------------------------------ backup

    [Fact]
    public void Backup_is_a_complete_single_file_copy_and_leaves_the_live_database_untouched()
    {
        var live = Path.Combine(_dir, "live.db");
        using var store = RunScenario(live, Scenarios.S05LockChain);
        var before = store.Report();
        var backup = Path.Combine(_dir, "backups", "yedek.db");

        var size = store.BackupTo(backup);

        Assert.True(size > 0);
        Assert.False(File.Exists(backup + "-wal"));
        Assert.False(File.Exists(backup + ".tmp"));
        using (var copy = new SqliteMonitorStore(backup))
        {
            Assert.Equal(store.ListIncidents(1000).Select(i => (i.Id, i.SampleCount, i.Status)),
                         copy.ListIncidents(1000).Select(i => (i.Id, i.SampleCount, i.Status)));
            Assert.Equal(store.ListLockWaits(1000).Count, copy.ListLockWaits(1000).Count);
            Assert.Equal(store.ListLongTransactions().Count, copy.ListLongTransactions().Count);
            Assert.Equal(before.AggregateRows, copy.Report().AggregateRows);
            Assert.Equal(store.GetIncident(1)!.Samples.Sum(s => s.Sessions.Count), copy.GetIncident(1)!.Samples.Sum(s => s.Sessions.Count));
        }
        Assert.Equal(before.IncidentCount, store.Report().IncidentCount); // live data unchanged
    }

    [Fact]
    public void Backup_refuses_to_overwrite_the_live_database_and_can_be_repeated_over_an_older_backup()
    {
        var live = Path.Combine(_dir, "live2.db");
        using var store = new SqliteMonitorStore(live);
        Assert.Throws<InvalidOperationException>(() => store.BackupTo(live));
        Assert.Throws<InvalidOperationException>(() => store.BackupTo(live + "-wal"));

        var backup = Path.Combine(_dir, "b.db");
        store.BackupTo(backup);
        store.UpsertIncident(new IncidentInfo { Id = 5, OpenedAt = T0, Severity = Severity.Warning, Signals = [SignalKind.Lock] }, IncidentStatus.Closed);
        store.BackupTo(backup);

        using var copy = new SqliteMonitorStore(backup);
        Assert.Equal(5, Assert.Single(copy.ListIncidents(10)).Id);
    }
}
