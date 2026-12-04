using System.IO.Compression;
using System.Text;
using System.Text.Json;
using SkiaSharp;

namespace YunYunConverter.Core;

public static class YunYunConverter
{
  public const int Tpqn = 480;
  public const double MaxBpm = 500.0;
  public const double MinBpm = 1.0;
  public const int CoverWidth = 900;
  public const int CoverHeight = 400;
  private const long MaxAssetBytes = 200L * 1024 * 1024;
  // Above 8K, so only absurd images are rejected.
  private const long MaxCoverPixels = 40_000_000;

  // Yunyun's GameController adds +32ms to audio time; NLayer MP3 decoding adds ~25ms vs osu!/BASS.
  // Both were tuned on output from the Vorbis encoder, which drops its first half block so audio plays ~23ms early.
  public const double GameViewOffsetSec = 0.032;
  public const double Mp3DecoderOffsetSec = 0.025;

  public static readonly int[] SupportedLevelSlots = [1, 3, 4, 5];

  private static readonly JsonSerializerOptions JsonOptions = new()
  {
    WriteIndented = true
  };

  private readonly record struct TempoSegment(int Tick, double Sec, double SecondsPerTick, double Bpm);

  private sealed class MutableLaneNote
  {
    public int Tick;
    public int Lane;
    public bool IsHold;
    public int Duration;
  }

