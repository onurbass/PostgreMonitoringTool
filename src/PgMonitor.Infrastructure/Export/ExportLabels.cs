using PgMonitor.Core.Incidents;
using PgMonitor.Infrastructure.Storage;

namespace PgMonitor.Infrastructure.Export;

/// <summary>Turkish display texts shared by the screens and the exports.</summary>
public static class ExportLabels
{
    public static string Severity(Severity s) => s switch
    {
        Core.Incidents.Severity.Warning => "Uyarı",
        Core.Incidents.Severity.High => "Yüksek",
        Core.Incidents.Severity.Critical => "Kritik",
        _ => "-",
    };

    public static string Status(IncidentStatus s) => s switch
    {
        IncidentStatus.Active => "Aktif",
        IncidentStatus.Recovering => "Düzeliyor",
        IncidentStatus.Closed => "Kapandı",
        IncidentStatus.Interrupted => "Yarıda kaldı",
        _ => s.ToString(),
    };

    public static string Phase(SamplePhase p) => p switch
    {
        SamplePhase.Pre => "olay öncesi",
        SamplePhase.Active => "aktif",
        SamplePhase.Recovering => "düzelme",
        _ => p.ToString(),
    };

    public static string Event(IncidentEventKind k) => k switch
    {
        IncidentEventKind.Opened => "Olay açıldı",
        IncidentEventKind.Reopened => "Olay yeniden açıldı",
        IncidentEventKind.SeverityEscalated => "Önem arttı",
        IncidentEventKind.DatabaseAffected => "Yeni veritabanı etkilendi",
        IncidentEventKind.RecoveryStarted => "Düzelme başladı",
        IncidentEventKind.Reactivated => "Tekrar aktif",
        IncidentEventKind.Closed => "Olay kapandı",
        IncidentEventKind.GapStarted => "Veri alınamıyor",
        IncidentEventKind.GapEnded => "Veri alımı sürüyor",
        IncidentEventKind.ServerChanged => "Sunucu yeniden başladı / değişti",
        _ => k.ToString(),
    };
}
