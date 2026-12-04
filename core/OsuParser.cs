using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO.Compression;

namespace YunYunConverter.Core;

public static class OsuParser
{
  private static readonly string[] SupportedImageExtensions = [".png", ".jpg", ".jpeg"];
  // Covers every .osu file in a set together, since all of them are parsed into memory.
  private const long MaxBeatmapTextBytes = 50L * 1024 * 1024;

  public static OsuBeatmapSet LoadBeatmapSet(string path)
  {
    if (string.IsNullOrWhiteSpace(path))
      throw new ArgumentException("Beatmap path cannot be empty.", nameof(path));

    bool isZip = File.Exists(path);
    bool isDir = Directory.Exists(path);
    if (!isZip && !isDir)
      throw new FileNotFoundException($"Beatmap path not found: {path}", path);

    var allBeatmaps = new List<OsuBeatmap>();
    if (isZip)
    {
      using ZipArchive archive = ZipFile.OpenRead(path);
      ArchiveLimits.Validate(archive);
      long remainingTextBytes = MaxBeatmapTextBytes;
      foreach (ZipArchiveEntry entry in archive.Entries)
      {
        if (!entry.FullName.EndsWith(".osu", StringComparison.OrdinalIgnoreCase))
          continue;

        using MemoryStream entryStream = ArchiveLimits.ReadEntry(entry, remainingTextBytes);
        remainingTextBytes -= entryStream.Length;
        allBeatmaps.Add(ParseBeatmap(entryStream, entry.FullName));
      }
    }
    else
    {
      foreach (string osuFile in Directory.EnumerateFiles(path, "*.osu", SearchOption.AllDirectories))
      {
        using FileStream fs = File.OpenRead(osuFile);
        string relative = Path.GetRelativePath(path, osuFile);
        allBeatmaps.Add(ParseBeatmap(fs, relative));
      }
    }

    if (allBeatmaps.Count == 0)
      throw new InvalidDataException($"No .osu beatmap files found in: {path}");

    var skippedCounts = new Dictionary<string, int>(StringComparer.Ordinal);
    var fourKey = new List<OsuBeatmap>();

    foreach (OsuBeatmap map in allBeatmaps)
    {
      if (map.IsFourKeyMania)
      {
        fourKey.Add(map);
        continue;
      }

      string label = DescribeMode(map.Mode, map.CircleSize);
      skippedCounts[label] = skippedCounts.GetValueOrDefault(label) + 1;
    }

    fourKey.Sort((a, b) =>
    {
      int diffCmp = a.EstimatedDifficulty.CompareTo(b.EstimatedDifficulty);
      if (diffCmp != 0) return diffCmp;
      int noteCmp = a.NoteCount.CompareTo(b.NoteCount);
      if (noteCmp != 0) return noteCmp;
      return string.Compare(a.Version, b.Version, StringComparison.OrdinalIgnoreCase);
    });

    int setId = allBeatmaps.Select(m => m.BeatmapSetId).FirstOrDefault(id => id > 0);

    return new OsuBeatmapSet
    {
      SourcePath = Path.GetFullPath(path),
      IsZipArchive = isZip,
      BeatmapSetId = setId,
      AllBeatmaps = allBeatmaps,
      FourKeyBeatmaps = fourKey,
      SkippedModeCounts = skippedCounts
    };
  }

