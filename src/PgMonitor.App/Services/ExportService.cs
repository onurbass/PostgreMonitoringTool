using System.Globalization;
using System.IO;
using Microsoft.Win32;
using PgMonitor.Infrastructure.Export;
using PgMonitor.Infrastructure.Storage;

namespace PgMonitor.App.Services;

/// <summary>Result of an export. An empty message means the user cancelled the dialog.</summary>
public sealed record ExportOutcome(bool Ok, string Message, string? Path = null)
{
    public static ExportOutcome Cancelled { get; } = new(false, "");
}

public interface IFileDialogs
{
    string? SaveFile(string title, string suggestedName, string filter);

    string? PickFolder(string title);
}

public sealed class WpfFileDialogs : IFileDialogs
{
    public string? SaveFile(string title, string suggestedName, string filter)
    {
        var dialog = new SaveFileDialog { Title = title, FileName = suggestedName, Filter = filter, OverwritePrompt = true, AddExtension = true };
        return dialog.ShowDialog() == true ? dialog.FileName : null;
    }

    public string? PickFolder(string title)
    {
        var dialog = new OpenFolderDialog { Title = title };
        return dialog.ShowDialog() == true ? dialog.FolderName : null;
    }
}

/// <summary>
/// Thin glue between the screens and the export engine (Infrastructure, tested): asks for a file or folder, builds the content
/// from the stored data and writes it. Read-only with respect to the monitoring data.
/// </summary>
public sealed class ExportService(Func<IMonitorStore?> store, Func<IReadOnlyDictionary<string, string>> apps, IFileDialogs dialogs)
{
    private const string CsvFilter = "CSV dosyası (*.csv)|*.csv";
    private const string HtmlFilter = "HTML raporu (*.html)|*.html";
    private const string DbFilter = "SQLite veritabanı (*.db)|*.db";

    private static string Stamp => DateTime.Now.ToString("yyyyMMdd-HHmm", CultureInfo.InvariantCulture);

    private static readonly ExportOutcome NoStore = new(false, "Veri kaynağı henüz hazır değil.");

    public ExportOutcome IncidentList() => Save("Olay listesini kaydet", $"pgmonitor-olaylar-{Stamp}.csv", CsvFilter, s =>
    {
        var all = s.ListIncidents(int.MaxValue);
        return (Exports.IncidentList(all, apps()), $"{all.Count} olay");
    });

    public ExportOutcome IncidentEvents(long id) => Incident(id, "Zaman çizelgesini kaydet", $"pgmonitor-olay-{id:0000}-zaman-cizelgesi-{Stamp}.csv", CsvFilter,
        d => (Exports.IncidentEvents(d), $"Olay #{id}: {d.Events.Count} kayıt"));

    public ExportOutcome IncidentSessions(long id) => Incident(id, "Session kayıtlarını kaydet", $"pgmonitor-olay-{id:0000}-session-kayitlari-{Stamp}.csv", CsvFilter,
        d => (Exports.IncidentSessions(d, apps()), $"Olay #{id}: {d.Samples.Sum(x => x.Sessions.Count)} session kaydı"));

    public ExportOutcome IncidentReport(long id) => Incident(id, "Olay raporunu kaydet", $"pgmonitor-olay-{id:0000}-rapor-{Stamp}.html", HtmlFilter,
        d => (BuildReport(d), $"Olay #{id} raporu"));

    public ExportOutcome LockWaits() => Save("Lock beklemelerini kaydet", $"pgmonitor-lock-beklemeleri-{Stamp}.csv", CsvFilter, s =>
    {
        var all = s.ListLockWaits(int.MaxValue);
        return (Exports.LockWaits(all, apps()), $"{all.Count} lock beklemesi");
    });

    public ExportOutcome LongTransactions() => Save("Uzun transaction'ları kaydet", $"pgmonitor-uzun-transactionlar-{Stamp}.csv", CsvFilter, s =>
    {
        var all = s.ListLongTransactions(int.MaxValue);
        return (Exports.LongTransactions(all, apps()), $"{all.Count} transaction");
    });

    // ------------------------------------------------------------------ slow exports: ask first (UI thread), then work in the background