  public static ConversionResult Convert(
    OsuBeatmapSet beatmapSet,
    IReadOnlyList<OsuBeatmap> selectedBeatmaps,
    ConversionOptions options)
  {
    ArgumentNullException.ThrowIfNull(beatmapSet);
    ArgumentNullException.ThrowIfNull(selectedBeatmaps);
    ArgumentNullException.ThrowIfNull(options);

    if (selectedBeatmaps.Count is < 1 or > 4)
      throw new ArgumentException($"Expected 1 to 4 difficulties, got {selectedBeatmaps.Count}.", nameof(selectedBeatmaps));

    foreach (OsuBeatmap map in selectedBeatmaps)
    {
      if (!map.IsFourKeyMania)
        throw new ArgumentException($"Difficulty '{map.Version}' is not 4K osu!mania (Mode={map.Mode}, CS={map.CircleSize}).", nameof(selectedBeatmaps));
    }

    // The selection comes in the order the user typed it, but slots must go from easiest to hardest.
    var ordered = selectedBeatmaps
      .OrderBy(m => m.EstimatedDifficulty)
      .ThenBy(m => m.NoteCount)
      .ThenBy(m => m.Version, StringComparer.OrdinalIgnoreCase)
      .ToList();

    int[] slots = AssignLevelSlots(ordered.Count);
    OsuBeatmap primary = ordered[0];

    string title = NonEmptyOrFallback(primary.PreferredTitle, "Untitled");
    string artist = NonEmptyOrFallback(primary.PreferredArtist, "Unknown");
    string rawSongId = !string.IsNullOrWhiteSpace(options.SongIdOverride)
      ? options.SongIdOverride.Trim()
      : beatmapSet.BeatmapSetId > 0
        ? $"osu_{beatmapSet.BeatmapSetId}"
        : $"osu_{SanitizeIdentifier($"{artist}_{title}")}";
    string songId = SanitizeIdentifier(rawSongId);

    string baseFolderName = beatmapSet.BeatmapSetId > 0
      ? $"{beatmapSet.BeatmapSetId}_{artist}_{title}"
      : $"{artist}_{title}";
    string folderName = SanitizePathSegment(baseFolderName, songId);

    var warnings = new List<string>();
    var levelRefs = new List<YunYunLevelRef>(ordered.Count);
    var levelJsons = new List<(string FileName, YunYunLevelJson Data)>(ordered.Count);
    var levelSummaries = new List<ConvertedLevelSummary>(ordered.Count);

    Directory.CreateDirectory(options.OutputDirectory);
    // Built in temp first, so a failed conversion never leaves a broken or deleted song in the output folder.
    string workDir = Path.Combine(Path.GetTempPath(), "YunYunConverter_" + Guid.NewGuid().ToString("N"));
    string tempZipPath = workDir + ".zip";
    Directory.CreateDirectory(workDir);

    try
    {
      const string audioOutputName = "music.ogg";
      double addedLeadSilenceSec = ExtractAndConvertAudio(
        beatmapSet,
        primary.AudioFilename,
        Path.Combine(workDir, audioOutputName));

      bool isMp3Audio = string.Equals(
        Path.GetExtension(primary.AudioFilename),
        ".mp3",
        StringComparison.OrdinalIgnoreCase);
      double outputOffsetCompensationSec = GameViewOffsetSec
        + (isMp3Audio ? Mp3DecoderOffsetSec : 0.0)
        + addedLeadSilenceSec;

      for (int i = 0; i < ordered.Count; i++)
      {
        OsuBeatmap map = ordered[i];
        int slot = slots[i];
        if (!string.Equals(map.AudioFilename, primary.AudioFilename, StringComparison.OrdinalIgnoreCase))
        {
          warnings.Add($"Difficulty '{map.Version}' references different audio '{map.AudioFilename}'; using '{primary.AudioFilename}'.");
        }

        string levelFileName = $"{songId}_lv{slot}.json";
        YunYunLevelJson levelJson = ConvertBeatmap(map, songId, slot, outputOffsetCompensationSec, warnings);
        levelRefs.Add(new YunYunLevelRef
        {
          Editor = NonEmptyOrFallback(map.Creator, "Unknown"),
          Difficulty = map.EstimatedDifficulty,
          Path = levelFileName
        });
        levelJsons.Add((levelFileName, levelJson));
        levelSummaries.Add(new ConvertedLevelSummary(
          slot,
          map.EstimatedDifficulty,
          map.Version,
          levelFileName,
          levelJson.SingleNotes.Count,
          levelJson.HoldNotes.Count));
      }

      string iconOutputName = ExtractOptionalIcon(beatmapSet, primary.BackgroundFilename, workDir, warnings);

      double basePreviewTimeSec = ordered.Select(m => m.PreviewTimeSec).FirstOrDefault(t => t > 0.0);
      double previewTimeSec = basePreviewTimeSec > 0.0
        ? Math.Round(basePreviewTimeSec + addedLeadSilenceSec, 3)
        : 0.0;

      var songJson = new YunYunSongJson
      {
        ID = songId,
        Audio = audioOutputName,
        Icon = iconOutputName,
        Title = title,
        Artist = artist,
        ListArtist = artist,
        Lyricist = "Unknown",
        Composer = artist,
        Arranger = "Unknown",
        PreviewTime = previewTimeSec,
        Levels = levelRefs
      };

      ValidateSongAndLevels(songJson, levelJsons);

      WriteUtf8Json(Path.Combine(workDir, "song.json"), songJson);
      foreach ((string fileName, YunYunLevelJson levelData) in levelJsons)
        WriteUtf8Json(Path.Combine(workDir, fileName), levelData);

      string finalOutputPath;
      if (options.OutputZip)
      {
        finalOutputPath = Path.Combine(options.OutputDirectory, folderName + ".zip");
        ZipFile.CreateFromDirectory(workDir, tempZipPath, CompressionLevel.Optimal, includeBaseDirectory: false);
        File.Move(tempZipPath, finalOutputPath, overwrite: true);
      }
      else
      {
        // Copied rather than moved, since temp is often on a different drive than the Songs folder.
        finalOutputPath = Path.Combine(options.OutputDirectory, folderName);
        if (Directory.Exists(finalOutputPath))
          Directory.Delete(finalOutputPath, recursive: true);
        Directory.CreateDirectory(finalOutputPath);
        foreach (string file in Directory.EnumerateFiles(workDir))
          File.Copy(file, Path.Combine(finalOutputPath, Path.GetFileName(file)));
      }

      return new ConversionResult
      {
        OutputPath = Path.GetFullPath(finalOutputPath),
        SongId = songId,
        Levels = levelSummaries,
        Warnings = warnings
      };
    }
    finally
    {
      if (Directory.Exists(workDir))
        Directory.Delete(workDir, recursive: true);
      File.Delete(tempZipPath);
    }
  }

