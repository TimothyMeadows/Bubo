using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Bubo.Performance.Domain;

public sealed record DecodedWave(int Rate, int Channels, int OriginalFrames, float[] Samples);

/// <summary>Decodes the exact playable interval and emits deterministic mono PCM without codec priming.</summary>
public static class PcmWave
{
    public const int MaximumSeconds = 100;
    public const long MaximumBytes = 80L * 1024 * 1024;

    public static DecodedWave DecodeAuthenticated(Stream wave, string sha256, long start, long end, long? memoryBudget,
        CancellationToken cancellation, Action? revalidate = null) =>
        DecodeAuthenticated(wave, sha256, start, end, memoryBudget, cancellation, revalidate, MaximumBytes);

    public static DecodedWave DecodeAuthenticated(Stream wave, string sha256, long start, long end, long? memoryBudget,
        CancellationToken cancellation, Action? revalidate, long maximumBytes)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!wave.CanSeek || wave.Position != 0)
            throw new InvalidOperationException("The exact WAV snapshot needs a seekable source at its beginning.");
        var length = wave.Length;
        if (length < 44 || length > Math.Min(maximumBytes, MaximumBytes)
            || start < 0 || end <= start || end - start > 96_000L * MaximumSeconds)
            throw new InvalidOperationException("The exact WAV size or playable interval is outside its bounds.");
        if (memoryBudget is long budget && length + sizeof(float) * (end - start) > budget)
            throw new InvalidOperationException("The bounded WAV snapshot and decoded samples exceed the declared memory budget.");

        void VerifyAuthority()
        {
            cancellation.ThrowIfCancellationRequested();
            revalidate?.Invoke();
            cancellation.ThrowIfCancellationRequested();
        }

        var bytes = new byte[(int)length];
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            for (var offset = 0; offset < bytes.Length;)
            {
                VerifyAuthority();
                var block = bytes.AsSpan(offset, Math.Min(65_536, bytes.Length - offset));
                var count = wave.Read(block);
                if (count == 0) throw new EndOfStreamException("The exact WAV ended before its recorded length.");
                hash.AppendData(block[..count]);
                offset += count;
            }
            VerifyAuthority();
            if (wave.ReadByte() != -1 || Convert.ToHexStringLower(hash.GetHashAndReset()) != sha256)
                throw new InvalidOperationException("The exact WAV bytes differ from the authorized identity.");
            VerifyAuthority();
            using var snapshot = new MemoryStream(bytes, writable: false);
            return Decode(snapshot, start, end, cancellation);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    public static DecodedWave Decode(Stream input, long playableStart, long playableEnd,
        CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!input.CanSeek || input.Position != 0 || input.Length is < 44 or > MaximumBytes)
            throw new InvalidOperationException("Speech needs a bounded seekable RIFF/WAVE.");
        using var reader = new BinaryReader(input, System.Text.Encoding.ASCII, leaveOpen: true);
        if (reader.ReadUInt32() != 0x46464952 || reader.ReadUInt32() != input.Length - 8
            || reader.ReadUInt32() != 0x45564157)
            throw new InvalidOperationException("WAV RIFF identity or byte bounds differ.");

        var rate = 0;
        var channels = 0;
        var bits = 0;
        var align = 0;
        var format = 0;
        long data = -1;
        long dataLength = 0;
        var chunks = 0;
        while (input.Position < input.Length)
        {
            if (input.Length - input.Position < 8 || ++chunks > 64)
                throw new InvalidOperationException("WAV chunk inventory is truncated or oversized.");
            var tag = reader.ReadUInt32();
            var length = reader.ReadUInt32();
            var next = checked(input.Position + length + (length & 1));
            if (next > input.Length) throw new InvalidOperationException("WAV chunk exceeds RIFF bounds.");
            if (tag == 0x20746d66)
            {
                if (format != 0 || length is not (16 or 18))
                    throw new InvalidOperationException("WAV format must be a single simple PCM or float declaration.");
                format = reader.ReadUInt16();
                channels = reader.ReadUInt16();
                rate = reader.ReadInt32();
                var byteRate = reader.ReadUInt32();
                align = reader.ReadUInt16();
                bits = reader.ReadUInt16();
                var extra = length == 18 ? reader.ReadUInt16() : 0;
                if (rate is < 8000 or > 96000 || channels is not (1 or 2) || extra != 0
                    || !(format == 1 && bits is (16 or 24 or 32) || format == 3 && bits == 32)
                    || align != channels * (bits / 8) || byteRate != (long)rate * align)
                    throw new InvalidOperationException("Unsupported or inconsistent WAV audio format.");
            }
            else if (tag == 0x61746164)
            {
                if (format == 0 || data >= 0) throw new InvalidOperationException("WAV data needs one prior format.");
                data = input.Position;
                dataLength = length;
            }
            input.Position = next;
        }

        if (data < 0 || dataLength < 1 || dataLength % align != 0)
            throw new InvalidOperationException("WAV audio data is missing or truncated.");
        var frames = checked((int)(dataLength / align));
        if (frames > rate * MaximumSeconds || playableStart < 0 || playableEnd <= playableStart || playableEnd > frames)
            throw new InvalidOperationException("WAV playable sample interval or duration is outside the allowed bounds.");
        var samples = new float[checked((int)(playableEnd - playableStart))];
        input.Position = data;
        Span<byte> buffer = stackalloc byte[8];
        try
        {
            for (var frame = 0; frame < frames; ++frame)
            {
                if ((frame & 4095) == 0) cancellation.ThrowIfCancellationRequested();
                input.ReadExactly(buffer[..align]);
                double mixed = 0;
                for (var channel = 0; channel < channels; ++channel)
                {
                    var bytes = buffer[(channel * bits / 8)..];
                    var value = format == 3 ? BinaryPrimitives.ReadSingleLittleEndian(bytes) : bits switch
                    {
                        16 => BinaryPrimitives.ReadInt16LittleEndian(bytes) / 32768.0,
                        24 => ((bytes[0] | bytes[1] << 8 | bytes[2] << 16) << 8 >> 8) / 8388608.0,
                        _ => BinaryPrimitives.ReadInt32LittleEndian(bytes) / 2147483648.0
                    };
                    if (!double.IsFinite(value) || Math.Abs(value) > 1)
                        throw new InvalidOperationException("WAV contains nonfinite or out-of-range samples.");
                    mixed += value;
                }
                if (frame >= playableStart && frame < playableEnd) samples[frame - playableStart] = (float)(mixed / channels);
            }
            cancellation.ThrowIfCancellationRequested();
            return new DecodedWave(rate, channels, frames, samples);
        }
        catch
        {
            Array.Clear(samples);
            throw;
        }
    }

    /// <summary>Centered Hann-windowed sinc evaluation at absolute sample positions.</summary>
    public static float[] Resample(DecodedWave audio, int outputRate, CancellationToken cancellation = default) =>
        Resample(audio, outputRate, cancellation, null);

    public static float[] Resample(DecodedWave audio, int outputRate, CancellationToken cancellation, long? workingBudget)
    {
        cancellation.ThrowIfCancellationRequested();
        if (outputRate is < 8000 or > 96000 || audio.Rate is < 8000 or > 96000
            || audio.Samples.Length == 0 || audio.Samples.Length > audio.Rate * MaximumSeconds)
            throw new InvalidOperationException("PCM conversion exceeds the supported clocks or duration.");
        var count = checked((int)(((long)audio.Samples.Length * outputRate + audio.Rate - 1) / audio.Rate));
        if (workingBudget is long limit && (audio.Samples.LongLength + count) * sizeof(float) > limit)
            throw new InvalidOperationException("Decoded and resampled PCM exceed the declared memory budget.");
        if (audio.Rate == outputRate) return (float[])audio.Samples.Clone();
        var ratio = (double)outputRate / audio.Rate;
        var cutoff = Math.Min(1.0, ratio);
        var radius = (int)Math.Ceiling(16 / cutoff);
        var output = new float[count];
        for (var index = 0; index < count; ++index)
        {
            if ((index & 1023) == 0) cancellation.ThrowIfCancellationRequested();
            var position = (double)((long)index * audio.Rate) / outputRate;
            var start = Math.Max(0, (int)Math.Ceiling(position - radius));
            var end = Math.Min(audio.Samples.Length - 1, (int)Math.Floor(position + radius));
            double weighted = 0, normalization = 0;
            for (var sample = start; sample <= end; ++sample)
            {
                var distance = sample - position;
                var phase = Math.PI * distance * cutoff;
                var sinc = phase == 0 ? 1 : Math.Sin(phase) / phase;
                var weight = sinc * (0.5 + 0.5 * Math.Cos(Math.PI * distance / radius));
                weighted += audio.Samples[sample] * weight;
                normalization += weight;
            }
            var value = weighted / normalization;
            if (!double.IsFinite(value)) throw new InvalidOperationException("PCM conversion produced a nonfinite sample.");
            output[index] = (float)Math.Clamp(value, -1, 1);
        }
        return output;
    }
}
