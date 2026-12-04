using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using YunYunConverter.Core;

Console.OutputEncoding = Encoding.UTF8;
Console.InputEncoding = Encoding.UTF8;

return await RunAsync(args);

static async Task<int> RunAsync(string[] args)
{
  if (args.Length > 0 && args[0] == "--set-path")
    return SetSongsPath(args);

  if (!TryParseArgs(args, out CliOptions? opts, out string? parseError))
  {
    if (!string.IsNullOrEmpty(parseError))
      Console.Error.WriteLine($"Error: {parseError}\n");
    PrintUsage();
    return string.IsNullOrEmpty(parseError) ? 0 : 1;
  }

  string? tempDownloadDir = null;
  try
  {
    ParsedBeatmapSource source = BeatmapDownloader.ParseBeatmapSource(opts.Input);
    string beatmapPath = source.RawInput;

    if (source.Kind != BeatmapSourceKind.LocalPath)
    {
      tempDownloadDir = Path.Combine(Path.GetTempPath(), "YunYunCli_" + Guid.NewGuid().ToString("N"));
      var progress = new ConsoleProgress();
      beatmapPath = await BeatmapDownloader.DownloadBeatmapSetAsync(opts.Input, tempDownloadDir, progress);
    }

    OsuBeatmapSet beatmapSet = OsuParser.LoadBeatmapSet(beatmapPath);
    if (beatmapSet.FourKeyBeatmaps.Count == 0)
    {
      Console.Error.WriteLine("No 4K osu!mania difficulties found in this beatmapset.");
      if (beatmapSet.SkippedModeCounts.Count > 0)
      {
        string summary = string.Join(", ", beatmapSet.SkippedModeCounts.Select(kv => $"{kv.Key}: {kv.Value}"));
        Console.Error.WriteLine($"Found instead -> {summary}");
      }
      return 1;
    }

    OsuBeatmap first = beatmapSet.FourKeyBeatmaps[0];
    Console.WriteLine($"\nSong: {first.PreferredArtist} - {first.PreferredTitle}");
    Console.WriteLine($"Found {beatmapSet.FourKeyBeatmaps.Count} 4K osu!mania difficulty(ies):");
    for (int i = 0; i < beatmapSet.FourKeyBeatmaps.Count; i++)
    {
      OsuBeatmap map = beatmapSet.FourKeyBeatmaps[i];
      Console.WriteLine(
        $"  [{i + 1}] {map.Version} | Notes: {map.NoteCount} (Holds: {map.HoldCount}) | Est. Diff: {map.EstimatedDifficulty} | Mapper: {map.Creator}");
    }

    IReadOnlyList<OsuBeatmap> selected;
    if (!string.IsNullOrWhiteSpace(opts.DiffsSpec))
    {
      if (!TryParseSelection(opts.DiffsSpec, beatmapSet.FourKeyBeatmaps, out selected, out string? selErr))
      {
        Console.Error.WriteLine($"Error in --diffs: {selErr}");
        return 1;
      }
    }
    else if (beatmapSet.FourKeyBeatmaps.Count <= 4)
    {
      selected = beatmapSet.FourKeyBeatmaps;
    }
    else
    {
      selected = PromptDifficultySelection(beatmapSet.FourKeyBeatmaps);
      if (selected.Count == 0)
        return 1;
    }

    Console.WriteLine($"\nConverting {selected.Count} difficulty(ies) to {(opts.OutputZip ? ".zip" : "folder")}...");
    var conversionOptions = new ConversionOptions
    {
      OutputDirectory = opts.OutputDir,
      OutputZip = opts.OutputZip,
      SongIdOverride = opts.SongId
    };

    ConversionResult result = YunYunConverter.Core.YunYunConverter.Convert(beatmapSet, selected, conversionOptions);

    Console.WriteLine($"\nDone! Output: {result.OutputPath}");
    Console.WriteLine($"Song ID: {result.SongId}");
    foreach (ConvertedLevelSummary lvl in result.Levels)
    {
      Console.WriteLine(
        $"  LV{lvl.LevelSlot} (Diff {lvl.Difficulty}) [{lvl.VersionName}] -> {lvl.FileName} ({lvl.SingleNoteCount} tap, {lvl.HoldNoteCount} hold)");
    }

    if (result.Warnings.Count > 0)
    {
      Console.WriteLine("\nWarnings:");
      foreach (string warning in result.Warnings)
        Console.WriteLine($"  - {warning}");
    }

    return 0;
  }
  catch (Exception ex)
  {
    Console.Error.WriteLine($"Error: {ex.Message}");
    return 1;
  }
  finally
  {
    if (tempDownloadDir is not null && Directory.Exists(tempDownloadDir))
    {
      try { Directory.Delete(tempDownloadDir, recursive: true); } catch { }
    }
  }
}

