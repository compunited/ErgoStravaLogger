using System.Globalization;
using System.Text.Json;
using ErgoStravaLogger;

namespace ErgoStravaLogger.Tests;

public static class RecordingFilesTests
{
    public static async Task RunAsync()
    {
        var directory = Path.Combine(Path.GetTempPath(), "ergo-recording-list-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            await UsesActivityDatesInsteadOfFileDatesAsync(directory);
            await MalformedMetadataDoesNotBreakListingAsync(directory);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private static async Task UsesActivityDatesInsteadOfFileDatesAsync(string directory)
    {
        var cases = new[]
        {
            (Name: "training-20261122-original.tcx", Start: "2026-11-22T14:07:46.529Z", Export: "2026-12-01T10:00:00Z"),
            (Name: "training-20261122-original-session-002.tcx", Start: "2026-11-29T17:09:20+01:00", Export: "2026-11-22T10:00:00Z"),
            (Name: "training-20261130-later.tcx", Start: "2026-11-30T20:50:00Z", Export: "2026-11-23T10:00:00Z")
        };
        foreach (var item in cases)
        {
            var path = Path.Combine(directory, item.Name);
            await File.WriteAllTextAsync(path, $"<TrainingCenterDatabase xmlns=\"http://www.garmin.com/xmlschemas/TrainingCenterDatabase/v2\"><Activities><Activity Sport=\"Biking\"><Id>{item.Start}</Id><Lap><Track /></Lap></Activity><Activity Sport=\"Biking\"><Id>2027-01-01T00:00:00Z</Id></Activity></Activities></TrainingCenterDatabase>");
            File.SetLastWriteTimeUtc(path, Parse(item.Export).UtcDateTime);
        }
        var before = Directory.GetFiles(directory).ToDictionary(path => path, File.ReadAllBytes);
        var rows = JsonSerializer.SerializeToElement(RecordingFiles.List(directory)).EnumerateArray().ToArray();
        Check(rows.Select(row => row.GetProperty("name").GetString()).SequenceEqual(cases.Reverse().Select(item => item.Name)),
            "recordings sort by their actual first Activity/Id, not filename or export time");
        foreach (var item in cases)
        {
            var row = rows.Single(row => row.GetProperty("name").GetString() == item.Name);
            Check(row.GetProperty("startedAt").GetDateTimeOffset() == Parse(item.Start), "the actual activity start survives delayed export and child filenames");
            Check(row.GetProperty("exportedAt").GetDateTime() == Parse(item.Export).UtcDateTime, "exportedAt reports the file's modification time");
            Check(row.GetProperty("createdAt").GetDateTime() == row.GetProperty("exportedAt").GetDateTime(), "legacy createdAt retains its previous export-time meaning");
            var actual = await File.ReadAllBytesAsync(Path.Combine(directory, item.Name));
            Check(before[Path.Combine(directory, item.Name)].SequenceEqual(actual), "reading metadata never modifies the original TCX");
        }
    }

    private static async Task MalformedMetadataDoesNotBreakListingAsync(string directory)
    {
        var invalid = new[]
        {
            (Name: "invalid.tcx", Text: "<broken", Export: "2026-11-23T12:00:00Z"),
            (Name: "empty.tcx", Text: "", Export: "2026-11-21T12:00:00Z"),
            (Name: "doctype.tcx", Text: "<!DOCTYPE TrainingCenterDatabase [<!ENTITY stamp '2026-12-01T12:00:00Z'>]><TrainingCenterDatabase xmlns=\"http://www.garmin.com/xmlschemas/TrainingCenterDatabase/v2\"><Activities><Activity><Id>&stamp;</Id></Activity></Activities></TrainingCenterDatabase>", Export: "2026-11-20T12:00:00Z")
        };
        foreach (var item in invalid)
        {
            var path = Path.Combine(directory, item.Name);
            await File.WriteAllTextAsync(path, item.Text);
            File.SetLastWriteTimeUtc(path, Parse(item.Export).UtcDateTime);
        }
        var before = invalid.ToDictionary(item => item.Name, item => File.ReadAllBytes(Path.Combine(directory, item.Name)));
        var rows = JsonSerializer.SerializeToElement(RecordingFiles.List(directory)).EnumerateArray().ToArray();
        foreach (var item in invalid)
        {
            var row = rows.Single(row => row.GetProperty("name").GetString() == item.Name);
            Check(row.GetProperty("startedAt").ValueKind == JsonValueKind.Null, "malformed, empty or DTD-based TCX metadata has no inferred start time");
            Check(row.GetProperty("exportedAt").GetDateTime() == Parse(item.Export).UtcDateTime, "invalid metadata retains a usable export-date fallback");
            var actual = await File.ReadAllBytesAsync(Path.Combine(directory, item.Name));
            Check(before[item.Name].SequenceEqual(actual), "invalid original files remain byte-for-byte unchanged");
        }
        var names = rows.Select(row => row.GetProperty("name").GetString()).ToArray();
        Check(Array.IndexOf(names, "invalid.tcx") < Array.IndexOf(names, "training-20261122-original.tcx"),
            "missing activity dates sort using export time rather than breaking the recording list");
        Check(RecordingFiles.List(Path.Combine(directory, "missing")).Length == 0, "an unavailable recording directory does not break status reporting");
    }

    private static DateTimeOffset Parse(string value) => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture);
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception("Assertion failed: " + message);
    }
}