  public static OsuBeatmap ParseBeatmap(Stream stream, string sourceEntryName)
  {
    using var reader = new StreamReader(stream, detectEncodingFromByteOrderMarks: true, leaveOpen: true);

    int mode = 0;
    double circleSize = 5.0;
    string title = "";
    string titleUnicode = "";
    string artist = "";
    string artistUnicode = "";
    string creator = "";
    string version = "";
    int beatmapId = 0;
    int beatmapSetId = 0;
    double previewTimeMs = -1.0;
    string audioFilename = "";
    string backgroundFilename = "";
    var timingPoints = new List<OsuTimingPoint>();
    var hitObjects = new List<OsuHitObject>();

    string section = "";
    string? rawLine;
    while ((rawLine = reader.ReadLine()) is not null)
    {
      string line = rawLine.Trim();
      if (line.Length == 0 || line.StartsWith("//", StringComparison.Ordinal))
        continue;

      if (line.StartsWith('[') && line.EndsWith(']'))
      {
        section = line[1..^1];
        continue;
      }

      switch (section)
      {
        case "General":
          if (TrySplitKeyValue(line, out string genKey, out string genVal))
          {
            if (genKey == "AudioFilename") audioFilename = genVal;
            else if (genKey == "Mode" && int.TryParse(genVal, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedMode))
              mode = parsedMode;
            else if (genKey == "PreviewTime" && double.TryParse(genVal, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsedPreviewMs))
              previewTimeMs = parsedPreviewMs;
          }
          break;

        case "Metadata":
          if (TrySplitKeyValue(line, out string metaKey, out string metaVal))
          {
            switch (metaKey)
            {
              case "Title": title = metaVal; break;
              case "TitleUnicode": titleUnicode = metaVal; break;
              case "Artist": artist = metaVal; break;
              case "ArtistUnicode": artistUnicode = metaVal; break;
              case "Creator": creator = metaVal; break;
              case "Version": version = metaVal; break;
              case "BeatmapID":
                int.TryParse(metaVal, NumberStyles.Integer, CultureInfo.InvariantCulture, out beatmapId);
                break;
              case "BeatmapSetID":
                int.TryParse(metaVal, NumberStyles.Integer, CultureInfo.InvariantCulture, out beatmapSetId);
                break;
            }
          }
          break;

        case "Difficulty":
          if (TrySplitKeyValue(line, out string diffKey, out string diffVal) && diffKey == "CircleSize")
            double.TryParse(diffVal, NumberStyles.Float, CultureInfo.InvariantCulture, out circleSize);
          break;

        case "Events":
          if (backgroundFilename.Length == 0 && TryParseBackgroundEvent(line, out string bgFile))
            backgroundFilename = bgFile;
          break;

        case "TimingPoints":
          if (TryParseTimingPoint(line, out OsuTimingPoint? tp))
            timingPoints.Add(tp);
          break;

        case "HitObjects":
          if (TryParseHitObject(line, out OsuHitObject? hit))
            hitObjects.Add(hit);
          break;
      }
    }

    int holdCount = 0;
    double minTime = double.MaxValue;
    double maxTime = double.MinValue;
    foreach (OsuHitObject obj in hitObjects)
    {
      if (obj.IsHold) holdCount++;
      if (obj.TimeMs < minTime) minTime = obj.TimeMs;
      double tail = obj.IsHold ? obj.EndTimeMs : obj.TimeMs;
      if (tail > maxTime) maxTime = tail;
    }

    double durationSec = hitObjects.Count > 0 ? Math.Max(1.0, (maxTime - minTime) / 1000.0) : 0.0;
    double nps = durationSec > 0.0 ? hitObjects.Count / durationSec : 0.0;
    int estimatedDiff = EstimateDifficulty(hitObjects, nps);

    OsuTimingPoint? firstRed = timingPoints.FirstOrDefault(tp => tp.IsUninherited && tp.BeatLengthMs > 0);
    double initialBpm = firstRed is not null ? 60000.0 / firstRed.BeatLengthMs : 120.0;

    return new OsuBeatmap
    {
      SourceEntryName = sourceEntryName,
      Mode = mode,
      CircleSize = circleSize,
      Title = title,
      TitleUnicode = titleUnicode,
      Artist = artist,
      ArtistUnicode = artistUnicode,
      Creator = creator,
      Version = version,
      BeatmapId = beatmapId,
      BeatmapSetId = beatmapSetId,
      AudioFilename = audioFilename,
      BackgroundFilename = backgroundFilename,
      TimingPoints = timingPoints,
      HitObjects = hitObjects,
      HoldCount = holdCount,
      DurationSec = durationSec,
      NotesPerSecond = nps,
      EstimatedDifficulty = estimatedDiff,
      InitialBpm = initialBpm,
      PreviewTimeSec = previewTimeMs > 0.0 ? Math.Round(previewTimeMs / 1000.0, 3) : 0.0
    };
  }

  private static bool TrySplitKeyValue(string line, out string key, out string value)
  {
    int idx = line.IndexOf(':');
    if (idx <= 0)
    {
      key = "";
      value = "";
      return false;
    }

    key = line[..idx].Trim();
    value = line[(idx + 1)..].Trim();
    return true;
  }