  public static int[] AssignLevelSlots(int count) => count switch
  {
    1 => [1],
    2 => [1, 3],
    3 => [1, 3, 4],
    4 => [1, 3, 4, 5],
    _ => throw new ArgumentOutOfRangeException(nameof(count), count, "Difficulty count must be 1..4.")
  };

  private static YunYunLevelJson ConvertBeatmap(
    OsuBeatmap map,
    string songId,
    int levelSlot,
    double outputOffsetCompensationSec,
    List<string> warnings)
  {
    List<OsuTimingPoint> redPoints = ExtractRedTimingPoints(map.TimingPoints);
    OsuTimingPoint firstRed = redPoints[0];

    double initBpm = ClampBpm(60000.0 / firstRed.BeatLengthMs, map.Version, warnings);
    double initBeatMs = 60000.0 / initBpm;
    double scoreOffsetMs = firstRed.TimeMs;

    if (map.HitObjects.Count > 0)
    {
      double minNoteMs = map.HitObjects.Min(h => h.TimeMs);
      if (minNoteMs < firstRed.TimeMs)
      {
        double beatsEarlier = Math.Ceiling((firstRed.TimeMs - minNoteMs) / initBeatMs);
        scoreOffsetMs = firstRed.TimeMs - beatsEarlier * initBeatMs;
      }
    }

    double scoreOffsetSec = scoreOffsetMs / 1000.0;
    var segments = new List<TempoSegment>
    {
      new(0, 0.0, BpmToSecondsPerTick(initBpm), initBpm)
    };
    var bpmEvents = new List<YunYunBpmEvent>();
    var timeSigEvents = new List<YunYunTimeSignatureEvent>();

    int currentMeter = firstRed.Meter > 0 ? firstRed.Meter : 4;
    var initTimeSig = new YunYunTimeSignatureEvent
    {
      Tick = 0,
      Numerator = currentMeter,
      Denominator = 4
    };

    for (int i = 1; i < redPoints.Count; i++)
    {
      OsuTimingPoint tp = redPoints[i];
      double tpSec = tp.TimeMs / 1000.0;
      int tick = SecondsToTick(tpSec, segments, scoreOffsetSec);
      if (tick <= segments[^1].Tick)
        continue;

      double bpm = ClampBpm(60000.0 / tp.BeatLengthMs, map.Version, warnings);
      TempoSegment prev = segments[^1];
      if (Math.Abs(bpm - prev.Bpm) > 1e-4)
      {
        double cumSec = prev.Sec + (tick - prev.Tick) * prev.SecondsPerTick;
        segments.Add(new TempoSegment(tick, cumSec, BpmToSecondsPerTick(bpm), bpm));
        bpmEvents.Add(new YunYunBpmEvent { Tick = tick, Bpm = Math.Round(bpm, 4) });
      }

      if (tp.Meter > 0 && tp.Meter != currentMeter)
      {
        currentMeter = tp.Meter;
        if (timeSigEvents.Count == 0 || timeSigEvents[^1].Tick < tick)
        {
          timeSigEvents.Add(new YunYunTimeSignatureEvent
          {
            Tick = tick,
            Numerator = currentMeter,
            Denominator = 4
          });
        }
      }
    }

    var notesByLane = new List<MutableLaneNote>[4];
    for (int col = 0; col < 4; col++)
      notesByLane[col] = [];

    int downgradedHolds = 0;
    foreach (OsuHitObject obj in map.HitObjects)
    {
      // osu!mania stores the column as an x position across 512 pixels.
      int col = Math.Clamp((int)Math.Floor(obj.X * 4.0 / 512.0), 0, 3);
      int lane = col + 2;
      int startTick = Math.Max(0, SecondsToTick(obj.TimeMs / 1000.0, segments, scoreOffsetSec));

      bool isHold = obj.IsHold;
      int duration = 0;
      if (isHold)
      {
        int endTick = SecondsToTick(obj.EndTimeMs / 1000.0, segments, scoreOffsetSec);
        duration = endTick - startTick;
        if (duration <= 0)
        {
          isHold = false;
          duration = 0;
          downgradedHolds++;
        }
      }

      notesByLane[col].Add(new MutableLaneNote
      {
        Tick = startTick,
        Lane = lane,
        IsHold = isHold,
        Duration = duration
      });
    }

    int droppedStacked = 0;
    int trimmedHolds = 0;
    var singleNotes = new List<YunYunSingleNote>();
    var holdNotes = new List<YunYunHoldNote>();

    for (int col = 0; col < 4; col++)
    {
      List<MutableLaneNote> laneNotes = notesByLane[col];
      laneNotes.Sort((a, b) =>
      {
        int tickCmp = a.Tick.CompareTo(b.Tick);
        if (tickCmp != 0) return tickCmp;
        return a.IsHold.CompareTo(b.IsHold);
      });

      var kept = new List<MutableLaneNote>(laneNotes.Count);
      foreach (MutableLaneNote note in laneNotes)
      {
        if (kept.Count > 0 && kept[^1].Tick == note.Tick)
        {
          droppedStacked++;
          continue;
        }

        if (kept.Count > 0 && kept[^1].IsHold)
        {
          MutableLaneNote prev = kept[^1];
          if (prev.Tick + prev.Duration >= note.Tick)
          {
            int trimmedDuration = note.Tick - prev.Tick - 1;
            trimmedHolds++;
            if (trimmedDuration > 0)
            {
              prev.Duration = trimmedDuration;
            }
            else
            {
              prev.IsHold = false;
              prev.Duration = 0;
            }
          }
        }

        kept.Add(note);
      }

      foreach (MutableLaneNote note in kept)
      {
        if (note.IsHold && note.Duration > 0)
        {
          holdNotes.Add(new YunYunHoldNote
          {
            Tick = note.Tick,
            Lane = note.Lane,
            Duration = note.Duration
          });
        }
        else
        {
          singleNotes.Add(new YunYunSingleNote
          {
            Tick = note.Tick,
            Lane = note.Lane
          });
        }
      }
    }

    singleNotes.Sort((a, b) => a.Tick != b.Tick ? a.Tick.CompareTo(b.Tick) : a.Lane.CompareTo(b.Lane));
    holdNotes.Sort((a, b) => a.Tick != b.Tick ? a.Tick.CompareTo(b.Tick) : a.Lane.CompareTo(b.Lane));

    if (droppedStacked > 0)
      warnings.Add($"[{map.Version}] Dropped {droppedStacked} overlapping note(s) on the same tick/lane.");
    if (trimmedHolds > 0)
      warnings.Add($"[{map.Version}] Trimmed {trimmedHolds} hold tail(s) to prevent overlap with following notes.");
    if (downgradedHolds > 0)
      warnings.Add($"[{map.Version}] Converted {downgradedHolds} ultra-short hold(s) to tap notes.");

    return new YunYunLevelJson
    {
      MusicInfoName = songId,
      Level = levelSlot,
      MusicPath = "music",
      ScoreOffset = Math.Round(scoreOffsetSec + outputOffsetCompensationSec, 6),
      InitBpm = new YunYunBpmEvent { Tick = 0, Bpm = Math.Round(initBpm, 4) },
      InitTimeSignature = initTimeSig,
      BpmChangeEvents = bpmEvents,
      TimeSignature = timeSigEvents,
      SingleNotes = singleNotes,
      HoldNotes = holdNotes
    };
  }

