using System.Buffers.Binary;
using NLayer;
using NVorbis;
using OggVorbisEncoder;

namespace YunYunConverter.Core;

public static class AudioConverter
{
  private const int ChunkFrames = 4096;
  // Vorbis VBR quality from -0.1 to 1.0. 0.5 is roughly 160 kbps.
  private const float OggQuality = 0.5f;
  // Matches vanilla Yunyun songs (~-18 dBFS RMS, ~1.3-1.5s leading silence).
  public const double TargetRmsDbfs = -18.0;
  public const double MaxPeakDbfs = -1.0;
  public const double TargetLeadSilenceSec = 1.5;
  private const float AudibleThreshold = 0.005f;
  // Audio is decoded fully into memory, so its shape is capped.
  private const int MaxDurationSec = 15 * 60;
  private const int MaxChannels = 2;
  private const int MaxSampleRate = 192_000;

  // Decodes input audio, normalizes loudness to TargetRmsDbfs, pads leading silence up to
  // TargetLeadSilenceSec, encodes to Ogg Vorbis, and returns the exact silence duration prepended (seconds).
  public static double ConvertToOgg(
    Stream inputStream,
    string sourceExtension,
    string outputOggPath)
  {
    ArgumentNullException.ThrowIfNull(inputStream);
    if (string.IsNullOrWhiteSpace(outputOggPath))
      throw new ArgumentException("Output path cannot be empty.", nameof(outputOggPath));

    string? dir = Path.GetDirectoryName(outputOggPath);
    if (!string.IsNullOrEmpty(dir))
      Directory.CreateDirectory(dir);

    string ext = sourceExtension.StartsWith('.')
      ? sourceExtension.ToLowerInvariant()
      : "." + sourceExtension.ToLowerInvariant();

    float[] samples;
    int sampleRate;
    int channels;
    try
    {
      (samples, sampleRate, channels) = ext switch
      {
        ".ogg" => DecodeOgg(inputStream),
        ".mp3" => DecodeMp3(inputStream),
        ".wav" => DecodeWav(inputStream),
        _ => throw new NotSupportedException($"Unsupported audio format '{ext}'. Supported formats: .ogg, .mp3, .wav.")
      };
    }
    catch (Exception ex) when (ex is not (InvalidDataException or NotSupportedException or OutOfMemoryException))
    {
      // The decoders throw all sorts of exceptions on damaged files.
      throw new InvalidDataException("The audio file is corrupt or unreadable.", ex);
    }

    (float gain, int padFrames) = AnalyzeForNormalizationAndLeadIn(samples, sampleRate, channels);
    EncodePcmToOggFile(samples, sampleRate, channels, gain, padFrames, outputOggPath);
    return (double)padFrames / sampleRate;
  }

  private static (float[] Samples, int SampleRate, int Channels) DecodeOgg(Stream inputStream)
  {
    Stream seekable = EnsureSeekable(inputStream, out bool ownsStream);
    try
    {
      using var vorbis = new VorbisReader(seekable, closeOnDispose: false);
      if (vorbis.Channels <= 0 || vorbis.SampleRate <= 0)
        throw new InvalidDataException("Invalid Ogg Vorbis audio stream.");

      float[] samples = ReadAllSamples(buf => vorbis.ReadSamples(buf, 0, buf.Length), vorbis.SampleRate, vorbis.Channels);
      return (samples, vorbis.SampleRate, vorbis.Channels);
    }
    finally
    {
      if (ownsStream)
        seekable.Dispose();
    }
  }

  private static (float[] Samples, int SampleRate, int Channels) DecodeMp3(Stream inputStream)
  {
    Stream seekable = EnsureSeekable(inputStream, out bool ownsStream);
    try
    {
      using var mpeg = new MpegFile(seekable);
      if (mpeg.Channels <= 0 || mpeg.SampleRate <= 0)
        throw new InvalidDataException("Invalid MP3 audio stream.");

      float[] samples = ReadAllSamples(buf => mpeg.ReadSamples(buf, 0, buf.Length), mpeg.SampleRate, mpeg.Channels);
      return (samples, mpeg.SampleRate, mpeg.Channels);
    }
    finally
    {
      if (ownsStream)
        seekable.Dispose();
    }
  }