  private static bool TryParseBackgroundEvent(string line, out string filename)
  {
    filename = "";
    string[] parts = line.Split(',');
    if (parts.Length < 3)
      return false;

    string eventType = parts[0].Trim();
    if (eventType != "0" && !eventType.Equals("Background", StringComparison.OrdinalIgnoreCase))
      return false;

    string rawName = parts[2].Trim().Trim('"');
    if (rawName.Length == 0)
      return false;

    string ext = Path.GetExtension(rawName);
    if (!SupportedImageExtensions.Any(e => e.Equals(ext, StringComparison.OrdinalIgnoreCase)))
      return false;

    filename = rawName;
    return true;
  }

  private static bool TryParseTimingPoint(string line, [NotNullWhen(true)] out OsuTimingPoint? timingPoint)
  {
    timingPoint = null;
    string[] parts = line.Split(',');
    if (parts.Length < 2)
      return false;

    if (!double.TryParse(parts[0].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double timeMs))
      return false;
    if (!double.TryParse(parts[1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double beatLength))
      return false;
    if (!double.IsFinite(timeMs) || !double.IsFinite(beatLength))
      return false;

    int meter = 4;
    if (parts.Length >= 3 && int.TryParse(parts[2].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedMeter) && parsedMeter > 0)
      meter = parsedMeter;

    bool isUninherited = parts.Length >= 7
      ? parts[6].Trim() == "1"
      : beatLength > 0;

    if (isUninherited && beatLength <= 0)
      isUninherited = false;

    timingPoint = new OsuTimingPoint(timeMs, beatLength, meter, isUninherited);
    return true;
  }

  private static bool TryParseHitObject(string line, [NotNullWhen(true)] out OsuHitObject? hitObject)
  {
    hitObject = null;
    string[] parts = line.Split(',');
    if (parts.Length < 5)
      return false;

    if (!double.TryParse(parts[0].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double rawX))
      return false;
    if (!double.TryParse(parts[2].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double timeMs))
      return false;
    if (!int.TryParse(parts[3].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int type))
      return false;

    bool isHold = (type & 128) != 0;
    double endTimeMs = timeMs;
    if (isHold && parts.Length >= 6)
    {
      string endToken = parts[5].Split(':')[0].Trim();
      if (!double.TryParse(endToken, NumberStyles.Float, CultureInfo.InvariantCulture, out endTimeMs) || endTimeMs <= timeMs)
        isHold = false;
    }
    else
    {
      isHold = false;
    }

    hitObject = new OsuHitObject((int)Math.Round(rawX), timeMs, isHold, endTimeMs);
    return true;
  }

  // Calibrated against vanilla Yunyun charts using overall NPS and 90th-percentile 2s window NPS.
  private static int EstimateDifficulty(IReadOnlyList<OsuHitObject> hitObjects, double avgNps)
  {
    int count = hitObjects.Count;
    if (count == 0)
      return 1;

    var noteTimesMs = new double[count];
    for (int i = 0; i < count; i++)
      noteTimesMs[i] = hitObjects[i].TimeMs;
    Array.Sort(noteTimesMs);

    const double windowMs = 2000.0;
    const double windowSec = windowMs / 1000.0;
    var windowNps = new double[count];
    int windowEnd = 0;
    for (int start = 0; start < count; start++)
    {
      if (windowEnd < start)
        windowEnd = start;
      double limitMs = noteTimesMs[start] + windowMs;
      while (windowEnd < count && noteTimesMs[windowEnd] < limitMs)
        windowEnd++;
      windowNps[start] = (windowEnd - start) / windowSec;
    }

    Array.Sort(windowNps);
    double p90WindowNps = windowNps[Math.Min(count - 1, (int)(count * 0.9))];
    return Math.Max(1, (int)Math.Round(-0.15 + 0.80 * avgNps + 0.50 * p90WindowNps));
  }

  private static string DescribeMode(int mode, double circleSize) => mode switch
  {
    0 => "osu!standard",
    1 => "osu!taiko",
    2 => "osu!catch",
    3 => $"{circleSize.ToString("0.##", CultureInfo.InvariantCulture)}K osu!mania",
    _ => $"mode {mode}"
  };
}