  private static List<OsuTimingPoint> ExtractRedTimingPoints(IReadOnlyList<OsuTimingPoint> points)
  {
    var sorted = points
      .Where(tp => tp.IsUninherited && tp.BeatLengthMs > 0)
      .OrderBy(tp => tp.TimeMs)
      .ToList();

    if (sorted.Count == 0)
      return [new OsuTimingPoint(0.0, 500.0, 4, true)];

    var deduped = new List<OsuTimingPoint>(sorted.Count);
    foreach (OsuTimingPoint tp in sorted)
    {
      if (deduped.Count > 0 && Math.Abs(deduped[^1].TimeMs - tp.TimeMs) < 0.001)
        deduped[^1] = tp;
      else
        deduped.Add(tp);
    }

    return deduped;
  }

  private static double ClampBpm(double bpm, string version, List<string> warnings)
  {
    if (bpm > MaxBpm)
    {
      warnings.Add($"[{version}] Clamped BPM {bpm:0.##} down to YunYun maximum {MaxBpm:0}.");
      return MaxBpm;
    }
    if (bpm < MinBpm)
    {
      warnings.Add($"[{version}] Clamped BPM {bpm:0.##} up to {MinBpm:0}.");
      return MinBpm;
    }
    return bpm;
  }

  private static double BpmToSecondsPerTick(double bpm) => 60.0 / (bpm * Tpqn);

