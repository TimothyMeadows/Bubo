// Grow a real file after the initial protected size observation, using a
// descriptor whose sharing mode permits the test to inject that race.
internal sealed class GrowingWaveDescriptor(string path)
    : FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufferSize: 1)
{
    internal int LengthChecks { get; private set; }
    internal int ReadAttempts { get; private set; }

    public override long Length
    {
        get
        {
            if (++LengthChecks == 2)
            {
                using var writer = new FileStream(Name, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                writer.WriteByte(0);
            }
            return base.Length;
        }
    }

    public override int Read(Span<byte> buffer)
    {
        ReadAttempts++;
        return base.Read(buffer);
    }

    public override int ReadByte()
    {
        ReadAttempts++;
        return base.ReadByte();
    }
}
