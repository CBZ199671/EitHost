namespace EitHost.Core.Storage.Frames;

public enum RealtimeStorageMode
{
    FullRecord = 0,
    Preview = 1,
    RawAndDemod = 2
}

public sealed record RealtimeStoragePolicy(
    RealtimeStorageMode Mode,
    bool PersistContinuousRaw,
    bool PersistAllDemodulatedBlocks,
    bool PersistFullComplex256,
    bool KeepRawRingBuffer,
    bool PersistImagingFrames)
{
    public const string DebugValue = "debug";
    public const string ExperimentValue = "experiment";
    public const string ImagingValue = "imaging";
    public const string FullRecordValue = "full_record";
    public const string PreviewValue = "preview";
    public const string RawAndDemodValue = "raw_demod";
    public const string DefaultValue = RawAndDemodValue;

    public string Value => Mode switch
    {
        RealtimeStorageMode.Preview => PreviewValue,
        RealtimeStorageMode.RawAndDemod => RawAndDemodValue,
        _ => FullRecordValue
    };

    public static RealtimeStoragePolicy From(string? value)
    {
        return Normalize(value) switch
        {
            PreviewValue => new RealtimeStoragePolicy(
                RealtimeStorageMode.Preview,
                PersistContinuousRaw: false,
                PersistAllDemodulatedBlocks: false,
                PersistFullComplex256: false,
                KeepRawRingBuffer: false,
                PersistImagingFrames: false),
            var mode => new RealtimeStoragePolicy(
                mode == FullRecordValue ? RealtimeStorageMode.FullRecord : RealtimeStorageMode.RawAndDemod,
                PersistContinuousRaw: true,
                PersistAllDemodulatedBlocks: true,
                PersistFullComplex256: true,
                KeepRawRingBuffer: false,
                PersistImagingFrames: mode == FullRecordValue)
        };
    }

    public static string Normalize(string? value)
    {
        return value?.Trim().ToLowerInvariant() switch
        {
            PreviewValue => PreviewValue,
            RawAndDemodValue => RawAndDemodValue,
            FullRecordValue or DebugValue or ImagingValue or ExperimentValue => FullRecordValue,
            _ => DefaultValue
        };
    }
}