  private static int SecondsToTick(double sec, List<TempoSegment> segments, double scoreOffsetSec)
  {
    double local = sec - scoreOffsetSec;
    int lo = 0;
    int hi = segments.Count - 1;
    while (lo < hi)
    {
      int mid = (lo + hi + 1) >> 1;
      if (segments[mid].Sec <= local)
        lo = mid;
      else
        hi = mid - 1;
    }

    TempoSegment seg = segments[lo];
    return seg.Tick + (int)Math.Round((local - seg.Sec) / seg.SecondsPerTick);
  }

  private static double ExtractAndConvertAudio(
    OsuBeatmapSet beatmapSet,
    string audioFilename,
    string outputOggPath)
  {
    if (string.IsNullOrWhiteSpace(audioFilename))
      throw new FileNotFoundException("Beatmap does not specify an AudioFilename.");

    if (!TryOpenAsset(beatmapSet, audioFilename, out Stream? stream, out string matchedName))
      throw new FileNotFoundException($"Audio file '{audioFilename}' not found inside beatmapset.");

    using (stream)
    {
      string ext = Path.GetExtension(matchedName);
      return AudioConverter.ConvertToOgg(stream!, ext, outputOggPath);
    }
  }

  private static string ExtractOptionalIcon(
    OsuBeatmapSet beatmapSet,
    string backgroundFilename,
    string workDir,
    List<string> warnings)
  {
    if (string.IsNullOrWhiteSpace(backgroundFilename))
      return "";

    if (!TryOpenAsset(beatmapSet, backgroundFilename, out Stream? stream, out string matchedName))
    {
      warnings.Add($"Background image '{backgroundFilename}' was not found; skipping song icon.");
      return "";
    }

    using (stream)
    {
      return WriteCroppedIcon(stream!, Path.GetExtension(matchedName), backgroundFilename, workDir, warnings);
    }
  }