  private static float[] ReadAllSamples(Func<float[], int> readSamples, int sampleRate, int channels)
  {
    if (channels > MaxChannels || sampleRate > MaxSampleRate)
      throw new InvalidDataException($"Audio must have at most {MaxChannels} channels at up to {MaxSampleRate} Hz.");
    long maxSamples = (long)MaxDurationSec * sampleRate * channels;

    var chunks = new List<float[]>();
    int totalSamples = 0;
    int chunkSize = ChunkFrames * channels;

    while (true)
    {
      var buffer = new float[chunkSize];
      int read = readSamples(buffer);
      if (read <= 0)
        break;
      if (read < chunkSize)
        Array.Resize(ref buffer, read);
      chunks.Add(buffer);
      totalSamples += read;
      if (totalSamples > maxSamples)
        throw new InvalidDataException($"Audio is longer than {MaxDurationSec / 60} minutes.");
    }

    var all = new float[totalSamples];
    int offset = 0;
    foreach (float[] chunk in chunks)
    {
      Buffer.BlockCopy(chunk, 0, all, offset * sizeof(float), chunk.Length * sizeof(float));
      offset += chunk.Length;
    }
    return all;
  }

  private static (float Gain, int PadFrames) AnalyzeForNormalizationAndLeadIn(
    float[] samples,
    int sampleRate,
    int channels)
  {
    if (samples.Length == 0 || sampleRate <= 0 || channels <= 0)
      return (1.0f, 0);

    int firstAudibleSample = -1;
    float peak = 0.0f;
    for (int i = 0; i < samples.Length; i++)
    {
      float abs = MathF.Abs(samples[i]);
      if (abs > peak)
        peak = abs;
      if (firstAudibleSample < 0 && abs > AudibleThreshold)
        firstAudibleSample = i;
    }

    int firstAudibleFrame = firstAudibleSample >= 0 ? firstAudibleSample / channels : 0;
    double leadSilenceSec = (double)firstAudibleFrame / sampleRate;
    int padFrames = leadSilenceSec < TargetLeadSilenceSec
      ? (int)Math.Round((TargetLeadSilenceSec - leadSilenceSec) * sampleRate)
      : 0;

    int rmsStart = firstAudibleFrame * channels;
    int rmsCount = samples.Length - rmsStart;
    double sumSq = 0.0;
    for (int i = rmsStart; i < samples.Length; i++)
    {
      double s = samples[i];
      sumSq += s * s;
    }

    double rms = rmsCount > 0 ? Math.Sqrt(sumSq / rmsCount) : 0.0;
    if (rms < 1e-6 || peak < 1e-6f)
      return (1.0f, padFrames);

    double targetRms = Math.Pow(10.0, TargetRmsDbfs / 20.0);
    double maxPeak = Math.Pow(10.0, MaxPeakDbfs / 20.0);
    double gain = targetRms / rms;
    gain = Math.Min(gain, maxPeak / peak);
    gain = Math.Min(gain, 4.0);
    return ((float)gain, padFrames);
  }

  private static Stream EnsureSeekable(Stream source, out bool ownsStream)
  {
    if (source.CanSeek)
    {
      ownsStream = false;
      return source;
    }

    var ms = new MemoryStream();
    source.CopyTo(ms);
    ms.Position = 0;
    ownsStream = true;
    return ms;
  }

