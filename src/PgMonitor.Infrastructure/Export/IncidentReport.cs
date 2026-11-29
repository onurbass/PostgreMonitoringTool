using System.Globalization;
using System.Net;
using System.Text;
using PgMonitor.Core.Incidents;
using PgMonitor.Core.Locks;
using PgMonitor.Core.Model;
using PgMonitor.Infrastructure.Storage;

namespace PgMonitor.Infrastructure.Export;

/// <summary>
/// One self-contained HTML page per incident: facts, the worst moment (root blockers and sessions with their full SQL),
/// the timeline and a sample overview. Everything taken from the database is HTML-encoded. The page contains SQL text.
/// </summary>
public static class IncidentReport
{
    private const int MaxSampleRows = 3000;

    public static string Build(StoredIncidentDetail d, IReadOnlyDictionary<string, string> apps, TimeZoneInfo? tz = null, DateTimeOffset? generatedAt = null)
    {
        ArgumentNullException.ThrowIfNull(d);
        ArgumentNullException.ThrowIfNull(apps);
        tz ??= TimeZoneInfo.Local;
        var inc = d.Incident;
        var sb = new StringBuilder();

        var worst = d.Samples
            .Where(s => s.Failure is null)
            .OrderByDescending(s => s.Sessions.Count(r => r.IsWaitingOnLock))
            .ThenBy(s => s.At)
            .FirstOrDefault();
        var analysis = worst is null ? null : LockGraph.Analyze(worst.Sessions, worst.At);
        var end = inc.ClosedAt;

        sb.Append("<!doctype html><html lang=\"tr\"><head><meta charset=\"utf-8\">")
          .Append("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">")
          .Append("<title>Olay #").Append(inc.Id.ToString(CultureInfo.InvariantCulture)).Append(" – PgMonitor</title>")
          .Append(Css).Append("</head><body>");

        sb.Append("<h1>Olay #").Append(inc.Id.ToString(CultureInfo.InvariantCulture)).Append("</h1>");
        sb.Append("<p><span class=\"chip ").Append(SeverityClass(inc.Severity)).Append("\">")
          .Append(H(ExportLabels.Severity(inc.Severity))).Append("</span> <span class=\"chip st\">")
          .Append(H(ExportLabels.Status(inc.Status))).Append("</span></p>");

        sb.Append("<table class=\"facts\">");
        Fact(sb, "Başlangıç", Tm(inc.OpenedAt, tz));
        Fact(sb, "Bitiş", end is null ? "sürüyor / bilinmiyor" : Tm(end, tz));
        Fact(sb, "Süre", end is null ? "-" : IncidentEngine.Format(end.Value - inc.OpenedAt));
        Fact(sb, "Veritabanları", string.Join(", ", inc.Databases.Select(x => Db(x, apps))));
        Fact(sb, "Kayıtlı örnek", string.Create(CultureInfo.InvariantCulture, $"{inc.SampleCount} (olay öncesi {d.Samples.Count(s => s.Phase == SamplePhase.Pre)})"));
        if (worst is not null && analysis is not null)
        {
            Fact(sb, "En kötü an", string.Create(CultureInfo.InvariantCulture,
                $"{Tm(worst.At, tz)} – {analysis.WaiterCount} lock bekleyen, en uzun bekleme {IncidentEngine.Format(analysis.LongestWait)}"));
        }
        sb.Append("</table>");

        if (worst is not null && analysis is not null)
        {
            sb.Append("<h2>Kök bloklayıcılar – en kötü an <small>(şüpheli: zincirin başı, kesin neden değil)</small></h2>");
            if (analysis.RootBlockers.Count == 0)
            {
                sb.Append("<p class=\"muted\">Bu anda zincir görülmedi.</p>");
            }
            else
            {
                sb.Append("<table><thead><tr><th>PID</th><th>Veritabanı</th><th>Kullanıcı</th><th>İstemci</th><th>Durum</th><th>Transaction yaşı</th><th>Durum süresi</th><th>Bekleyen</th><th>Derinlik</th></tr></thead><tbody>");
                foreach (var r in analysis.RootBlockers)
                {
                    var s = r.Session;
                    sb.Append("<tr><td>").Append(H(r.IsPreparedTransaction ? "0 (prepared)" : Num(r.Pid)))
                      .Append("</td><td>").Append(H(Db(s?.Database, apps)))
                      .Append("</td><td>").Append(H(s?.UserName)).Append("</td><td>").Append(H(s?.ClientAddress))
                      .Append("</td><td>").Append(H(s?.State ?? (s is null ? "örnekte yok" : "")))
                      .Append("</td><td>").Append(H(Age(worst.At, s?.TransactionStart)))
                      .Append("</td><td>").Append(H(Age(worst.At, s?.StateChange)))
                      .Append("</td><td>").Append(Num(r.BlockedCount)).Append("</td><td>").Append(Num(r.ChainDepth)).Append("</td></tr>");
                    if (!string.IsNullOrWhiteSpace(s?.Query))
                    {
                        sb.Append("<tr class=\"sql\"><td colspan=\"9\"><pre>").Append(H(s.Query)).Append("</pre></td></tr>");
                    }
                }
                sb.Append("</tbody></table>");
            }

            sb.Append("<h2>Session'lar – en kötü an <small>(boştaki session'lar kaydedilmez)</small></h2>");
            sb.Append("<table><thead><tr><th>PID</th><th>Veritabanı</th><th>Kullanıcı</th><th>İstemci</th><th>Durum</th><th>Bekleme</th><th>Tx yaşı</th><th>Durum süresi</th><th>Sorgu yaşı</th><th>Bloklayan</th></tr></thead><tbody>");
            foreach (var r in worst.Sessions.OrderByDescending(x => x.IsWaitingOnLock).ThenBy(x => x.TransactionStart ?? DateTimeOffset.MaxValue))
            {
                sb.Append(r.IsWaitingOnLock ? "<tr class=\"wait\">" : "<tr>")
                  .Append("<td>").Append(Num(r.Pid)).Append("</td><td>").Append(H(Db(r.Database, apps)))
                  .Append("</td><td>").Append(H(r.UserName)).Append("</td><td>").Append(H(r.ClientAddress))
                  .Append("</td><td>").Append(H(r.IsRedacted ? "(gizli)" : r.State))
                  .Append("</td><td>").Append(H(r.WaitEventType is null ? "" : $"{r.WaitEventType}:{r.WaitEvent}"))
                  .Append("</td><td>").Append(H(Age(worst.At, r.TransactionStart)))
                  .Append("</td><td>").Append(H(Age(worst.At, r.StateChange)))
                  .Append("</td><td>").Append(H(Age(worst.At, r.QueryStart)))
                  .Append("</td><td>").Append(H(string.Join(",", r.BlockingPids.Distinct()))).Append("</td></tr>");
                if (!string.IsNullOrWhiteSpace(r.Query))
                {
                    sb.Append("<tr class=\"sql\"><td colspan=\"10\"><pre>").Append(H(r.Query)).Append("</pre></td></tr>");
                }
            }
            sb.Append("</tbody></table>");
        }

        sb.Append("<h2>Zaman çizelgesi</h2><table><thead><tr><th>Zaman</th><th>Ne oldu</th><th>Önem</th><th>Ayrıntı</th></tr></thead><tbody>");
        foreach (var e in d.Events)
        {
            sb.Append("<tr><td>").Append(H(Tm(e.At, tz))).Append("</td><td>").Append(H(ExportLabels.Event(e.Kind)))
              .Append("</td><td>").Append(H(ExportLabels.Severity(e.Severity))).Append("</td><td>").Append(H(e.Detail)).Append("</td></tr>");
        }
        sb.Append("</tbody></table>");

        sb.Append("<h2>Örneklerin özeti</h2>");
        sb.Append("<table><thead><tr><th>Zaman</th><th>Aşama</th><th>Lock bekleyen</th><th>Kayıtlı session</th><th>Gizli</th></tr></thead><tbody>");
        foreach (var s in d.Samples.Take(MaxSampleRows))
        {
            sb.Append("<tr><td>").Append(H(Tm(s.At, tz))).Append("</td><td>").Append(H(ExportLabels.Phase(s.Phase))).Append("</td><td>");
            if (s.Failure is { } f)
            {
                sb.Append("<span class=\"muted\">veri alınamadı (").Append(H(f.ToString())).Append(")</span></td><td></td><td></td></tr>");
                continue;
            }
            sb.Append(Num(s.Sessions.Count(r => r.IsWaitingOnLock))).Append("</td><td>").Append(Num(s.Sessions.Count))
              .Append("</td><td>").Append(Num(s.RedactedRows)).Append("</td></tr>");
        }
        sb.Append("</tbody></table>");
        if (d.Samples.Count > MaxSampleRows)
        {
            sb.Append("<p class=\"muted\">İlk ").Append(Num(MaxSampleRows)).Append(" örnek gösterildi; tamamı için \"session kayıtları (CSV)\" dışa aktarımını kullanın.</p>");
        }

        sb.Append("<p class=\"note\">Notlar: Kök bloklayıcı, PostgreSQL'in <code>pg_blocking_pids()</code> ile bildirdiği zincirin başıdır; asıl neden olduğu kesin değildir (şüpheli). ")
          .Append("Gösterilen SQL, session'ın son sorgusudur; <code>idle in transaction</code> bir session'da kilidi alan sorgu daha önce çalışmış olabilir. ")
          .Append("Session'ların sonlandırılma nedeni (bitti / sonlandırıldı) ayırt edilemez. ")
          .Append("Bu belge SQL metni içerir; paylaşmadan önce veri sınıflandırma kurallarınıza bakın.</p>");
        sb.Append("<p class=\"muted\">PgMonitor – oluşturulma: ").Append(H(Tm(generatedAt ?? DateTimeOffset.Now, tz))).Append("</p>");
        sb.Append("</body></html>");
        return sb.ToString();
    }

    private const string Css = """
        <style>
        body{font:14px/1.45 "Segoe UI",Arial,sans-serif;color:#1b2733;margin:28px auto;max-width:1280px;padding:0 20px;background:#fff}
        h1{font-size:26px;margin:0 0 6px} h2{font-size:17px;margin:28px 0 8px;border-bottom:1px solid #e2e8f0;padding-bottom:4px}
        h2 small{font-weight:400;color:#64748b;font-size:12px}
        table{border-collapse:collapse;width:100%;margin:6px 0;font-size:12.5px}
        th{background:#f1f5f9;text-align:left;font-weight:600} th,td{border:1px solid #e2e8f0;padding:5px 8px;vertical-align:top}
        table.facts{width:auto} table.facts th{width:140px}
        tr.wait td{background:#fff7ed} tr.sql td{background:#f8fafc;border-top:0}
        pre{margin:0;white-space:pre-wrap;word-break:break-word;font:12px Consolas,monospace}
        .chip{display:inline-block;padding:2px 10px;border-radius:12px;font-weight:600;font-size:12px;color:#fff;background:#64748b}
        .chip.crit{background:#b91c1c}.chip.high{background:#c2410c}.chip.warn{background:#b45309}.chip.st{background:#334155}
        .muted{color:#64748b}.note{margin-top:28px;padding:10px 14px;background:#f8fafc;border-left:4px solid #94a3b8;font-size:12.5px}
        code{background:#f1f5f9;padding:0 4px}
        @media print{body{margin:0;max-width:none}}
        </style>
        """;

    private static void Fact(StringBuilder sb, string name, string value) =>
        sb.Append("<tr><th>").Append(H(name)).Append("</th><td>").Append(H(value)).Append("</td></tr>");

    private static string SeverityClass(Severity s) => s switch
    {
        Severity.Critical => "crit",
        Severity.High => "high",
        Severity.Warning => "warn",
        _ => "",
    };

    private static string H(string? s) => WebUtility.HtmlEncode(s ?? "");

    private static string Num(long n) => n.ToString(CultureInfo.InvariantCulture);

    private static string Tm(DateTimeOffset? t, TimeZoneInfo tz) =>
        t is null ? "-" : TimeZoneInfo.ConvertTime(t.Value, tz).ToString("dd.MM.yyyy HH:mm:ss", CultureInfo.InvariantCulture);

    private static string Age(DateTimeOffset now, DateTimeOffset? since) => since is null ? "-" : IncidentEngine.Format(now - since.Value);

    private static string Db(string? db, IReadOnlyDictionary<string, string> apps) =>
        db is null ? "-" : apps.TryGetValue(db, out var a) && !string.IsNullOrWhiteSpace(a) ? $"{db} ({a})" : db;
}