  // Re-encodes an image as a 900x400 icon and returns its filename, or "" if it can't be used.
  private static string WriteCroppedIcon(
    Stream image,
    string extension,
    string imageName,
    string workDir,
    List<string> warnings)
  {
    string ext = extension.ToLowerInvariant();
    if (ext is not (".png" or ".jpg" or ".jpeg"))
    {
      warnings.Add($"Background image '{imageName}' is not a PNG or JPEG; skipping song icon.");
      return "";
    }

    bool isPng = ext == ".png";
    string iconFileName = isPng ? "icon.png" : "icon.jpg";
    string outputPath = Path.Combine(workDir, iconFileName);

    using var ms = new MemoryStream();
    image.CopyTo(ms);
    ms.Position = 0;

    // Dimensions are read from the header first, because decoding allocates for every pixel.
    using (var data = SKData.CreateCopy(ms.ToArray()))
    using (SKCodec? codec = SKCodec.Create(data))
    {
      if (codec is not null && (long)codec.Info.Width * codec.Info.Height > MaxCoverPixels)
      {
        warnings.Add($"Background image '{imageName}' is too large; skipping song icon.");
        return "";
      }
    }

    using SKBitmap? source = SKBitmap.Decode(ms);
    if (source is null || source.Width <= 0 || source.Height <= 0)
    {
      warnings.Add($"Background image '{imageName}' could not be decoded for 900x400 cropping; skipping song icon.");
      return "";
    }

    double targetAspect = (double)CoverWidth / CoverHeight;
    double sourceAspect = (double)source.Width / source.Height;
    SKRect srcRect;
    if (sourceAspect > targetAspect)
    {
      float cropW = (float)(source.Height * targetAspect);
      float x = (source.Width - cropW) / 2f;
      srcRect = new SKRect(x, 0, x + cropW, source.Height);
    }
    else
    {
      float cropH = (float)(source.Width / targetAspect);
      float y = (source.Height - cropH) / 2f;
      srcRect = new SKRect(0, y, source.Width, y + cropH);
    }

    var dstInfo = new SKImageInfo(CoverWidth, CoverHeight, SKColorType.Rgba8888, SKAlphaType.Premul);
    using var surface = SKSurface.Create(dstInfo);
    if (surface is null)
    {
      warnings.Add("Could not allocate Skia surface for cover cropping; skipping song icon.");
      return "";
    }

    using (SKImage srcImage = SKImage.FromBitmap(source))
    {
      surface.Canvas.Clear(SKColors.Transparent);
      var dstRect = new SKRect(0, 0, CoverWidth, CoverHeight);
      var sampling = new SKSamplingOptions(SKCubicResampler.CatmullRom);
      surface.Canvas.DrawImage(srcImage, srcRect, dstRect, sampling);
    }

    using SKImage snapshot = surface.Snapshot();
    using SKData encoded = isPng
      ? snapshot.Encode(SKEncodedImageFormat.Png, 100)
      : snapshot.Encode(SKEncodedImageFormat.Jpeg, 92);

    using FileStream outFs = File.Create(outputPath);
    encoded.SaveTo(outFs);
    return iconFileName;
  }