  private static (float[] Samples, int SampleRate, int Channels) DecodeWav(Stream inputStream)
  {
    using var reader = new BinaryReader(inputStream, System.Text.Encoding.ASCII, leaveOpen: true);

    if (System.Text.Encoding.ASCII.GetString(reader.ReadBytes(4)) != "RIFF")
      throw new InvalidDataException("Invalid WAV header: missing RIFF.");
    reader.ReadUInt32();
    if (System.Text.Encoding.ASCII.GetString(reader.ReadBytes(4)) != "WAVE")
      throw new InvalidDataException("Invalid WAV header: missing WAVE.");

    ushort audioFormat = 0;
    ushort channels = 0;
    int sampleRate = 0;
    ushort bitsPerSample = 0;
    bool foundFmt = false;
    uint dataBytes = 0;
    bool foundData = false;

    while (reader.BaseStream.Position + 8 <= reader.BaseStream.Length || !reader.BaseStream.CanSeek)
    {
      byte[] chunkIdBytes = reader.ReadBytes(4);
      if (chunkIdBytes.Length < 4)
        break;

      string chunkId = System.Text.Encoding.ASCII.GetString(chunkIdBytes);
      uint chunkSize = reader.ReadUInt32();

      if (chunkId == "fmt ")
      {
        if (chunkSize > 1024)
          throw new InvalidDataException("Invalid WAV fmt chunk.");
        byte[] fmt = reader.ReadBytes((int)chunkSize);
        if (fmt.Length < 16)
          throw new InvalidDataException("Invalid WAV fmt chunk.");

        audioFormat = BinaryPrimitives.ReadUInt16LittleEndian(fmt.AsSpan(0, 2));
        channels = BinaryPrimitives.ReadUInt16LittleEndian(fmt.AsSpan(2, 2));
        sampleRate = BinaryPrimitives.ReadInt32LittleEndian(fmt.AsSpan(4, 4));
        bitsPerSample = BinaryPrimitives.ReadUInt16LittleEndian(fmt.AsSpan(14, 2));

        // For WAVE_FORMAT_EXTENSIBLE (0xFFFE) the real format code is the first 2 bytes of the subformat GUID at byte 24.
        if (audioFormat == 0xFFFE && fmt.Length >= 26)
          audioFormat = BinaryPrimitives.ReadUInt16LittleEndian(fmt.AsSpan(24, 2));

        if ((chunkSize & 1) == 1)
          reader.ReadByte();

        foundFmt = true;
      }
      else if (chunkId == "data")
      {
        dataBytes = chunkSize;
        foundData = true;
        break;
      }
      else
      {
        long skip = chunkSize + (chunkSize & 1);
        if (reader.BaseStream.CanSeek)
          reader.BaseStream.Seek(skip, SeekOrigin.Current);
        else
          SkipBytes(reader.BaseStream, skip);
      }
    }

    if (!foundFmt || !foundData || channels == 0 || sampleRate <= 0)
      throw new InvalidDataException("WAV file missing fmt or data chunk.");

    int bytesPerSample = bitsPerSample / 8;
    int bytesPerFrame = channels * bytesPerSample;
    if (bytesPerSample <= 0 || bytesPerFrame <= 0)
      throw new InvalidDataException($"Unsupported WAV bitsPerSample: {bitsPerSample}.");

    if (audioFormat != 1 && audioFormat != 3)
      throw new NotSupportedException($"Unsupported WAV encoding format {audioFormat} (only PCM and IEEE float are supported).");

    long remainingBytes = dataBytes;
    byte[] rawBuffer = new byte[ChunkFrames * bytesPerFrame];

    float[] samples = ReadAllSamples(
      interleaved =>
      {
        if (remainingBytes <= 0)
          return 0;

        int maxBytes = (int)Math.Min(rawBuffer.Length, remainingBytes);
        maxBytes -= maxBytes % bytesPerFrame;
        if (maxBytes <= 0)
          return 0;

        int bytesRead = ReadUpTo(reader.BaseStream, rawBuffer, maxBytes);
        bytesRead -= bytesRead % bytesPerFrame;
        remainingBytes -= bytesRead;
        if (bytesRead <= 0)
          return 0;

        int sampleCount = bytesRead / bytesPerSample;
        DecodeWavSamples(rawBuffer.AsSpan(0, bytesRead), interleaved, audioFormat, bitsPerSample);
        return sampleCount;
      },
      sampleRate,
      channels);

    return (samples, sampleRate, channels);
  }

  private static void DecodeWavSamples(
    ReadOnlySpan<byte> raw,
    float[] output,
    ushort audioFormat,
    ushort bitsPerSample)
  {
    int bytesPerSample = bitsPerSample / 8;
    int sampleCount = raw.Length / bytesPerSample;

    for (int i = 0; i < sampleCount; i++)
    {
      ReadOnlySpan<byte> slice = raw.Slice(i * bytesPerSample, bytesPerSample);
      output[i] = (audioFormat, bitsPerSample) switch
      {
        (1, 8) => (slice[0] - 128) / 128.0f,
        (1, 16) => BinaryPrimitives.ReadInt16LittleEndian(slice) / 32768.0f,
        (1, 24) => ReadInt24(slice) / 8388608.0f,
        (1, 32) => BinaryPrimitives.ReadInt32LittleEndian(slice) / 2147483648.0f,
        (3, 32) => BinaryPrimitives.ReadSingleLittleEndian(slice),
        (3, 64) => (float)BinaryPrimitives.ReadDoubleLittleEndian(slice),
        _ => throw new NotSupportedException($"Unsupported WAV sample format: format={audioFormat}, bits={bitsPerSample}.")
      };
    }
  }