static IReadOnlyList<OsuBeatmap> PromptDifficultySelection(IReadOnlyList<OsuBeatmap> maps)
{
  Console.WriteLine("\nYunYun supports up to 4 difficulties per song (slots 1, 3, 4, 5).");
  while (true)
  {
    Console.Write($"Select 1 to 4 numbers (e.g. 1,2,3,4) [1-{maps.Count}]: ");
    string? line = Console.ReadLine();
    if (line is null)
    {
      Console.Error.WriteLine("No selection provided on standard input. Pass --diffs <indices> when running non-interactively.");
      return [];
    }

    if (TryParseSelection(line, maps, out IReadOnlyList<OsuBeatmap> selected, out string? error))
      return selected;

    Console.WriteLine($"Invalid selection: {error}");
  }
}

static bool TryParseSelection(
  string raw,
  IReadOnlyList<OsuBeatmap> maps,
  out IReadOnlyList<OsuBeatmap> selected,
  out string? error)
{
  selected = [];
  error = null;

  string[] tokens = raw.Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
  if (tokens.Length is < 1 or > 4)
  {
    error = "Please choose between 1 and 4 difficulty numbers.";
    return false;
  }

  var chosenIndices = new HashSet<int>();
  var result = new List<OsuBeatmap>(tokens.Length);
  foreach (string token in tokens)
  {
    if (!int.TryParse(token, out int oneBased) || oneBased < 1 || oneBased > maps.Count)
    {
      error = $"'{token}' is not a valid number between 1 and {maps.Count}.";
      return false;
    }

    if (!chosenIndices.Add(oneBased))
    {
      error = $"Difficulty #{oneBased} was listed more than once.";
      return false;
    }

    result.Add(maps[oneBased - 1]);
  }

  selected = result;
  return true;
}

static bool TryParseArgs(string[] args, out CliOptions options, out string? error)
{
  string defaultOutput = ResolveDefaultOutput().Path;
  options = new CliOptions("", defaultOutput, false, null, null);
  error = null;

  string? input = null;
  string outputDir = defaultOutput;
  bool zip = false;
  string? diffs = null;
  string? songId = null;

  for (int i = 0; i < args.Length; i++)
  {
    string arg = args[i];
    switch (arg)
    {
      case "-h":
      case "--help":
        return false;

      case "-o":
      case "--output":
        if (i + 1 >= args.Length) { error = $"Missing value for {arg}."; return false; }
        outputDir = args[++i];
        break;

      case "--zip":
        zip = true;
        break;

      case "-d":
      case "--diffs":
        if (i + 1 >= args.Length) { error = $"Missing value for {arg}."; return false; }
        diffs = args[++i];
        break;

      case "--id":
        if (i + 1 >= args.Length) { error = $"Missing value for {arg}."; return false; }
        songId = args[++i];
        break;

      case "--set-path":
        error = "--set-path must be used on its own.";
        return false;

      default:
        if (arg.StartsWith('-'))
        {
          error = $"Unknown option: {arg}";
          return false;
        }
        if (input is not null)
        {
          error = $"Unexpected extra argument: {arg}";
          return false;
        }
        input = arg;
        break;
    }
  }

  if (string.IsNullOrWhiteSpace(input))
  {
    error = "Missing beatmap input (URL, beatmapset ID, .osz file, or folder).";
    return false;
  }

  options = new CliOptions(input, outputDir, zip, diffs, songId);
  return true;
}

// Saved by --set-path. ApplicationData is %APPDATA% on Windows and ~/.config on Linux.
static string SavedPathFile() =>
  Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "YunYunConverter", "songs-path.txt");