  // Matches the full path first, then just the file name, as osu! beatmaps aren't consistent about folders.
  public static bool TryOpenAsset(
    OsuBeatmapSet beatmapSet,
    string targetFilename,
    out Stream? stream,
    out string matchedName)
  {
    string normalizedTarget = NormalizeAssetPath(targetFilename);
    string targetBase = Path.GetFileName(normalizedTarget);

    if (beatmapSet.IsZipArchive)
    {
      using ZipArchive archive = ZipFile.OpenRead(beatmapSet.SourcePath);
      ZipArchiveEntry? match = archive.Entries.FirstOrDefault(e =>
        string.Equals(NormalizeAssetPath(e.FullName), normalizedTarget, StringComparison.OrdinalIgnoreCase));
      match ??= archive.Entries.FirstOrDefault(e =>
        string.Equals(Path.GetFileName(NormalizeAssetPath(e.FullName)), targetBase, StringComparison.OrdinalIgnoreCase));

      if (match is null)
      {
        stream = null;
        matchedName = "";
        return false;
      }

      matchedName = match.FullName;
      stream = ArchiveLimits.ReadEntry(match, MaxAssetBytes);
      return true;
    }

    // The filename comes from the .osu file, so it must not point outside the beatmap folder.
    string direct = Path.GetFullPath(Path.Combine(beatmapSet.SourcePath, targetFilename));
    string directRelative = Path.GetRelativePath(beatmapSet.SourcePath, direct);
    bool isInsideSet = !Path.IsPathRooted(directRelative)
      && directRelative != ".."
      && !directRelative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    if (isInsideSet && File.Exists(direct))
    {
      matchedName = direct;
      stream = File.OpenRead(direct);
      return true;
    }

    string? found = Directory.EnumerateFiles(beatmapSet.SourcePath, "*", SearchOption.AllDirectories)
      .FirstOrDefault(f =>
      {
        string rel = NormalizeAssetPath(Path.GetRelativePath(beatmapSet.SourcePath, f));
        return string.Equals(rel, normalizedTarget, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(Path.GetFileName(rel), targetBase, StringComparison.OrdinalIgnoreCase);
      });

    if (found is null)
    {
      stream = null;
      matchedName = "";
      return false;
    }

    matchedName = found;
    stream = File.OpenRead(found);
    return true;
  }

  private static void ValidateSongAndLevels(
    YunYunSongJson song,
    IReadOnlyList<(string FileName, YunYunLevelJson Data)> levels)
  {
    if (string.IsNullOrWhiteSpace(song.ID) ||
        string.IsNullOrWhiteSpace(song.Audio) ||
        song.Icon is null ||
        string.IsNullOrWhiteSpace(song.Title) ||
        string.IsNullOrWhiteSpace(song.Artist) ||
        string.IsNullOrWhiteSpace(song.ListArtist) ||
        string.IsNullOrWhiteSpace(song.Lyricist) ||
        string.IsNullOrWhiteSpace(song.Composer) ||
        string.IsNullOrWhiteSpace(song.Arranger) ||
        song.Levels.Count == 0)
    {
      throw new InvalidOperationException("Generated song.json failed required non-null field validation.");
    }

    var usedSlots = new HashSet<int>();
    foreach ((string fileName, YunYunLevelJson level) in levels)
    {
      if (!SupportedLevelSlots.Contains(level.Level))
        throw new InvalidOperationException($"{fileName}: unsupported YunYun slot {level.Level}.");
      if (!usedSlots.Add(level.Level))
        throw new InvalidOperationException($"{fileName}: duplicate YunYun slot {level.Level}.");
      if (level.MusicInfoName != song.ID)
        throw new InvalidOperationException($"{fileName}: MusicInfoName mismatch.");
      if (level.MusicPath != "music")
        throw new InvalidOperationException($"{fileName}: MusicPath must be 'music'.");

      var occupied = new HashSet<(int Tick, int Lane)>();
      foreach (YunYunSingleNote n in level.SingleNotes)
      {
        if (n.Lane is < 2 or > 5 || n.Tick < 0)
          throw new InvalidOperationException($"{fileName}: invalid SingleNote at tick {n.Tick}, lane {n.Lane}.");
        if (!occupied.Add((n.Tick, n.Lane)))
          throw new InvalidOperationException($"{fileName}: stacked note at tick {n.Tick}, lane {n.Lane}.");
      }

      foreach (YunYunHoldNote h in level.HoldNotes)
      {
        if (h.Lane is < 2 or > 5 || h.Tick < 0 || h.Duration <= 0)
          throw new InvalidOperationException($"{fileName}: invalid HoldNote at tick {h.Tick}, lane {h.Lane}, duration {h.Duration}.");
        if (!occupied.Add((h.Tick, h.Lane)))
          throw new InvalidOperationException($"{fileName}: stacked hold at tick {h.Tick}, lane {h.Lane}.");
      }
    }
  }

  private static void WriteUtf8Json<T>(string path, T value)
  {
    string json = JsonSerializer.Serialize(value, JsonOptions) + "\n";
    File.WriteAllText(path, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
  }

  private static string NormalizeAssetPath(string path) => path.Replace('\\', '/').TrimStart('/');

  private static string NonEmptyOrFallback(string? value, string fallback) =>
    string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();

  public static string SanitizeIdentifier(string raw)
  {
    var sb = new StringBuilder(raw.Length);
    foreach (char ch in raw)
    {
      if (char.IsLetterOrDigit(ch) || ch == '_' || ch == '-')
        sb.Append(ch);
      else if (char.IsWhiteSpace(ch))
        sb.Append('_');
    }

    string cleaned = sb.ToString().Trim('_');
    return cleaned.Length > 0 ? cleaned : "osu_custom";
  }

  public static string SanitizePathSegment(string raw, string fallback)
  {
    char[] invalid = Path.GetInvalidFileNameChars();
    var sb = new StringBuilder(raw.Length);
    foreach (char ch in raw)
      sb.Append(Array.IndexOf(invalid, ch) >= 0 ? '_' : ch);

    string cleaned = sb.ToString().Trim().TrimEnd('.');
    if (cleaned.Length > 80)
      cleaned = cleaned[..80].TrimEnd().TrimEnd('.');
    return cleaned.Length > 0 ? cleaned : fallback;
  }
}
