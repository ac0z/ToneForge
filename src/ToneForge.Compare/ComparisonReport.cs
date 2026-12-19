using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ToneForge.AppCore;

namespace ToneForge.Compare;

internal sealed class ComparisonReport(string left, string right, IReadOnlyList<SnapshotDifference> rows)
{
    private int Count(SnapshotChange state) => rows.Count(row => row.Change == state);

    public string Json() => JsonSerializer.Serialize(new
    {
        schemaVersion = 1,
        summary = new
        {
            changed = Count(SnapshotChange.Changed),
            added = Count(SnapshotChange.Added),
            removed = Count(SnapshotChange.Removed),
            unchanged = Count(SnapshotChange.Unchanged),
            invalid = Count(SnapshotChange.Invalid)
        },
        rows
    }, new JsonSerializerOptions
    {
        WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter<SnapshotChange>(JsonNamingPolicy.CamelCase) }
    });

    // Keys in an unrecognized preset may contain terminal control characters.
    private static string Safe(string value) => new(value.Select(c => char.IsControl(c) ? '?' : c).ToArray());

    public string Table()
    {
        int width = Math.Max("Parameter".Length, rows.Max(r => r.Key.Length));
        var table = new StringBuilder();
        table.AppendLine($"{"Parameter".PadRight(width)}  {"Before",8}  {"After",8}  Result");
        foreach (var row in rows)
        {
            table.Append($"{Safe(row.Key).PadRight(width)}  {row.Left?.ToString() ?? "-",8}  {row.Right?.ToString() ?? "-",8}  {row.Change}");
            if (row.Error != null) table.Append($"  {Safe(row.Error)}");
            table.AppendLine();
        }
        return table.ToString();
    }

    public void WriteHtml(string path)
    {
        static string Encode(string text) => WebUtility.HtmlEncode(Safe(text));
        static string Value(int? value) => value?.ToString() ?? "<span class=\"absent\">—</span>";
        var body = new StringBuilder();
        foreach (var row in rows)
        {
            string state = row.Change.ToString().ToLowerInvariant();
            string delta = row.Change == SnapshotChange.Changed
                ? $"<small>{(row.Right - row.Left):+0;-0}</small>" : "";
            string reason = row.Error == null ? "" : $"<p>{Encode(row.Error)}</p>";
            body.AppendLine($"""
                <tr class="{state}">
                  <th scope="row">{Encode(row.Key)}{reason}</th>
                  <td>{Value(row.Left)}</td><td>{Value(row.Right)}</td>
                  <td><span>{row.Change}</span>{delta}</td>
                </tr>
                """);
        }

        using var resource = typeof(ComparisonReport).Assembly.GetManifestResourceStream("Report.html")!;
        using var template = new StreamReader(resource);
        // One substitution pass prevents data containing a placeholder from
        // being interpreted as a second template instruction.
        string report = System.Text.RegularExpressions.Regex.Replace(template.ReadToEnd(), @"\{\{(\w+)\}\}",
            m => m.Groups[1].Value switch
            {
                "before" => Encode(left),
                "after" => Encode(right),
                "rows" => body.ToString(),
                "total" => rows.Count.ToString(),
                "differences" => (rows.Count - Count(SnapshotChange.Unchanged)).ToString(),
                "changed" => Count(SnapshotChange.Changed).ToString(),
                "added" => Count(SnapshotChange.Added).ToString(),
                "removed" => Count(SnapshotChange.Removed).ToString(),
                "invalid" => Count(SnapshotChange.Invalid).ToString(),
                "unchanged" => Count(SnapshotChange.Unchanged).ToString(),
                _ => throw new InvalidDataException("Unknown report field.")
            });
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
        using var writer = new StreamWriter(file, new UTF8Encoding(false));
        writer.Write(report);
    }
}