    public string? ChooseBackupPath() => dialogs.SaveFile("Veri yedeğini kaydet", $"pgmonitor-yedek-{Stamp}.db", DbFilter);

    public ExportOutcome Backup(string path)
    {
        if (store() is not { } s)
        {
            return NoStore;
        }
        try
        {
            var size = s.BackupTo(path);
            return new(true, string.Create(CultureInfo.InvariantCulture, $"Yedek alındı ({size / 1024.0 / 1024.0:0.0} MB): {path}"), path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
        {
            return new(false, "Yedek alınamadı: " + ex.GetType().Name);
        }
    }

    public string? ChooseArchiveFolder() => dialogs.PickFolder("Arşivin kaydedileceği klasörü seçin");

    /// <summary>Writes every incident as an HTML report plus CSV files into a new sub-folder; nothing is removed from the database.</summary>
    public ExportOutcome Archive(string parentFolder)
    {
        if (store() is not { } s)
        {
            return NoStore;
        }
        try
        {
            var folder = Path.Combine(parentFolder, $"pgmonitor-arsiv-{Stamp}");
            Directory.CreateDirectory(folder);
            var map = apps();
            var incidents = s.ListIncidents(int.MaxValue);
            CsvWriter.Save(Path.Combine(folder, "olaylar.csv"), Exports.IncidentList(incidents, map));
            CsvWriter.Save(Path.Combine(folder, "lock-beklemeleri.csv"), Exports.LockWaits(s.ListLockWaits(int.MaxValue), map));
            CsvWriter.Save(Path.Combine(folder, "uzun-transactionlar.csv"), Exports.LongTransactions(s.ListLongTransactions(int.MaxValue), map));
            foreach (var i in incidents)
            {
                if (s.GetIncident(i.Id) is not { } d)
                {
                    continue;
                }
                var name = string.Create(CultureInfo.InvariantCulture, $"olay-{i.Id:0000}_{i.OpenedAt.ToLocalTime():yyyyMMdd-HHmm}");
                File.WriteAllText(Path.Combine(folder, name + ".html"), BuildReport(d), new System.Text.UTF8Encoding(true));
                CsvWriter.Save(Path.Combine(folder, name + "_session-kayitlari.csv"), Exports.IncidentSessions(d, map));
                CsvWriter.Save(Path.Combine(folder, name + "_zaman-cizelgesi.csv"), Exports.IncidentEvents(d));
            }
            return new(true, $"{incidents.Count} olay arşivlendi: {folder}", folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(false, "Arşiv yazılamadı: " + ex.GetType().Name);
        }
    }

    // ------------------------------------------------------------------ helpers

    private string BuildReport(StoredIncidentDetail d) => Infrastructure.Export.IncidentReport.Build(d, apps());

    private ExportOutcome Incident(long id, string title, string name, string filter, Func<StoredIncidentDetail, (string Content, string What)> build)
    {
        if (store() is not { } s)
        {
            return NoStore;
        }
        if (s.GetIncident(id) is not { } detail)
        {
            return new(false, "Olay bulunamadı.");
        }
        var path = dialogs.SaveFile(title, name, filter);
        if (path is null)
        {
            return ExportOutcome.Cancelled;
        }
        try
        {
            var (content, what) = build(detail);
            Write(path, content);
            return new(true, $"{what} kaydedildi: {path}", path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(false, "Kaydedilemedi: " + ex.GetType().Name);
        }
    }

    private ExportOutcome Save(string title, string name, string filter, Func<IMonitorStore, (string Content, string What)> build)
    {
        if (store() is not { } s)
        {
            return NoStore;
        }
        var path = dialogs.SaveFile(title, name, filter);
        if (path is null)
        {
            return ExportOutcome.Cancelled;
        }
        try
        {
            var (content, what) = build(s);
            Write(path, content);
            return new(true, $"{what} kaydedildi: {path}", path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(false, "Kaydedilemedi: " + ex.GetType().Name);
        }
    }

    /// <summary>CSV and HTML are both written as UTF-8 with a BOM (Excel and browsers read Turkish characters correctly).</summary>
    private static void Write(string path, string content) => CsvWriter.Save(path, content);
}
