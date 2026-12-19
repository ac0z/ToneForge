using ToneForge.AppCore;
using static ToneForge.AppCore.SnapshotChange;
using static ToneForge.AppCore.SnapshotComparison;

internal static class SnapshotComparisonValidation
{
    internal static void Run(Action<bool, string> check)
    {
        var left = FromDeviceSnapshot(new DeviceSnapshot { PanelGain = 0, TemporaryGain = 95, Bass = 0 });
        SnapshotSample[] right = [new("temporarygain", 0, 1), new(" PanelGAIN ", 0, 1), new("Volume", 0, 1)];
        var rows = Compare(left, right);
        check(rows is [
            { Key: "Bass", Left: 0, Right: null, Change: Removed },
            { Key: "PanelGain", Left: 0, Right: 0, Change: Unchanged },
            { Key: "TemporaryGain", Left: 95, Right: 0, Change: Changed },
            { Key: "Volume", Left: null, Right: 0, Change: Added }
        ], "snapshot keeps panel and temporary gain separate and zero distinct from absent");
        check(rows.SequenceEqual(Compare(left.Reverse(), right.Reverse())) && rows.All(r => r.Error is null),
            "snapshot normalizes registry casing and uses ordinal order regardless of input order");
        check(Compare([], []).Count == 0, "empty snapshots invent no parameter values");

        var delay = new SnapshotSample("DelayTime", 342, 2);
        check(Compare([delay], [delay with { RawValue = 86 }]).Single() is
            { Left: 342, Right: 86, Change: Changed }, "snapshot preserves the high seven bits of DelayTime");
        check(Compare([delay], [delay with { DataLength = 1, RawValue = 86 }]).Single() is
            { Left: 342, Right: null, Change: Invalid, Error: "Right: Expected width 2, got 1" },
            "snapshot rejects a truncated two-byte parameter even if its value fits");
        check(Compare([new("Volume", 127, 1), new("DelayTime", 16383, 2)], []).All(r => r.Change == Removed)
            && Compare([new("Volume", 128, 1), new("DelayTime", 16384, 2), new("Bass", -1, 1)], [])
                .All(r => r.Change == Invalid), "snapshot checks signed and overflowing raw values by MIDI width");
        check(Compare([new("Gain", 50, 1), new("ModulationAssignment", 4, 1)], [])
            .All(r => r.Change == Invalid), "snapshot rejects ambiguous gain and a key with no registered width");
        check(Compare([new("Bass", 1, 1), new(" bass", 1, 1)], []).Single() is
            { Change: Invalid, Error: "Left: Duplicate parameter" }, "duplicate keys cannot hide behind casing");
        check(Compare([new("Presence", null, 1)], [new("Presence", 0, 1, Error: "Timeout")]).Single() is
            { Change: Invalid, Left: null, Right: null, Error: "Left: Missing raw value. Right: Timeout" },
            "failed readings report both sides and never masquerade as an addition or removal");

        var before = new SnapshotSample("PanelGain", 0, 1, "sentinel-before");
        var after = before with { Stage = "sentinel-after" };
        check(Compare([before, delay, after], [new("PanelGain", 0, 1)]).Single(r => r.Key == "PanelGain")
            is { Change: Unchanged, Left: 0 }, "stable sentinels collapse to one reading");
        check(Compare([before, after with { RawValue = 1 }], [new("PanelGain", 0, 1)]).Single() is
            { Change: Invalid, Left: null, Right: 0, Error: "Left: Unstable sentinel (0 to 1)" },
            "drifting sentinels invalidate the affected side");
        check(Compare([], [before, after with { Error = "Timeout" }]).Single() is
            { Change: Invalid, Error: "Right: sentinel-after: Timeout" }, "failed sentinels identify their stage");
        check(Compare([before], []).Single().Change == Invalid &&
            Compare([after, before], []).Single().Change == Invalid &&
            Compare([before, before, after], []).Single().Change == Invalid &&
            Compare([before with { Key = "Bass" }, after with { Key = "Bass" }], []).Single().Change == Invalid &&
            Compare([delay with { Stage = "unknown" }], []).Single().Change == Invalid,
            "snapshot rejects incomplete, reversed, duplicate, unexpected and unknown stages");

        var preset = new ToneForgePreset
        {
            AmpTypeRaw = 4,
            ParameterRawValues = { ["AmpType"] = 4, ["Bass"] = 0, ["DelayTime"] = 342 },
            EqRawValues = { ["Bass"] = 0, ["Treble"] = 60 },
            Effects = { new() { RawParameters = { ["Bass"] = 20 } } }
        };
        var saved = FromPreset(preset);
        check(saved.Count == 4 && saved.Contains(delay) && Compare(saved, saved).All(r => r.Change == Unchanged),
            "preset conversion merges matching amp and EQ mirrors and excludes effect-local values");
        preset.EqRawValues["Bass"] = 1;
        preset.AmpTypeRaw = 3;
        check(Compare(saved, FromPreset(preset)).Where(r => r.Change == Invalid).Select(r => r.Key)
            .SequenceEqual(["AmpType", "Bass"]), "conflicting preset mirrors are reported as invalid");
    }
}
