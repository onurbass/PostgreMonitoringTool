using System.Globalization;
using PgMonitor.Core.Model;
using PgMonitor.Infrastructure.Storage;

namespace PgMonitor.Infrastructure.Export;

/// <summary>
/// Builds the CSV exports from stored data. Everything is complete (full SQL text, no truncation); durations are plain
/// seconds so they sort and sum in Excel; times are local, "yyyy-MM-dd HH:mm:ss".
/// </summary>
public static class Exports
{
    public static string IncidentList(IReadOnlyList<StoredIncident> incidents, IReadOnlyDictionary<string, string> apps, TimeZoneInfo? tz = null)
    {
        ArgumentNullException.ThrowIfNull(incidents);
        ArgumentNullException.ThrowIfNull(apps);
        tz ??= TimeZoneInfo.Local;
        return CsvWriter.Build(
            ["Olay no", "Başlangıç", "Bitiş", "Süre (sn)", "Durum", "Önem", "Veritabanları", "Uygulamalar", "Kayıtlı örnek sayısı"],
            incidents.OrderBy(i => i.OpenedAt).Select(i => (IReadOnlyList<string?>)
            [
                Num(i.Id),
                Tm(i.OpenedAt, tz),
                Tm(i.ClosedAt, tz),
                i.ClosedAt is { } c ? Num((long)Math.Round((c - i.OpenedAt).TotalSeconds)) : "",
                ExportLabels.Status(i.Status),
                ExportLabels.Severity(i.Severity),
                string.Join(", ", i.Databases),
                string.Join(", ", i.Databases.Select(d => App(d, apps)).Where(a => a.Length > 0)),
                Num(i.SampleCount),
            ]));
    }

    public static string IncidentEvents(StoredIncidentDetail d, TimeZoneInfo? tz = null)
    {
        ArgumentNullException.ThrowIfNull(d);
        tz ??= TimeZoneInfo.Local;
        return CsvWriter.Build(
            ["Olay no", "Zaman", "Tür", "Önem", "Ayrıntı"],
            d.Events.Select(e => (IReadOnlyList<string?>)
            [
                Num(d.Incident.Id), Tm(e.At, tz), ExportLabels.Event(e.Kind), ExportLabels.Severity(e.Severity), e.Detail,
            ]));
    }

    /// <summary>Every stored session of every sample of the incident, with the full SQL text.</summary>
    public static string IncidentSessions(StoredIncidentDetail d, IReadOnlyDictionary<string, string> apps, TimeZoneInfo? tz = null)
    {
        ArgumentNullException.ThrowIfNull(d);
        ArgumentNullException.ThrowIfNull(apps);
        tz ??= TimeZoneInfo.Local;
        var rows = d.Samples.SelectMany(s => s.Sessions.Select(r => (IReadOnlyList<string?>)
        [
            Num(d.Incident.Id),
            Tm(s.At, tz),
            ExportLabels.Phase(s.Phase),
            s.Visibility.ToString(),
            Num(r.Pid),
            r.Database,
            App(r.Database, apps),
            r.UserName,
            r.ClientAddress,
            r.State,
            r.WaitEventType is null ? "" : $"{r.WaitEventType}:{r.WaitEvent}",
            r.IsWaitingOnLock ? "Evet" : "Hayır",
            string.Join(",", r.BlockingPids.Distinct()),
            Tm(r.TransactionStart, tz),
            Tm(r.QueryStart, tz),
            Tm(r.StateChange, tz),
            Sec(r.TransactionStart, s.At),
            Sec(r.StateChange, s.At),
            Sec(r.QueryStart, s.At),
            r.Query,
        ]));
        return CsvWriter.Build(
        [
            "Olay no", "Örnek zamanı", "Aşama", "Görünürlük", "PID", "Veritabanı", "Uygulama", "Kullanıcı", "İstemci IP", "Durum",
            "Bekleme", "Lock bekliyor", "Bloklayan PID'ler", "Transaction başlangıcı", "Sorgu başlangıcı", "Durum değişimi",
            "Transaction süresi (sn)", "Durum süresi (sn)", "Sorgu süresi (sn)", "SQL",
        ], rows);
    }

