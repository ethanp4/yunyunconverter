using System.IO.Compression;

namespace YunYunConverter.Core;

// Caps on what an archive may unpack to, since a small zip can expand to gigabytes.
public static class ArchiveLimits
{
  private const int MaxEntries = 5000;
  private const long MaxTotalBytes = 500L * 1024 * 1024;

  public static void Validate(ZipArchive archive)
  {
    if (archive.Entries.Count > MaxEntries)
      throw new InvalidDataException("Archive contains too many files.");
    if (archive.Entries.Sum(entry => entry.Length) > MaxTotalBytes)
      throw new InvalidDataException("Archive is too large when unpacked.");
  }

  // The size listed in the zip can be faked, so the limit is applied to the bytes actually unpacked.
  public static MemoryStream ReadEntry(ZipArchiveEntry entry, long maxBytes)
  {
    var contents = new MemoryStream();
    using Stream source = entry.Open();
    byte[] buffer = new byte[81920];
    int read;
    while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
    {
      if (contents.Length + read > maxBytes)
        throw new InvalidDataException($"'{entry.Name}' is larger than {maxBytes / (1024 * 1024)} MB.");
      contents.Write(buffer, 0, read);
    }

    contents.Position = 0;
    return contents;
  }
}
