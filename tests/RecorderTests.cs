using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;
using ErgoStravaLogger;

namespace ErgoStravaLogger.Tests;

public static class RecorderTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-10-12T12:00:00Z", CultureInfo.InvariantCulture);
    private static readonly XNamespace Tcx = "http://www.garmin.com/xmlschemas/TrainingCenterDatabase/v2";

    public static async Task RunAsync()
    {
        await TestPedallingStartsRecordingAsync();
        await TestDistanceBaselineAndCounterResetAsync();
        await TestPausesAndIdleTrimmingAsync();
        await TestDefaultPauseAndDistanceBoundaryAsync();
        await TestCadenceGapWithoutIdleTickAsync();
        await TestIndependentDaysWithContinuingDistanceAsync();
        await TestBerlinDayBoundaryAsync();
        await TestContinuousMidnightRideAsync();
        await TestUtcMidnightWithinSameBerlinDayAsync();
        await TestRestartPreservesCompletedSessionAsync();
        await TestMixedJournalRecoveryPreservesOriginalsAsync();
        await TestRecoveryPreservesShortJournalAsync();
        await TestShortJournalArchiveCollisionPreservesBothAsync();
        await TestMinimumDurationAsync();
        await TestTruncatedJournalRecoveryAsync();
        await TestCorruptMiddleJournalAsync();
        Console.WriteLine("Recorder tests passed.");
    }

    private static async Task TestPedallingStartsRecordingAsync()
    {
        using TemporaryDirectory directory = new();
        await using TrainingRecorder recorder = new(Config(directory.Path));
        await recorder.AddAsync(Sample(cadence: 0, power: 200), Start);
        Check(!recorder.IsRecording, "selected target watts must not start a workout without pedalling");
        Equal(0, Directory.GetFiles(directory.Path).Length, "standing still creates no journal");
        await recorder.AddAsync(Sample(cadence: 65, power: 0), Start.AddSeconds(1));
        Check(recorder.IsRecording, "pedalling starts a workout even with zero watts");
        Equal(1, ReadJournal(directory.Path).Length, "first pedalling sample is journalled");
    }

    private static async Task TestDistanceBaselineAndCounterResetAsync()
    {
        using TemporaryDirectory directory = new();
        await using TrainingRecorder recorder = new(Config(directory.Path));
        await recorder.AddAsync(Sample(distance: 5000), Start);
        await recorder.AddAsync(Sample(distance: 5100), Start.AddSeconds(10));
        await recorder.AddAsync(Sample(distance: 5), Start.AddSeconds(20));
        await recorder.AddAsync(Sample(distance: 20), Start.AddSeconds(30));
        Equal(2, Directory.GetFiles(directory.Path, "*.jsonl").Length, "a lower device counter starts a separate training even if it has already advanced above zero");
        string previousExport = Directory.GetFiles(directory.Path, "*.tcx").Single();
        Equal(100d, double.Parse(XDocument.Load(previousExport).Descendants(Tcx + "DistanceMeters").First().Value,
            CultureInfo.InvariantCulture), "the completed training keeps its original session distance");
        TrainingSample[] journal = ReadJournal(directory.Path, newest: true);
        Equal(0d, journal[0].DistanceMeters, "reset establishes a new distance baseline");
        Equal(15d, journal[1].DistanceMeters, "new training distance is independent of the previous counter");
        string? export = await recorder.FinishAsync();
        Check(export is not null, "distance session exports");
        Equal(15d, double.Parse(XDocument.Load(export!).Descendants(Tcx + "Lap").Single().Element(Tcx + "DistanceMeters")!.Value,
            CultureInfo.InvariantCulture), "the reset training exports as its own activity");
    }

    private static async Task TestPausesAndIdleTrimmingAsync()
    {
        using TemporaryDirectory directory = new();
        LoggerConfig config = Config(directory.Path);
        config.IdleSeconds = 10;
        await using TrainingRecorder recorder = new(config);
        await recorder.AddAsync(Sample(distance: 1000), Start);
        await recorder.AddAsync(Sample(cadence: 0, distance: 1050), Start.AddSeconds(5));
        await recorder.FinishIfIdleAsync(Start.AddSeconds(9));
        Check(recorder.IsRecording, "a brief pause keeps the workout open");
        await recorder.AddAsync(Sample(distance: 1100), Start.AddSeconds(9));
        await recorder.AddAsync(Sample(cadence: 0, distance: 1100), Start.AddSeconds(12));
        await recorder.FinishIfIdleAsync(Start.AddSeconds(18));
        Check(recorder.IsRecording, "idle countdown resets when pedalling resumes");
        await recorder.FinishIfIdleAsync(Start.AddSeconds(19));
        Check(!recorder.IsRecording, "idle deadline closes the workout");
        string export = Directory.GetFiles(directory.Path, "*.tcx").Single();
        XDocument xml = XDocument.Load(export);
        XElement[] points = xml.Descendants(Tcx + "Trackpoint").ToArray();
        Equal(3, points.Length, "internal pause retained and trailing idle trimmed");
        Equal("0", points[1].Element(Tcx + "Cadence")!.Value, "pause sample remains in the TCX");
        Equal(9d, double.Parse(xml.Descendants(Tcx + "TotalTimeSeconds").Single().Value, CultureInfo.InvariantCulture), "idle tail excluded from duration");

        await recorder.AddAsync(Sample(distance: 2000), Start.AddSeconds(30));
        Equal(0d, ReadJournal(directory.Path, newest: true)[0].DistanceMeters, "next session has its own distance baseline");
        Check(recorder.IsRecording, "pedalling after idle creates a new session");
    }

    private static async Task TestDefaultPauseAndDistanceBoundaryAsync()
    {
        using TemporaryDirectory directory = new();
        LoggerConfig config = new() { OutputDirectory = directory.Path, MinimumTrainingSeconds = 0 };
        Equal(15, config.PauseSeconds, "the default cadence pause threshold is 15 seconds");
        Equal(0, config.IdleSeconds, "the default session has no time-based finish threshold");
        await using TrainingRecorder recorder = new(config);
        await recorder.AddAsync(Sample(distance: 1000), Start);
        await recorder.AddAsync(Sample(cadence: 0, distance: 1050), Start.AddSeconds(5));
        await recorder.FinishIfIdleAsync(Start.AddSeconds(14));
        Check(recorder.IsRecording, "a pause shorter than 15 seconds keeps the session open");
        await recorder.AddAsync(Sample(distance: 1100), Start.AddSeconds(14));
        await recorder.AddAsync(Sample(cadence: 0, power: 200, distance: 1100), Start.AddSeconds(15));
        await recorder.FinishIfIdleAsync(Start.AddSeconds(29).AddMilliseconds(-1));
        Check(recorder.IsRecording && !recorder.IsPaused, "resumed cadence resets the full 15-second pause deadline");
        await recorder.FinishIfIdleAsync(Start.AddSeconds(29));
        Check(recorder.IsRecording && recorder.IsPaused, "exactly 15 seconds pauses writing while keeping the session open");
        Equal(0, Directory.GetFiles(directory.Path, "*.tcx").Length, "a 15-second pause does not export the activity");
        Equal(3, ReadJournal(directory.Path).Length, "a long pause drops its pending zero-cadence tail");
        int journalSamples = ReadJournal(directory.Path).Length;
        await recorder.AddAsync(Sample(cadence: 0, power: 200, distance: 1100), Start.AddSeconds(30));
        await recorder.FinishIfIdleAsync(Start.AddSeconds(39));
        await recorder.AddAsync(Sample(cadence: 0, power: 200, distance: 1100), Start.AddSeconds(39));
        Check(recorder.IsRecording && recorder.IsPaused, "selected watts with zero cadence cannot resume a paused session");
        Equal(1, Directory.GetFiles(directory.Path, "*.jsonl").Length, "continued idle creates no additional journal");
        Equal(journalSamples, ReadJournal(directory.Path).Length, "continued idle writes no more samples");

        await recorder.AddAsync(Sample(distance: 1120), Start.AddSeconds(100));
        Check(recorder.IsRecording && !recorder.IsPaused, "cadence with the same device counter resumes the same session");
        Equal(1, Directory.GetFiles(directory.Path, "*.jsonl").Length, "resuming a pause uses the original journal");
        TrainingSample[] resumed = ReadJournal(directory.Path);
        Equal(4, resumed.Length, "resumption writes only the new pedalling sample after the pause");
        Equal(100d, resumed[^1].DistanceMeters, "resumption preserves session distance and excludes distance reported during the paused gap");
        Check(resumed[^1].StartsNewTrack, "resuming a long pause starts a new track within the same activity");
        await recorder.AddAsync(Sample(distance: 1130), Start.AddSeconds(101));
        await recorder.AddAsync(Sample(cadence: 0, distance: 1130), Start.AddSeconds(102));
        await recorder.FinishIfIdleAsync(Start.AddSeconds(116));
        Check(recorder.IsPaused, "the resumed session can pause again after 15 seconds");
        await recorder.FinishIfIdleAsync(Start.AddSeconds(3601));
        Check(recorder.IsRecording && recorder.IsPaused, "an hour-long pause within the same local day keeps the session open until the distance resets");
        await recorder.AddAsync(Sample(cadence: 0, power: 200, distance: 0), Start.AddSeconds(3602));
        Check(!recorder.IsRecording, "a distance reset while paused completes the old training without starting an idle one");
        string firstExport = Directory.GetFiles(directory.Path, "*.tcx").Single();
        XDocument firstXml = XDocument.Load(firstExport);
        XElement[] firstPoints = firstXml.Descendants(Tcx + "Trackpoint").ToArray();
        Equal(5, firstPoints.Length, "short pauses stay in the activity while long pauses and the final tail are omitted");
        Equal("0", firstPoints[1].Element(Tcx + "Cadence")!.Value, "the short internal pause remains in the finished activity");
        TrainingSample[] firstJournal = ReadJournal(directory.Path);
        Equal(0, firstJournal[1].PowerWatts, "a short zero-cadence pause never records selected target watts as pedalling power");
        Equal(0d, firstJournal[1].SpeedMetersPerSecond, "a short zero-cadence pause records zero speed");
        Equal(2, firstXml.Descendants(Tcx + "Track").Count(), "a long pause separates tracks without splitting the activity");
        Equal(15d, double.Parse(firstXml.Descendants(Tcx + "TotalTimeSeconds").Single().Value,
            CultureInfo.InvariantCulture), "long pauses and the final waiting period do not extend active training duration");
        Equal(110d, double.Parse(firstXml.Descendants(Tcx + "Lap").Single().Element(Tcx + "DistanceMeters")!.Value,
            CultureInfo.InvariantCulture), "resumed pedalling keeps session distance while excluding the paused gap");

        await recorder.AddAsync(Sample(cadence: 0, power: 200, distance: 0), Start.AddSeconds(3603));
        Check(!recorder.IsRecording, "zero cadence after a distance reset does not start another session");
        await recorder.AddAsync(Sample(distance: 1), Start.AddSeconds(3604));
        Check(recorder.IsRecording && !recorder.IsPaused, "new cadence after a distance reset starts a separate session");
        Equal(2, Directory.GetFiles(directory.Path, "*.jsonl").Length, "resumed cadence creates a separate journal");
        Equal(0d, ReadJournal(directory.Path, newest: true).Single().DistanceMeters,
            "resumed cadence establishes a fresh distance baseline");
        await recorder.AddAsync(Sample(distance: 11), Start.AddSeconds(3605));
        string secondExport = (await recorder.FinishAsync())!;
        Check(secondExport != firstExport, "resumed cadence exports a separate activity");
        Equal(2, XDocument.Load(secondExport).Descendants(Tcx + "Trackpoint").Count(),
            "the new activity contains only resumed pedalling samples");
    }

    private static async Task TestCadenceGapWithoutIdleTickAsync()
    {
        using TemporaryDirectory directory = new();
        LoggerConfig config = new() { OutputDirectory = directory.Path, MinimumTrainingSeconds = 0 };
        await using TrainingRecorder recorder = new(config);
        await recorder.AddAsync(Sample(distance: 1000), Start);
        await recorder.AddAsync(Sample(distance: 1005), Start.AddSeconds(1));
        await recorder.AddAsync(Sample(cadence: 0, distance: 1005), Start.AddSeconds(2));
        await recorder.AddAsync(Sample(distance: 1010), Start.AddSeconds(16));
        Equal(3, ReadJournal(directory.Path).Length,
            "a cadence sample after the pause deadline drops pending idle even without a timer tick");
        Equal(1, Directory.GetFiles(directory.Path, "*.jsonl").Length,
            "a gap at the pause deadline still resumes the same session");
        await recorder.AddAsync(Sample(distance: 2000), Start.AddSeconds(2416));
        Equal(1, Directory.GetFiles(directory.Path, "*.jsonl").Length,
            "resuming after more than 15 minutes within the same local day keeps the training when its distance counter did not reset");
        Equal(0, Directory.GetFiles(directory.Path, "*.tcx").Length, "a long pause alone never completes the training");
        Check(ReadJournal(directory.Path)[^1].StartsNewTrack, "a long connection gap resumes in a new track of the same activity");
        await recorder.AddAsync(Sample(distance: 5), Start.AddSeconds(2417));
        Equal(2, Directory.GetFiles(directory.Path, "*.jsonl").Length,
            "a reset during active cadence splits the training even without a timer tick");
        Equal(1, Directory.GetFiles(directory.Path, "*.tcx").Length,
            "the reset exports the previous session before writing new-training cadence");
        Equal(0d, ReadJournal(directory.Path, newest: true).Single().DistanceMeters,
            "the reset establishes the new training's distance baseline");
    }

    private static async Task TestIndependentDaysWithContinuingDistanceAsync()
    {
        foreach (var idleTicks in new[] { false, true })
        {
            using TemporaryDirectory directory = new();
            await using TrainingRecorder recorder = new(SessionConfig(directory.Path));
            DateTimeOffset[] starts = [At("2026-11-22T14:07:46Z"), At("2026-11-29T16:09:20Z"), At("2026-11-30T19:50:00Z")];
            double[] firstDistances = [5000, 5100, 5120];
            double[] lastDistances = [5100, 5120, 5220];
            var completed = new Dictionary<string, byte[]>();
            for (var index = 0; index < starts.Length; index++)
            {
                if (idleTicks && index > 0)
                {
                    await recorder.AddAsync(Sample(cadence: 0, distance: firstDistances[index]), starts[index].AddSeconds(-1));
                    Check(!recorder.IsRecording, "an idle sample on the next local day finalizes the previous workout before new cadence");
                }
                var first = index == 1
                    ? new DeviceSample(20, 40, null, 1, firstDistances[index], TimeSpan.Zero)
                    : Sample(distance: firstDistances[index]);
                var last = first with { DistanceMeters = lastDistances[index] };
                await recorder.AddAsync(first, starts[index]);
                await recorder.AddAsync(last, starts[index].AddSeconds(10));
                if (idleTicks)
                {
                    await recorder.AddAsync(Sample(cadence: 0, distance: lastDistances[index]), starts[index].AddSeconds(11));
                    await recorder.FinishIfIdleAsync(starts[index].AddSeconds(25));
                    Check(recorder.IsRecording && recorder.IsPaused, "the fifteen-second cadence pause still keeps a same-day workout open");
                }
                Equal(index + 1, Directory.GetFiles(directory.Path, "*.jsonl").Length,
                    "each resumed local day receives an independent journal despite a continuing device counter");
                foreach (var path in Directory.GetFiles(directory.Path, "*.tcx"))
                    completed.TryAdd(path, await File.ReadAllBytesAsync(path));
            }
            await recorder.FinishAsync();
            var exports = AssertSessionExports(directory.Path, starts, [100, 20, 100]);
            foreach (var pair in completed)
                await AssertBytesUnchangedAsync(pair.Key, pair.Value, "later sessions never overwrite a previous day's export");
            var shortRide = XDocument.Load(exports[1]);
            Check(!shortRide.Descendants(Tcx + "HeartRateBpm").Any(), "low-power cadence without heart rate remains a separate recorded ride");
            foreach (var path in Directory.GetFiles(directory.Path, "*.jsonl"))
            {
                var samples = ReadJournalFile(path);
                Equal(2, samples.Length, "new-day journals contain only their own active samples");
                Equal(0d, samples[0].DistanceMeters, "new-day sessions establish a fresh relative distance baseline");
                Check(!samples[0].StartsNewTrack, "a new workout starts a new activity rather than a resumed track of the old one");
            }
        }
    }

    private static async Task TestBerlinDayBoundaryAsync()
    {
        using TemporaryDirectory directory = new();
        await using TrainingRecorder recorder = new(SessionConfig(directory.Path));
        var first = At("2026-11-29T22:59:40Z");
        var second = At("2026-11-29T23:00:10Z");
        await recorder.AddAsync(Sample(distance: 1000), first);
        await recorder.AddAsync(Sample(distance: 1100), first.AddSeconds(10));
        await recorder.AddAsync(Sample(cadence: 0, distance: 1100), first.AddSeconds(11));
        await recorder.FinishIfIdleAsync(second);
        Check(!recorder.IsRecording, "a pause across Berlin midnight finalizes the workout even while the UTC date is unchanged");
        await recorder.AddAsync(Sample(distance: 1110), second);
        await recorder.AddAsync(Sample(distance: 1120), second.AddSeconds(1));
        await recorder.FinishAsync();
        var exports = AssertSessionExports(directory.Path, [first, second], [100, 10]);
        var berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");
        Equal(first.UtcDateTime.Date, second.UtcDateTime.Date, "the fixture intentionally stays on the same UTC date");
        Check(TimeZoneInfo.ConvertTime(first, berlin).Date != TimeZoneInfo.ConvertTime(second, berlin).Date,
            "the two workouts belong to different Berlin calendar days");
        Equal(2, exports.Length, "local-day session separation cannot be replaced with a UTC-date check");
    }

    private static async Task TestContinuousMidnightRideAsync()
    {
        using TemporaryDirectory directory = new();
        await using TrainingRecorder recorder = new(SessionConfig(directory.Path));
        var first = At("2026-11-29T22:59:58Z");
        for (var index = 0; index < 4; index++)
            await recorder.AddAsync(Sample(distance: 1000 + index * 10), first.AddSeconds(index));
        Equal(1, Directory.GetFiles(directory.Path, "*.jsonl").Length,
            "continuous cadence across local midnight stays in one workout");
        Equal(0, Directory.GetFiles(directory.Path, "*.tcx").Length, "calendar midnight alone must not export an ongoing ride");
        var path = (await recorder.FinishAsync())!;
        var xml = XDocument.Load(path);
        Equal(4, xml.Descendants(Tcx + "Trackpoint").Count(), "all continuous midnight samples remain in the activity");
        Equal(3d, double.Parse(xml.Descendants(Tcx + "TotalTimeSeconds").Single().Value, CultureInfo.InvariantCulture),
            "crossing midnight does not remove a continuously measured interval");
        Equal(1, xml.Descendants(Tcx + "Track").Count(), "continuous midnight cadence does not invent a pause track");
    }

    private static async Task TestUtcMidnightWithinSameBerlinDayAsync()
    {
        using TemporaryDirectory directory = new();
        await using TrainingRecorder recorder = new(SessionConfig(directory.Path));
        var first = At("2026-11-30T23:59:40Z");
        await recorder.AddAsync(Sample(distance: 1000), first);
        await recorder.AddAsync(Sample(distance: 1100), first.AddSeconds(10));
        await recorder.AddAsync(Sample(cadence: 0, distance: 1100), first.AddSeconds(11));
        await recorder.FinishIfIdleAsync(first.AddSeconds(25));
        await recorder.AddAsync(Sample(distance: 1110), first.AddSeconds(30));
        await recorder.AddAsync(Sample(distance: 1120), first.AddSeconds(31));
        Equal(1, Directory.GetFiles(directory.Path, "*.jsonl").Length,
            "a paused ride crossing UTC midnight still resumes the same Berlin day");
        var path = (await recorder.FinishAsync())!;
        var xml = XDocument.Load(path);
        Equal(2, xml.Descendants(Tcx + "Track").Count(), "the same-day pause creates a track boundary without a separate activity");
        Equal(11d, double.Parse(xml.Descendants(Tcx + "TotalTimeSeconds").Single().Value, CultureInfo.InvariantCulture),
            "UTC midnight and the paused gap do not add unmeasured training time");
    }

    private static async Task TestRestartPreservesCompletedSessionAsync()
    {
        using TemporaryDirectory directory = new();
        var first = At("2026-11-22T14:07:46Z");
        var next = At("2026-11-30T19:50:00Z");
        string firstExport;
        await using (TrainingRecorder recorder = new(SessionConfig(directory.Path)))
        {
            await recorder.AddAsync(Sample(distance: 5000), first);
            await recorder.AddAsync(Sample(distance: 5100), first.AddSeconds(10));
            firstExport = (await recorder.FinishAsync())!;
        }
        var original = Directory.GetFiles(directory.Path).ToDictionary(path => path, File.ReadAllBytes);
        await using (TrainingRecorder restarted = new(SessionConfig(directory.Path)))
        {
            await restarted.RecoverAsync();
            Check(!restarted.IsRecording, "startup recovery exports history without reopening its old active session");
            await restarted.AddAsync(Sample(distance: 5100), next);
            await restarted.AddAsync(Sample(distance: 5150), next.AddSeconds(10));
            await restarted.FinishAsync();
            AssertSessionExports(directory.Path, [first, next], [100, 50]);
            foreach (var pair in original)
                await AssertBytesUnchangedAsync(pair.Key, pair.Value, "a restarted logger preserves the prior raw journal and completed TCX byte-for-byte");
            await restarted.RecoverAsync();
            Equal(2, Directory.GetFiles(directory.Path, "*.tcx").Length, "repeated recovery after restart creates no duplicate exports");
            Check(File.Exists(firstExport), "a later workout never reuses or removes the earlier TCX filename");
        }
    }

    private static async Task TestMixedJournalRecoveryPreservesOriginalsAsync()
    {
        foreach (var existingFirstChild in new[] { false, true })
        {
            using TemporaryDirectory directory = new();
            var starts = new[] { At("2026-11-22T14:07:46Z"), At("2026-11-29T16:09:20Z"), At("2026-11-30T19:50:00Z") };
            TrainingSample[] samples =
            [
                new(starts[0], 150, 90, 140, 7, 0), new(starts[0].AddSeconds(10), 150, 90, 140, 7, 100),
                new(starts[1], 20, 40, null, 1, 100, true), new(starts[1].AddSeconds(10), 20, 40, null, 1, 120),
                new(starts[2], 180, 95, 145, 8, 120, true), new(starts[2].AddSeconds(10), 180, 95, 145, 8, 220)
            ];
            var source = System.IO.Path.Combine(directory.Path, "training-mixed.jsonl");
            await File.WriteAllTextAsync(source, string.Join('\n', samples.Select(sample => JsonSerializer.Serialize(sample))) + "\n{\"Timestamp\":");
            var raw = await File.ReadAllBytesAsync(source);
            var firstChild = System.IO.Path.Combine(directory.Path, "training-mixed-session-001.tcx");
            byte[]? firstChildBytes = null;
            if (existingFirstChild)
            {
                await TcxWriter.WriteAsync(firstChild, samples.Take(2).ToArray());
                var xml = XDocument.Load(firstChild);
                xml.Root!.AddFirst(new XComment("Preserve this existing original export."));
                await using (var stream = File.Create(firstChild)) await xml.SaveAsync(stream, SaveOptions.None, CancellationToken.None);
                firstChildBytes = await File.ReadAllBytesAsync(firstChild);
            }
            await using TrainingRecorder recovered = new(SessionConfig(directory.Path));
            await recovered.RecoverAsync();
            AssertSessionExports(directory.Path, starts, [100, 20, 100]);
            Check(!File.Exists(System.IO.Path.ChangeExtension(source, ".tcx")), "mixed recovery must not generate a merged normal-name TCX");
            await AssertBytesUnchangedAsync(source, raw, "mixed recovery preserves every original byte, including a truncated final line");
            if (firstChildBytes is not null)
                await AssertBytesUnchangedAsync(firstChild, firstChildBytes, "recovery must not silently overwrite an existing child export");
            var exported = Directory.GetFiles(directory.Path, "*.tcx").ToDictionary(path => path, File.ReadAllBytes);
            Check(exported.Keys.All(path => System.IO.Path.GetFileName(path).StartsWith("training-mixed-session-", StringComparison.Ordinal)),
                "recovered sessions receive stable names distinct from the original mixed journal");
            await recovered.RecoverAsync();
            Equal(exported.Count, Directory.GetFiles(directory.Path, "*.tcx").Length, "repeating mixed recovery does not create duplicate activities");
            foreach (var pair in exported)
                await AssertBytesUnchangedAsync(pair.Key, pair.Value, "idempotent recovery preserves existing child exports byte-for-byte");
            await AssertBytesUnchangedAsync(source, raw, "repeated recovery never rewrites or truncates the original raw data");
        }
    }

    private static async Task TestRecoveryPreservesShortJournalAsync()
    {
        using TemporaryDirectory directory = new();
        var config = SessionConfig(directory.Path);
        config.MinimumTrainingSeconds = 30;
        var source = System.IO.Path.Combine(directory.Path, "training-short-original.jsonl");
        await File.WriteAllTextAsync(source, JsonSerializer.Serialize(JournalSample(0)) + "\n" + JsonSerializer.Serialize(JournalSample(1)) + "\n");
        var original = await File.ReadAllBytesAsync(source);
        await using TrainingRecorder recorder = new(config);
        await recorder.RecoverAsync();
        await recorder.RecoverAsync();
        Check(File.Exists(source), "recovering a short original journal retains its original path");
        await AssertBytesUnchangedAsync(source, original, "recovering a short original journal never renames, overwrites or discards its raw samples");
        Equal(0, Directory.GetFiles(directory.Path, "*.tcx").Length, "insufficient measured duration remains unexported without inventing time");
        Equal(1, Directory.GetFiles(directory.Path).Length, "repeated short recovery does not create replacement discarded files");
    }

    private static async Task TestShortJournalArchiveCollisionPreservesBothAsync()
    {
        using TemporaryDirectory directory = new();
        var config = SessionConfig(directory.Path);
        config.MinimumTrainingSeconds = 30;
        await using TrainingRecorder recorder = new(config);
        await recorder.AddAsync(Sample(), Start);
        await recorder.AddAsync(Sample(distance: 10), Start.AddSeconds(1));
        var source = Directory.GetFiles(directory.Path, "*.jsonl").Single();
        byte[] raw;
        await using (var stream = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            using var copy = new MemoryStream();
            await stream.CopyToAsync(copy);
            raw = copy.ToArray();
        }
        var previousArchive = source + ".discarded";
        byte[] previous = [0x01, 0x02, 0x03];
        await File.WriteAllBytesAsync(previousArchive, previous);
        Equal<string?>(null, await recorder.FinishAsync(), "a short session still does not become an export candidate");
        var archives = Directory.GetFiles(directory.Path, "*.jsonl.discarded");
        Equal(2, archives.Length, "an archive collision preserves both originals under distinct names");
        await AssertBytesUnchangedAsync(previousArchive, previous, "finishing a short session must not overwrite an existing archive");
        await AssertBytesUnchangedAsync(archives.Single(path => path != previousArchive), raw,
            "the new short session retains all of its original journal bytes in a separate archive");
    }

    private static async Task AssertBytesUnchangedAsync(string path, byte[] expected, string message)
    {
        var actual = await File.ReadAllBytesAsync(path);
        Check(expected.SequenceEqual(actual), message);
    }

    private static LoggerConfig SessionConfig(string output) => new()
    {
        OutputDirectory = output, MinimumTrainingSeconds = 0, IdleSeconds = 0, RecordingTimeZone = "Europe/Berlin"
    };

    private static DateTimeOffset At(string text) => DateTimeOffset.Parse(text, CultureInfo.InvariantCulture);

    private static string[] AssertSessionExports(string directory, IReadOnlyList<DateTimeOffset> starts, IReadOnlyList<double> distances)
    {
        var paths = Directory.GetFiles(directory, "*.tcx")
            .OrderBy(path => At(XDocument.Load(path).Descendants(Tcx + "Activity").Single().Element(Tcx + "Id")!.Value)).ToArray();
        Equal(starts.Count, paths.Length, "each independent training session has exactly one TCX file");
        for (var index = 0; index < paths.Length; index++)
        {
            var xml = XDocument.Load(paths[index]);
            var activity = xml.Descendants(Tcx + "Activity").Single();
            var lap = activity.Elements(Tcx + "Lap").Single();
            var points = lap.Descendants(Tcx + "Trackpoint").ToArray();
            Equal(starts[index], At(activity.Element(Tcx + "Id")!.Value), "the activity ID belongs to this session's own first sample");
            Equal(2, points.Length, "a separated activity contains only its original session's points");
            Equal(starts[index], At(points[0].Element(Tcx + "Time")!.Value), "the first sample timestamp is retained exactly");
            Equal(0d, double.Parse(points[0].Element(Tcx + "DistanceMeters")!.Value, CultureInfo.InvariantCulture), "the exported session starts at zero relative distance");
            Equal(distances[index], double.Parse(lap.Element(Tcx + "DistanceMeters")!.Value, CultureInfo.InvariantCulture), "each lap has only its own measured distance");
        }
        return paths;
    }

    private static TrainingSample[] ReadJournalFile(string path) => File.ReadAllLines(path)
        .Where(line => !string.IsNullOrWhiteSpace(line)).Select(line => JsonSerializer.Deserialize<TrainingSample>(line)!).ToArray();

    private static async Task TestMinimumDurationAsync()
    {
        using TemporaryDirectory directory = new();
        LoggerConfig config = Config(directory.Path);
        config.MinimumTrainingSeconds = 10;
        await using TrainingRecorder recorder = new(config);
        await recorder.AddAsync(Sample(), Start);
        await recorder.AddAsync(Sample(distance: 10), Start.AddSeconds(9));
        Equal<string?>(null, await recorder.FinishAsync(), "short session is not exported");
        Equal(0, Directory.GetFiles(directory.Path, "*.tcx").Length, "minimum duration prevents TCX upload candidates");
        Equal(1, Directory.GetFiles(directory.Path, "*.jsonl.discarded").Length, "short workout journal is preserved");
        await recorder.AddAsync(Sample(), Start.AddSeconds(20));
        await recorder.AddAsync(Sample(distance: 10), Start.AddSeconds(30));
        Check(await recorder.FinishAsync() is not null, "exactly the configured minimum duration exports");

        config.MinimumTrainingSeconds = 0;
        await recorder.AddAsync(Sample(), Start.AddSeconds(40));
        Equal<string?>(null, await recorder.FinishAsync(), "a one-point session is not a TCX workout");
    }

    private static async Task TestTruncatedJournalRecoveryAsync()
    {
        using TemporaryDirectory directory = new();
        string path = System.IO.Path.Combine(directory.Path, "training-crash.jsonl");
        TrainingSample[] samples = new TrainingSample[]
        {
            JournalSample(0, cadence: 80, distance: 0),
            JournalSample(10, cadence: 0, distance: 100),
            JournalSample(20, cadence: 85, distance: 200),
            JournalSample(25, cadence: 0, distance: 200)
        };
        string text = string.Join('\n', samples.Select(sample => JsonSerializer.Serialize(sample))) + "\n{\"Timestamp\":\"2026";
        await File.WriteAllTextAsync(path, text);
        await using TrainingRecorder recovered = new(Config(directory.Path));
        await recovered.RecoverAsync();
        string export = System.IO.Path.ChangeExtension(path, ".tcx");
        Check(File.Exists(export), "complete journal lines recover after a truncated final line");
        Equal(3, XDocument.Load(export).Descendants(Tcx + "Trackpoint").Count(), "recovery trims the trailing idle sample");
        Check(File.Exists(path), "source journal is preserved after recovery");
        await recovered.RecoverAsync();
        Equal(1, Directory.GetFiles(directory.Path, "*.tcx").Length, "recovery does not create duplicate exports");
    }

    private static async Task TestCorruptMiddleJournalAsync()
    {
        using TemporaryDirectory directory = new();
        string path = System.IO.Path.Combine(directory.Path, "training-corrupt.jsonl");
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(JournalSample(0)) + "\n{broken middle}\n" +
            JsonSerializer.Serialize(JournalSample(20)) + "\n");
        await using TrainingRecorder recorder = new(Config(directory.Path));
        try { await recorder.RecoverAsync(); }
        catch (JsonException)
        {
            Check(!File.Exists(System.IO.Path.ChangeExtension(path, ".tcx")), "corrupt interior records must not silently export incomplete data");
            return;
        }
        throw new Exception("Expected JsonException for a corrupt interior journal line.");
    }

    private static LoggerConfig Config(string output) => new()
    {
        OutputDirectory = output, MinimumTrainingSeconds = 0, IdleSeconds = 120
    };

    private static DeviceSample Sample(int cadence = 80, int power = 150, double distance = 0) =>
        new(power, cadence, 140, cadence > 0 ? 7.5 : 0, distance, TimeSpan.Zero);

    private static TrainingSample JournalSample(int seconds, int cadence = 80, double distance = 0) =>
        new(Start.AddSeconds(seconds), 150, cadence, 140, cadence > 0 ? 7.5 : 0, distance);

    private static TrainingSample[] ReadJournal(string directory, bool newest = false)
    {
        string[] paths = Directory.GetFiles(directory, "*.jsonl");
        string path = newest ? paths.Order(StringComparer.Ordinal).Last() : paths.Single();
        using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using StreamReader reader = new(stream);
        List<TrainingSample> result = [];
        while (reader.ReadLine() is string line)
            result.Add(JsonSerializer.Deserialize<TrainingSample>(line)!);
        return result.ToArray();
    }

    private static void Check(bool value, string message)
    {
        if (!value) throw new Exception($"Assertion failed: {message}");
    }

    private static void Equal<T>(T expected, T actual, string message) =>
        Check(EqualityComparer<T>.Default.Equals(expected, actual), $"{message}: expected {expected}, got {actual}");

    private sealed class TemporaryDirectory : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ergostrava-recorder-tests-" + Guid.NewGuid().ToString("N"));
        public TemporaryDirectory() => Directory.CreateDirectory(Path);
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
