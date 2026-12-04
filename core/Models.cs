using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace YunYunConverter.Core;

public sealed record OsuTimingPoint(
  double TimeMs,
  double BeatLengthMs,
  int Meter,
  bool IsUninherited
);

public sealed record OsuHitObject(
  int X,
  double TimeMs,
  bool IsHold,
  double EndTimeMs
);

public sealed class OsuBeatmap
{
  public required string SourceEntryName { get; init; }
  public required int Mode { get; init; }
  public required double CircleSize { get; init; }
  public required string Title { get; init; }
  public string TitleUnicode { get; init; } = "";
  public required string Artist { get; init; }
  public string ArtistUnicode { get; init; } = "";
  public required string Creator { get; init; }
  public required string Version { get; init; }
  public int BeatmapId { get; init; }
  public int BeatmapSetId { get; init; }
  public required string AudioFilename { get; init; }
  public string BackgroundFilename { get; init; } = "";
  public required IReadOnlyList<OsuTimingPoint> TimingPoints { get; init; }
  public required IReadOnlyList<OsuHitObject> HitObjects { get; init; }

  public bool IsFourKeyMania => Mode == 3 && Math.Abs(CircleSize - 4.0) < 0.01;
  public int NoteCount => HitObjects.Count;
  public int HoldCount { get; init; }
  public double DurationSec { get; init; }
  public double NotesPerSecond { get; init; }
  public int EstimatedDifficulty { get; init; }
  public double InitialBpm { get; init; }
  public double PreviewTimeSec { get; init; }

  public string PreferredTitle => string.IsNullOrWhiteSpace(Title) ? TitleUnicode : Title;
  public string PreferredArtist => string.IsNullOrWhiteSpace(Artist) ? ArtistUnicode : Artist;
}

public sealed class OsuBeatmapSet
{
  public required string SourcePath { get; init; }
  public required bool IsZipArchive { get; init; }
  public int BeatmapSetId { get; init; }
  public required IReadOnlyList<OsuBeatmap> AllBeatmaps { get; init; }
  public required IReadOnlyList<OsuBeatmap> FourKeyBeatmaps { get; init; }
  public required IReadOnlyDictionary<string, int> SkippedModeCounts { get; init; }
}

// Writes whole numbers as 120.0 instead of 120, matching YunYunEditor's output for YunYunLoader's double fields.
public sealed class DoubleWithDecimalJsonConverter : JsonConverter<double>
{
  public override double Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    => reader.GetDouble();

  public override void Write(Utf8JsonWriter writer, double value, JsonSerializerOptions options)
  {
    // JSON has no NaN or Infinity, so they would fail to serialize.
    if (!double.IsFinite(value))
    {
      writer.WriteNumberValue(0.0);
      return;
    }

    if (Math.Abs(value - Math.Truncate(value)) < 1e-12 && Math.Abs(value) < 1e15)
    {
      writer.WriteRawValue(((long)Math.Truncate(value)).ToString(CultureInfo.InvariantCulture) + ".0");
      return;
    }

    writer.WriteNumberValue(value);
  }
}

public sealed class YunYunSongJson
{
  public required string ID { get; init; }
  public required string Audio { get; init; }
  public required string Icon { get; init; }
  public required string Title { get; init; }
  public required string Artist { get; init; }
  public required string ListArtist { get; init; }
  public required string Lyricist { get; init; }
  public required string Composer { get; init; }
  public required string Arranger { get; init; }
  [JsonConverter(typeof(DoubleWithDecimalJsonConverter))]
  public double PreviewTime { get; init; }
  public required IReadOnlyList<YunYunLevelRef> Levels { get; init; }
}

public sealed class YunYunLevelRef
{
  public required string Editor { get; init; }
  public required int Difficulty { get; init; }
  public required string Path { get; init; }
}

public sealed class YunYunBpmEvent
{
  public required int Tick { get; init; }
  [JsonConverter(typeof(DoubleWithDecimalJsonConverter))]
  public required double Bpm { get; init; }
}

public sealed class YunYunTimeSignatureEvent
{
  public required int Tick { get; init; }
  public required int Numerator { get; init; }
  public required int Denominator { get; init; }
}

public sealed class YunYunSingleNote
{
  public required int Tick { get; init; }
  public required int Lane { get; init; }
  public int Type { get; init; }
}

public sealed class YunYunHoldNote
{
  public required int Tick { get; init; }
  public required int Lane { get; init; }
  public int Type { get; init; }
  public required int Duration { get; init; }
}

public sealed class YunYunLevelJson
{
  public int Version { get; init; } = 1;
  public required string MusicInfoName { get; init; }
  public required int Level { get; init; }
  public required string MusicPath { get; init; }
  [JsonConverter(typeof(DoubleWithDecimalJsonConverter))]
  public required double ScoreOffset { get; init; }
  public required YunYunBpmEvent InitBpm { get; init; }
  public required YunYunTimeSignatureEvent InitTimeSignature { get; init; }
  public required IReadOnlyList<YunYunBpmEvent> BpmChangeEvents { get; init; }
  public required IReadOnlyList<YunYunTimeSignatureEvent> TimeSignature { get; init; }
  // osu! maps have nothing for phase changes, shift notes or rush notes, but the arrays still have to be in the JSON.
  public IReadOnlyList<object> PhaseChangeEvents { get; init; } = [];
  public required IReadOnlyList<YunYunSingleNote> SingleNotes { get; init; }
  public required IReadOnlyList<YunYunHoldNote> HoldNotes { get; init; }
  public IReadOnlyList<object> ShiftNotes { get; init; } = [];
  public IReadOnlyList<object> RushNotes { get; init; } = [];
}

public sealed class ConversionOptions
{
  public required string OutputDirectory { get; init; }
  public bool OutputZip { get; init; }
  public string? SongIdOverride { get; init; }
}

public sealed record ConvertedLevelSummary(
  int LevelSlot,
  int Difficulty,
  string VersionName,
  string FileName,
  int SingleNoteCount,
  int HoldNoteCount
);

public sealed class ConversionResult
{
  public required string OutputPath { get; init; }
  public required string SongId { get; init; }
  public required IReadOnlyList<ConvertedLevelSummary> Levels { get; init; }
  public required IReadOnlyList<string> Warnings { get; init; }
}
