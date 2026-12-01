namespace ErgoStravaLogger;

/// <summary>Separates paused rides on different local training dates without splitting continuous midnight rides.</summary>
public sealed class TrainingSessionPolicy
{
    private readonly TimeZoneInfo timeZone;
    private readonly TimeSpan pause;

    public TrainingSessionPolicy(string timeZoneId = "Europe/Berlin", int pauseSeconds = 15)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(timeZoneId);
        if (pauseSeconds < 1) throw new ArgumentOutOfRangeException(nameof(pauseSeconds));
        timeZone = TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
        pause = TimeSpan.FromSeconds(pauseSeconds);
    }

    public bool EndsSession(DateTimeOffset lastActive, DateTimeOffset now) =>
        now - lastActive >= pause &&
        TimeZoneInfo.ConvertTime(lastActive, timeZone).Date != TimeZoneInfo.ConvertTime(now, timeZone).Date;

    /// <summary>Partitions recorded samples without estimating missing measurements; every ride gets its own distance origin.</summary>
    public IReadOnlyList<IReadOnlyList<TrainingSample>> Split(IReadOnlyList<TrainingSample> samples)
    {
        ArgumentNullException.ThrowIfNull(samples);
        var result = new List<IReadOnlyList<TrainingSample>>();
        var current = new List<TrainingSample>();
        DateTimeOffset? lastActive = null;
        double origin = 0;
        foreach (var sample in samples)
        {
            if (sample.CadenceRpm > 0 && lastActive.HasValue && EndsSession(lastActive.Value, sample.Timestamp))
            {
                result.Add(current.ToArray());
                current.Clear();
            }
            if (current.Count == 0) origin = sample.DistanceMeters;
            current.Add(sample with
            {
                DistanceMeters = sample.DistanceMeters - origin,
                StartsNewTrack = current.Count > 0 && sample.StartsNewTrack
            });
            if (sample.CadenceRpm > 0) lastActive = sample.Timestamp;
        }
        if (current.Count > 0) result.Add(current.ToArray());
        return result;
    }
}