static int SetSongsPath(string[] args)
{
  if (args.Length != 2)
  {
    Console.Error.WriteLine("Usage: yunyunconv --set-path <Songs folder>   or   yunyunconv --set-path auto");
    return 1;
  }

  string savedPathFile = SavedPathFile();
  if (args[1] == "auto")
  {
    File.Delete(savedPathFile);
    (string path, string source) = ResolveDefaultOutput();
    Console.WriteLine($"Using {source} again: {path}");
    return 0;
  }

  string songsDir = Path.GetFullPath(args[1]);
  // Catches typos, since a wrong path would only show up as songs missing in game.
  if (!Directory.Exists(songsDir))
  {
    Console.Error.WriteLine($"Error: '{songsDir}' does not exist.");
    return 1;
  }

  Directory.CreateDirectory(Path.GetDirectoryName(savedPathFile)!);
  File.WriteAllText(savedPathFile, songsDir);
  Console.WriteLine($"Songs folder set to {songsDir}");
  return 0;
}

static (string Path, string Source) ResolveDefaultOutput()
{
  string savedPathFile = SavedPathFile();
  if (File.Exists(savedPathFile) && File.ReadAllText(savedPathFile).Trim() is { Length: > 0 } savedPath)
    return (savedPath, "path set with --set-path");

  return FindSongsDirectory() is string detected
    ? (detected, "auto detected path")
    : (Directory.GetCurrentDirectory(), "current folder, since the game wasn't found");
}

// Looks for the game in every Steam library, since games can be installed on other drives.
static string? FindSongsDirectory()
{
  const int yunyunSteamAppId = 2914150;
  var steamRoots = new List<string>();
  if (OperatingSystem.IsWindows())
  {
    using RegistryKey? steamKey = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
    if (steamKey?.GetValue("SteamPath") is string steamPath)
      steamRoots.Add(steamPath);
  }
  else if (OperatingSystem.IsLinux())
  {
    string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    steamRoots.Add(Path.Combine(home, ".local", "share", "Steam"));
    steamRoots.Add(Path.Combine(home, ".steam", "steam"));
    steamRoots.Add(Path.Combine(home, ".var", "app", "com.valvesoftware.Steam", ".local", "share", "Steam"));
    steamRoots.Add(Path.Combine(home, "snap", "steam", "common", ".local", "share", "Steam"));
  }

  var libraries = new List<string>(steamRoots);
  foreach (string root in steamRoots)
  {
    string libraryFile = Path.Combine(root, "steamapps", "libraryfolders.vdf");
    if (!File.Exists(libraryFile))
      continue;
    libraries.AddRange(Regex
      .Matches(File.ReadAllText(libraryFile), "\"path\"\\s+\"(?<path>[^\"]+)\"")
      .Select(match => match.Groups["path"].Value.Replace(@"\\", @"\")));
  }

  // Steam keeps a manifest in the library the game is installed in, so leftover game folders elsewhere are skipped.
  string? library = libraries.FirstOrDefault(library =>
    File.Exists(Path.Combine(library, "steamapps", $"appmanifest_{yunyunSteamAppId}.acf")));
  return library is null ? null : Path.GetFullPath(Path.Combine(library, "steamapps", "common", "Yunyun_Syndrome", "Songs"));
}

static void PrintUsage()
{
  (string defaultPath, string defaultSource) = ResolveDefaultOutput();
  Console.WriteLine($"""
    YunYunConverter CLI - Convert 4K osu!mania beatmaps into YunYunLoader songs

    Usage:
      yunyunconv <input> [options]
      yunyunconv --set-path <dir>   Always use this Songs folder instead of finding it
      yunyunconv --set-path auto    Go back to finding the Songs folder automatically

    Arguments:
      <input>               osu! URL, beatconnect URL, beatmapset ID, .osz file, or folder

    Options:
      -o, --output <dir>    Output directory
                            Default: {defaultPath}
                            ({defaultSource})
      --zip                 Package output as a .zip instead of an unpacked folder
      -d, --diffs <list>    Comma-separated 1-based difficulty numbers (1..4 items)
      --id <songId>         Override generated song.json ID
      -h, --help            Show this help message
    """);
}

internal sealed record CliOptions(
  string Input,
  string OutputDir,
  bool OutputZip,
  string? DiffsSpec,
  string? SongId
);

// Progress<T> reports on the thread pool, so its messages could print after the error that follows them.
internal sealed class ConsoleProgress : IProgress<string>
{
  public void Report(string value) => Console.WriteLine(value);
}