    public static string LockWaits(IReadOnlyList<StoredLockWait> waits, IReadOnlyDictionary<string, string> apps, TimeZoneInfo? tz = null)
    {
        ArgumentNullException.ThrowIfNull(waits);
        ArgumentNullException.ThrowIfNull(apps);
        tz ??= TimeZoneInfo.Local;
        return CsvWriter.Build(
        [
            "İlk görüldü", "Son görüldü", "Bitiş", "Bitiş nedeni", "En uzun bekleme (sn)", "Veritabanı", "Uygulama", "PID", "Kullanıcı",
            "İstemci IP", "Bekleme", "Bloklayan PID'ler", "Kök PID", "Kök veritabanı", "Kök kullanıcı", "Kök istemci IP", "Kök durum",
            "Kök transaction başlangıcı", "Bekleyen SQL", "Kök bloklayıcının son SQL'i",
        ],
        waits.OrderBy(w => w.FirstSeen).Select(w => (IReadOnlyList<string?>)
        [
            Tm(w.FirstSeen, tz), Tm(w.LastSeen, tz), Tm(w.EndedAt, tz), w.EndReason,
            Num((long)Math.Round(w.MaxWait.TotalSeconds)),
            w.Database, App(w.Database, apps), Num(w.Pid), w.UserName, w.ClientAddress, w.WaitEvent,
            string.Join(",", w.Blockers), w.RootPid is { } rp ? Num(rp) : "", w.RootDatabase, w.RootUser, w.RootClient, w.RootState,
            Tm(w.RootTransactionStart, tz), w.Query, w.RootQuery,
        ]));
    }

    public static string LongTransactions(IReadOnlyList<StoredLongTransaction> list, IReadOnlyDictionary<string, string> apps, TimeZoneInfo? tz = null)
    {
        ArgumentNullException.ThrowIfNull(list);
        ArgumentNullException.ThrowIfNull(apps);
        tz ??= TimeZoneInfo.Local;
        return CsvWriter.Build(
        [
            "İlk görüldü", "Son görüldü", "Bitiş", "Bitiş nedeni", "PID", "Veritabanı", "Uygulama", "Kullanıcı", "İstemci IP", "Son durum",
            "Bekleme", "Transaction başlangıcı", "Transaction süresi, son görüldüğünde (sn)", "Durum süresi, son görüldüğünde (sn)",
            "Sorgu süresi, son görüldüğünde (sn)", "SQL (son sorgu)",
        ],
        list.OrderBy(t => t.FirstSeen).Select(t => (IReadOnlyList<string?>)
        [
            Tm(t.FirstSeen, tz), Tm(t.LastSeen, tz), Tm(t.EndedAt, tz), t.EndReason,
            Num(t.Pid), t.Database, App(t.Database, apps), t.UserName, t.ClientAddress, t.State,
            t.WaitEventType is null ? "" : $"{t.WaitEventType}:{t.WaitEvent}",
            Tm(t.TransactionStart, tz), Sec(t.TransactionStart, t.LastSeen), Sec(t.StateChange, t.LastSeen), Sec(t.QueryStart, t.LastSeen),
            t.Query,
        ]));
    }

    // ------------------------------------------------------------------ helpers

    internal static string Tm(DateTimeOffset? t, TimeZoneInfo tz) =>
        t is null ? "" : TimeZoneInfo.ConvertTime(t.Value, tz).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    internal static string Sec(DateTimeOffset? since, DateTimeOffset at) =>
        since is null ? "" : Num((long)Math.Round((at - since.Value).TotalSeconds));

    internal static string Num(long n) => n.ToString(CultureInfo.InvariantCulture);

    internal static string App(string? database, IReadOnlyDictionary<string, string> apps) =>
        database is not null && apps.TryGetValue(database, out var a) && !string.IsNullOrWhiteSpace(a) ? a : "";
}
