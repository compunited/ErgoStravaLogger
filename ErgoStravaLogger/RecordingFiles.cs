using System.Globalization;
using System.Text.Json;
using System.Xml;

namespace ErgoStravaLogger;

public static class RecordingFiles
{
    public static long? ActivityId(string file)
    {
        try
        {
            if (!File.Exists(file + ".upload.json")) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(file + ".upload.json"));
            if (doc.RootElement.TryGetProperty("ActivityId", out var id) && id.TryGetInt64(out var number) && number > 0) return number;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
        return null;
    }

    public static bool IsUploaded(string file) => ActivityId(file).HasValue;

    public static object[] List(string directory)
    {
        string[] paths;
        try { paths = Directory.GetFiles(directory, "*.tcx"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
        return paths.Select(ReadEntry).OfType<RecordingEntry>()
            .OrderByDescending(entry => entry.StartedAt ?? new DateTimeOffset(entry.ExportedAt)).Take(30)
            .Select(entry => (object)new
            {
                name = entry.Name, bytes = entry.Bytes, createdAt = entry.ExportedAt,
                startedAt = entry.StartedAt, exportedAt = entry.ExportedAt,
                uploaded = entry.ActivityId.HasValue, activityId = entry.ActivityId, error = (string?)null
            }).ToArray();
    }

    private static RecordingEntry? ReadEntry(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return null;
            return new(info.Name, info.Length, info.LastWriteTimeUtc, ReadStartedAt(path), ActivityId(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static DateTimeOffset? ReadStartedAt(string path)
    {
        const string tcx = "http://www.garmin.com/xmlschemas/TrainingCenterDatabase/v2";
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            int? activityDepth = null;
            while (reader.Read())
            {
                if (!activityDepth.HasValue)
                {
                    if (reader.NodeType != XmlNodeType.Element || reader.LocalName != "Activity" || reader.NamespaceURI != tcx) continue;
                    if (reader.IsEmptyElement) return null;
                    activityDepth = reader.Depth;
                }
                else if (reader.NodeType == XmlNodeType.Element && reader.Depth == activityDepth.Value + 1 && reader.NamespaceURI == tcx)
                {
                    if (reader.LocalName == "Id")
                        return DateTimeOffset.TryParse(reader.ReadElementContentAsString(), CultureInfo.InvariantCulture,
                            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var start) ? start : null;
                    // A missing Activity/Id must not cause a scan through every measurement.
                    if (reader.LocalName == "Lap") return null;
                }
                else if (reader.NodeType == XmlNodeType.EndElement && reader.Depth == activityDepth.Value) return null;
            }
        }
        catch (Exception ex) when (ex is IOException or XmlException or UnauthorizedAccessException) { }
        return null;
    }

    private sealed record RecordingEntry(string Name, long Bytes, DateTime ExportedAt, DateTimeOffset? StartedAt, long? ActivityId);
}
