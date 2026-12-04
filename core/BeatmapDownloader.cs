using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace YunYunConverter.Core;

public enum BeatmapSourceKind
{
  LocalPath,
  BeatmapSetId,
  BeatmapId
}

public sealed record ParsedBeatmapSource(BeatmapSourceKind Kind, string RawInput, int Id);

public static partial class BeatmapDownloader
{
  private static readonly HttpClient Http = CreateHttpClient();
  // Same as the unpacked limit in ArchiveLimits, since an .osz barely compresses.
  private const long MaxDownloadBytes = 500L * 1024 * 1024;

  private static HttpClient CreateHttpClient()
  {
    var client = new HttpClient
    {
      Timeout = TimeSpan.FromMinutes(3)
    };
    client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("YunYunConverter", typeof(BeatmapDownloader).Assembly.GetName().Version?.ToString(3)));
    return client;
  }

  [GeneratedRegex(@"^/(?:beatmapsets|s)/(\d+)", RegexOptions.IgnoreCase)]
  private static partial Regex OsuSetRegex();

  [GeneratedRegex(@"^/(?:beatmaps|b)/(\d+)", RegexOptions.IgnoreCase)]
  private static partial Regex OsuBeatmapRegex();

  [GeneratedRegex(@"^/(?:beatmapset|b)/(\d+)", RegexOptions.IgnoreCase)]
  private static partial Regex BeatconnectSetRegex();

  [GeneratedRegex(@"^/d/(\d+)", RegexOptions.IgnoreCase)]
  private static partial Regex MirrorDownloadRegex();

  public static ParsedBeatmapSource ParseBeatmapSource(string input)
  {
    if (string.IsNullOrWhiteSpace(input))
      throw new ArgumentException("Input cannot be empty.");

    string trimmed = input.Trim();
    if (File.Exists(trimmed) || Directory.Exists(trimmed))
      return new ParsedBeatmapSource(BeatmapSourceKind.LocalPath, trimmed, 0);

    if (int.TryParse(trimmed, out int numericId) && numericId > 0)
      return new ParsedBeatmapSource(BeatmapSourceKind.BeatmapSetId, trimmed, numericId);

    if (Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri) &&
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
    {
      string host = uri.Host.ToLowerInvariant();
      string path = uri.AbsolutePath;

      if (host is "osu.ppy.sh" or "old.ppy.sh")
      {
        Match setMatch = OsuSetRegex().Match(path);
        if (setMatch.Success && int.TryParse(setMatch.Groups[1].Value, out int setId))
          return new ParsedBeatmapSource(BeatmapSourceKind.BeatmapSetId, trimmed, setId);

        Match mapMatch = OsuBeatmapRegex().Match(path);
        if (mapMatch.Success && int.TryParse(mapMatch.Groups[1].Value, out int mapId))
          return new ParsedBeatmapSource(BeatmapSourceKind.BeatmapId, trimmed, mapId);
      }

      if (host is "beatconnect.io" or "www.beatconnect.io")
      {
        Match bcMatch = BeatconnectSetRegex().Match(path);
        if (bcMatch.Success && int.TryParse(bcMatch.Groups[1].Value, out int setId))
          return new ParsedBeatmapSource(BeatmapSourceKind.BeatmapSetId, trimmed, setId);
      }

      if (host is "api.nerinyan.moe" or "nerinyan.moe" or "catboy.best")
      {
        Match mirrorMatch = MirrorDownloadRegex().Match(path);
        if (mirrorMatch.Success && int.TryParse(mirrorMatch.Groups[1].Value, out int setId))
          return new ParsedBeatmapSource(BeatmapSourceKind.BeatmapSetId, trimmed, setId);
      }
    }

    throw new ArgumentException($"Unrecognized beatmap path, URL, or ID: {input}");
  }

  public static async Task<string> DownloadBeatmapSetAsync(
    string urlOrId,
    string destinationDirectory,
    IProgress<string>? progress = null,
    CancellationToken ct = default)
  {
    ParsedBeatmapSource source = ParseBeatmapSource(urlOrId);
    if (source.Kind == BeatmapSourceKind.LocalPath)
      return source.RawInput;

    int setId = source.Kind == BeatmapSourceKind.BeatmapId
      ? await ResolveBeatmapSetIdAsync(source.Id, progress, ct)
      : source.Id;

    Directory.CreateDirectory(destinationDirectory);

    // Without video first. The last one includes video, so it's only used if the others fail.
    string[] mirrorUrls =
    [
      $"https://catboy.best/d/{setId}n",
      $"https://api.nerinyan.moe/d/{setId}?noVideo=1",
      $"https://catboy.best/d/{setId}",
    ];

    void ReportFailure(string url, string reason) =>
      progress?.Report($"{new Uri(url).Host} failed: {reason}");

    foreach (string url in mirrorUrls)
    {
      progress?.Report($"Downloading beatmapset {setId} from {new Uri(url).Host}...");
      try
      {
        using HttpResponseMessage response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
        {
          ReportFailure(url, $"HTTP {(int)response.StatusCode}");
          continue;
        }

        await using Stream stream = await response.Content.ReadAsStreamAsync(ct);
        byte[] magic = new byte[4];
        int magicRead = await ReadExactOrLessAsync(stream, magic, ct);
        if (magicRead < 4 || magic[0] != 0x50 || magic[1] != 0x4B || magic[2] != 0x03 || magic[3] != 0x04)
        {
          ReportFailure(url, "response was not a valid .osz zip archive");
          continue;
        }

        string outPath = Path.Combine(destinationDirectory, $"{setId}.osz");
        await using FileStream fileStream = File.Create(outPath);
        await fileStream.WriteAsync(magic.AsMemory(0, magicRead), ct);
        byte[] buffer = new byte[81920];
        long total = magicRead;
        int read;
        while ((read = await stream.ReadAsync(buffer, ct)) > 0)
        {
          total += read;
          if (total > MaxDownloadBytes)
            throw new InvalidDataException($"Beatmapset is larger than {MaxDownloadBytes / (1024 * 1024)} MB.");
          await fileStream.WriteAsync(buffer.AsMemory(0, read), ct);
        }
        return outPath;
      }
      catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException)
      {
        ReportFailure(url, ex.Message);
      }
    }

    throw new HttpRequestException($"Failed to download beatmapset {setId} from any mirror.");
  }

  private static async Task<int> ResolveBeatmapSetIdAsync(
    int beatmapId,
    IProgress<string>? progress,
    CancellationToken ct)
  {
    progress?.Report($"Resolving beatmap {beatmapId} to its beatmapset...");
    string[] lookupUrls =
    [
      $"https://catboy.best/api/v2/b/{beatmapId}",
      $"https://api.nerinyan.moe/search/beatmap/{beatmapId}"
    ];

    foreach (string url in lookupUrls)
    {
      try
      {
        using HttpResponseMessage response = await Http.GetAsync(url, ct);
        if (!response.IsSuccessStatusCode)
          continue;

        await using Stream jsonStream = await response.Content.ReadAsStreamAsync(ct);
        using JsonDocument doc = await JsonDocument.ParseAsync(jsonStream, cancellationToken: ct);
        if (TryExtractSetId(doc.RootElement, out int setId))
          return setId;
      }
      catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or TaskCanceledException)
      {
        // Try next mirror.
      }
    }

    throw new InvalidOperationException($"Could not resolve osu! beatmap ID {beatmapId} to a beatmapset ID.");
  }

  private static bool TryExtractSetId(JsonElement root, out int setId)
  {
    setId = 0;
    if (root.ValueKind != JsonValueKind.Object)
      return false;

    foreach (string key in new[] { "beatmapset_id", "BeatmapsetID", "set_id" })
    {
      if (root.TryGetProperty(key, out JsonElement prop) && prop.TryGetInt32(out int val) && val > 0)
      {
        setId = val;
        return true;
      }
    }

    return false;
  }

  private static async Task<int> ReadExactOrLessAsync(Stream stream, byte[] buffer, CancellationToken ct)
  {
    int total = 0;
    while (total < buffer.Length)
    {
      int read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), ct);
      if (read == 0)
        break;
      total += read;
    }
    return total;
  }
}