  private static int ReadInt24(ReadOnlySpan<byte> bytes)
  {
    int value = bytes[0] | (bytes[1] << 8) | (bytes[2] << 16);
    if ((value & 0x800000) != 0)
      value |= unchecked((int)0xFF000000);
    return value;
  }

  private static int ReadUpTo(Stream stream, byte[] buffer, int count)
  {
    int total = 0;
    while (total < count)
    {
      int read = stream.Read(buffer, total, count - total);
      if (read == 0)
        break;
      total += read;
    }
    return total;
  }

  private static void SkipBytes(Stream stream, long count)
  {
    byte[] scratch = new byte[4096];
    long left = count;
    while (left > 0)
    {
      int toRead = (int)Math.Min(scratch.Length, left);
      int read = stream.Read(scratch, 0, toRead);
      if (read == 0)
        break;
      left -= read;
    }
  }

  private static void EncodePcmToOggFile(
    float[] samples,
    int sampleRate,
    int channels,
    float gain,
    int padFrames,
    string outputOggPath)
  {
    var info = VorbisInfo.InitVariableBitRate(channels, sampleRate, OggQuality);
    var oggStream = new OggStream(Random.Shared.Next());

    using FileStream outputStream = File.Create(outputOggPath);

    var comments = new Comments();
    oggStream.PacketIn(HeaderPacketBuilder.BuildInfoPacket(info));
    oggStream.PacketIn(HeaderPacketBuilder.BuildCommentsPacket(comments));
    oggStream.PacketIn(HeaderPacketBuilder.BuildBooksPacket(info));
    FlushPages(oggStream, outputStream, force: true);

    var processingState = ProcessingState.Create(info);
    float[][] planar = new float[channels][];
    for (int ch = 0; ch < channels; ch++)
      planar[ch] = new float[ChunkFrames];

    int remainingPad = padFrames;
    while (remainingPad > 0)
    {
      int framesToWrite = Math.Min(ChunkFrames, remainingPad);
      for (int ch = 0; ch < channels; ch++)
        Array.Clear(planar[ch], 0, framesToWrite);
      processingState.WriteData(planar, framesToWrite, 0);
      DrainPackets(processingState, oggStream, outputStream);
      remainingPad -= framesToWrite;
    }

    int totalFrames = samples.Length / channels;
    int frameOffset = 0;
    while (frameOffset < totalFrames)
    {
      int framesToWrite = Math.Min(ChunkFrames, totalFrames - frameOffset);
      for (int frame = 0; frame < framesToWrite; frame++)
      {
        int baseIdx = (frameOffset + frame) * channels;
        for (int ch = 0; ch < channels; ch++)
          planar[ch][frame] = Math.Clamp(samples[baseIdx + ch] * gain, -1.0f, 1.0f);
      }

      processingState.WriteData(planar, framesToWrite, 0);
      DrainPackets(processingState, oggStream, outputStream);
      frameOffset += framesToWrite;
    }

    processingState.WriteEndOfStream();
    DrainPackets(processingState, oggStream, outputStream);
    FlushPages(oggStream, outputStream, force: true);
  }

  private static void DrainPackets(ProcessingState processingState, OggStream oggStream, Stream output)
  {
    while (processingState.PacketOut(out OggPacket packet))
    {
      oggStream.PacketIn(packet);
      FlushPages(oggStream, output, force: false);
    }
  }

  private static void FlushPages(OggStream oggStream, Stream output, bool force)
  {
    while (oggStream.PageOut(out OggPage page, force))
    {
      output.Write(page.Header, 0, page.Header.Length);
      output.Write(page.Body, 0, page.Body.Length);
    }
  }
}
