using System.Globalization;
using System.Text.Json;
using ToneForge.AppCore;
using ToneForge.Compare;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
const string usage = "Usage: ToneForge.Compare <before.json> <after.json> [--json | --html <new.html>] [--fail-on-change]";
if (args is ["--help"] or ["-h"])
{
    Console.WriteLine(usage);
    return 0;
}

bool failOnChange = false;
bool json = false;
string? html = null;
if (args.Length < 2 || args.Take(2).Any(a => a.StartsWith("--", StringComparison.Ordinal)))
    return UsageError();
for (int i = 2; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--fail-on-change" when !failOnChange: failOnChange = true; break;
        case "--json" when !json && html is null: json = true; break;
        case "--html" when !json && html is null && i + 1 < args.Length &&
            args[i + 1].EndsWith(".html", StringComparison.OrdinalIgnoreCase):
            html = args[++i];
            break;
        default: return UsageError();
    }
}
try
{
    SnapshotInput left = SnapshotInput.Read(args[0]);
    SnapshotInput right = SnapshotInput.Read(args[1]);
    var rows = SnapshotComparison.Compare(left.Samples, right.Samples);
    if (rows.Count == 0)
        throw new InvalidDataException("Neither document contains comparable raw readings.");
    var report = new ComparisonReport(left.Name, right.Name, rows);
    if (html is not null)
    {
        report.WriteHtml(html);
        Console.WriteLine("Comparison report saved.");
    }
    else Console.WriteLine(json ? report.Json() : report.Table());
    if (rows.Any(row => row.Change == SnapshotChange.Invalid)) return 1;
    return failOnChange && rows.Any(row => row.Change != SnapshotChange.Unchanged) ? 3 : 0;
}
catch (Exception error) when (error is IOException or UnauthorizedAccessException or
    JsonException or InvalidDataException or NotSupportedException or ArgumentException)
{
    Console.Error.WriteLine("Comparison failed: " + error.Message);
    return 2;
}

static int UsageError()
{
    Console.Error.WriteLine(usage);
    return 2;
}
