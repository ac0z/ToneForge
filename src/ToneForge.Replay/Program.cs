using System.Text.Json;
using ToneForge.Replay;

bool interrupted = args is ["--interrupted", _];
if (!interrupted && (args.Length != 1 || args[0] is "--help" or "-h" or "--interrupted"))
{
    Console.WriteLine("Usage: ToneForge.Replay <simulation-sweep.json>");
    Console.WriteLine("       ToneForge.Replay --interrupted <synthetic-trace.json>");
    return args is ["--help" or "-h"] ? 0 : 2;
}

try
{
    using var file = File.OpenRead(args[^1]);
    if (file.Length > 1024 * 1024)
        throw new InvalidDataException("The simulation sweep exceeds 1 MiB.");

    if (interrupted)
    {
        var report = await SweepReplay.RunInterruptedAsync(file);
        Console.Error.WriteLine($"Replay interrupted: {report.Cause} at {report.FirstFailure}.");
        Console.Error.WriteLine($"Last successful read before failure: {report.LastSuccess?.ToString() ?? "none"}.");
        Console.Error.WriteLine($"Quarantined late replies: {report.Quarantined}.");
        if (report.Recovery != null)
            Console.Error.WriteLine($"Recovered on retry: {report.Recovery}.");
        return 1;
    }

    ReplaySummary summary = await SweepReplay.RunAsync(file);
    Console.WriteLine($"Replay passed: {summary.Reads} reads, {summary.Parameters} parameters, " +
        $"{summary.Sentinels} stable sentinels, {summary.AuditRecords} audit records.");
    return 0;
}
catch (JsonException error)
{
    Console.Error.WriteLine($"Replay failed: invalid JSON at line {error.LineNumber + 1}, " +
        $"byte {error.BytePositionInLine + 1}. {error.Message}");
    return 1;
}
catch (InvalidDataException error)
{
    Console.Error.WriteLine("Replay failed: " + error.Message);
    return 1;
}
catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
{
    Console.Error.WriteLine("Cannot open session: " + error.Message);
    return 2;
}
