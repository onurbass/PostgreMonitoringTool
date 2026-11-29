using System.Globalization;
using System.Text;

namespace PgMonitor.Infrastructure.Export;

/// <summary>
/// Excel-friendly CSV (UTF-8 with BOM, ';' separator as used by Turkish Excel, CRLF lines). Cells that start with a
/// formula character are prefixed with an apostrophe, so SQL text or names taken from a database can never run as an
/// Excel formula (CSV injection).
/// </summary>
public static class CsvWriter
{
    public const char Separator = ';';

    public static string Build(IReadOnlyList<string> headers, IEnumerable<IReadOnlyList<string?>> rows)
    {
        ArgumentNullException.ThrowIfNull(headers);
        ArgumentNullException.ThrowIfNull(rows);
        var sb = new StringBuilder();
        AppendLine(sb, headers);
        foreach (var row in rows)
        {
            AppendLine(sb, row);
        }
        return sb.ToString();
    }

    /// <summary>Writes the text as UTF-8 with a BOM (so Excel reads Turkish characters correctly), via a temp file.</summary>
    public static void Save(string path, string content)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(content);
        var full = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        var temp = full + ".tmp";
        File.WriteAllText(temp, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        File.Move(temp, full, overwrite: true);
    }

    internal static string Cell(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return "";
        }
        var v = value;
        if (v[0] is '=' or '+' or '-' or '@' or '\t' or '\r' && !IsNumber(v))
        {
            v = "'" + v;
        }
        return v.Contains(Separator, StringComparison.Ordinal) || v.Contains('"', StringComparison.Ordinal) ||
               v.Contains('\n', StringComparison.Ordinal) || v.Contains('\r', StringComparison.Ordinal)
            ? "\"" + v.Replace("\"", "\"\"", StringComparison.Ordinal) + "\""
            : v;
    }

    private static bool IsNumber(string v) => double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out _);

    private static void AppendLine(StringBuilder sb, IEnumerable<string?> cells)
    {
        var first = true;
        foreach (var c in cells)
        {
            if (!first)
            {
                sb.Append(Separator);
            }
            first = false;
            sb.Append(Cell(c));
        }
        sb.Append("\r\n");
    }
}
