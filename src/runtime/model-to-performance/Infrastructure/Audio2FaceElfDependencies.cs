using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Bubo.Performance.Infrastructure;

/// <summary>Reads the Linux loader's dependency metadata without executing the worker.</summary>
internal static class Audio2FaceElfDependencies
{
    const int HeaderSize = 64, ProgramSize = 56, DynamicSize = 16;
    const int MaxPrograms = 256, MaxDynamicBytes = 64 * 1024, MaxStringBytes = 1024 * 1024;
    const ulong Needed = 1, StringTable = 5, StringSize = 10, RPath = 15, RunPath = 29;
    const uint LoadSegment = 1, DynamicSegment = 2, NoteSegment = 4, CryptoGuardNote = 0xb0a20001;
    const uint CryptoGuardVersion = 2;

    readonly record struct Segment(ulong FileOffset, ulong Address, ulong FileBytes);

    internal static bool RequiresOpenSsl3(Stream worker, string expectedSha256, bool requireElf, CancellationToken cancellation)
    {
        var snapshot = new MetadataSnapshot(worker, cancellation);
        var header = snapshot.Read(0, (int)Math.Min(snapshot.Length, HeaderSize));
        if (!header.AsSpan().StartsWith("\u007fELF"u8))
        {
            // Offline registration can verify an inert tool sentinel without launching it.
            if (requireElf) throw Invalid();
            snapshot.Verify(expectedSha256);
            return false;
        }
        if (header.Length != HeaderSize || header[4] != 2 || header[5] != 1 || header[6] != 1
            || U16(header, 16) is not (2 or 3) || U16(header, 18) != 62 || U32(header, 20) != 1
            || U16(header, 52) != HeaderSize || U16(header, 54) != ProgramSize)
            throw Invalid();
        var count = U16(header, 56);
        if (count is < 1 or > MaxPrograms) throw Invalid();
        var programs = snapshot.Read(U64(header, 32), count * ProgramSize);
        var loads = new List<Segment>();
        var notes = new List<Segment>();
        Segment? dynamic = null;
        for (var index = 0; index < programs.Length; index += ProgramSize)
        {
            var entry = programs.AsSpan(index, ProgramSize);
            var segment = new Segment(U64(entry, 8), U64(entry, 16), U64(entry, 32));
            switch (U32(entry, 0))
            {
                case LoadSegment:
                    loads.Add(segment);
                    break;
                case DynamicSegment:
                    if (dynamic is not null) throw Invalid();
                    dynamic = segment;
                    break;
                case NoteSegment when U64(entry, 48) == 4:
                    notes.Add(segment);
                    break;
            }
        }
        var requiresCrypto = dynamic is { } segmentTable && ReadDynamic(snapshot, segmentTable, loads);
        if (requiresCrypto && notes.Sum(note => CountCryptoGuards(snapshot, note)) != 1)
            throw GuardRequired();
        snapshot.Verify(expectedSha256);
        return requiresCrypto;
    }

    static int CountCryptoGuards(MetadataSnapshot snapshot, Segment segment)
    {
        const int noteHeader = 12;
        if (segment.FileBytes is < noteHeader or > MaxDynamicBytes) throw Invalid();
        var notes = snapshot.Read(segment.FileOffset, (int)segment.FileBytes);
        var count = 0;
        for (var offset = 0; offset < notes.Length;)
        {
            var record = notes.AsSpan(offset);
            if (record.Length < noteHeader) throw Invalid();
            var ownerLength = U32(record, 0);
            var descriptionLength = U32(record, 4);
            var description = noteHeader + (((ulong)ownerLength + 3) & ~3UL);
            var next = description + (((ulong)descriptionLength + 3) & ~3UL);
            if (next > (ulong)record.Length) throw Invalid();
            if (U32(record, 8) == CryptoGuardNote && record.Slice(noteHeader, (int)ownerLength).SequenceEqual("BUBO-A2F\0"u8))
            {
                if (descriptionLength != sizeof(uint)) throw Invalid();
                if (U32(record, (int)description) != CryptoGuardVersion) throw GuardRequired();
                ++count;
            }
            offset += (int)next;
        }
        return count;
    }

    static InvalidOperationException GuardRequired() =>
        new("Rebuild the Linux Audio2Face worker with the inventoried OpenSSL mapping guard.");

    static bool ReadDynamic(MetadataSnapshot snapshot, Segment segment, List<Segment> loads)
    {
        if (segment.FileBytes is < DynamicSize or > MaxDynamicBytes || segment.FileBytes % DynamicSize != 0)
            throw Invalid();
        var entries = snapshot.Read(segment.FileOffset, (int)segment.FileBytes);
        var needed = new List<ulong>();
        ulong? strings = null, size = null, legacyPath = null;
        var runPath = false;
        for (var offset = 0; offset < entries.Length; offset += DynamicSize)
        {
            var tag = U64(entries, offset);
            var value = U64(entries, offset + 8);
            switch (tag)
            {
                case 0:
                    if (needed.Count == 0) return false;
                    if (strings is not ulong address || size is not ulong length || length is < 1 or > MaxStringBytes) throw Invalid();
                    return CheckNames(snapshot, loads, address, length, needed, runPath ? null : legacyPath);
                case Needed: needed.Add(value); break;
                case StringTable: strings = strings is null ? value : throw Invalid(); break;
                case StringSize: size = size is null ? value : throw Invalid(); break;
                case RPath: legacyPath = legacyPath is null ? value : throw Invalid(); break;
                case RunPath: runPath = true; break;
            }
        }
        throw Invalid();
    }

    static bool CheckNames(MetadataSnapshot snapshot, List<Segment> loads, ulong address, ulong size,
        List<ulong> needed, ulong? legacyPath)
    {
        ulong? mapped = null;
        foreach (var load in loads)
        {
            if (address < load.Address) continue;
            var offset = address - load.Address;
            if (offset > load.FileBytes || size > load.FileBytes - offset) continue;
            if (mapped is not null || load.FileOffset > snapshot.Length || offset > snapshot.Length - load.FileOffset) throw Invalid();
            mapped = load.FileOffset + offset;
        }
        var strings = snapshot.Read(mapped ?? throw Invalid(), (int)size);
        var found = false;
        foreach (var offset in needed)
        {
            var name = CString(strings, offset);
            if (name.IsEmpty) throw Invalid();
            if (name.SequenceEqual("libcrypto.so.3"u8)) found = true;
            else if (name[(name.LastIndexOf((byte)'/') + 1)..].StartsWith("libcrypto.so"u8))
                throw new InvalidOperationException("The Linux Audio2Face worker must load libcrypto.so.3 from its inventoried tool directory.");
        }
        // Traditional RPATH precedes the process's verified LD_LIBRARY_PATH. RUNPATH follows it.
        if (found && legacyPath is { } path)
        {
            var value = CString(strings, path);
            if (!value.IsEmpty && !value.SequenceEqual("$ORIGIN"u8) && !value.SequenceEqual("${ORIGIN}"u8))
                throw new InvalidOperationException("The Linux Audio2Face worker RPATH can override the inventoried OpenSSL library.");
        }
        return found;
    }

    static ReadOnlySpan<byte> CString(byte[] bytes, ulong offset)
    {
        if (offset >= (ulong)bytes.Length) throw Invalid();
        var value = bytes.AsSpan((int)offset);
        var end = value.IndexOf((byte)0);
        if (end < 0) throw Invalid();
        return value[..end];
    }

    static InvalidOperationException Invalid() => new("The Linux Audio2Face worker has invalid or unsupported ELF dependency metadata.");
    static ushort U16(ReadOnlySpan<byte> bytes, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(bytes[offset..]);
    static uint U32(ReadOnlySpan<byte> bytes, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(bytes[offset..]);
    static ulong U64(ReadOnlySpan<byte> bytes, int offset) => BinaryPrimitives.ReadUInt64LittleEndian(bytes[offset..]);

    sealed class MetadataSnapshot(Stream worker, CancellationToken cancellation)
    {
        readonly List<(ulong Offset, byte[] Bytes)> ranges = [];
        public ulong Length { get; } = (ulong)worker.Length;

        public byte[] Read(ulong offset, int count)
        {
            cancellation.ThrowIfCancellationRequested();
            if (offset > Length || (ulong)count > Length - offset) throw Invalid();
            worker.Position = (long)offset;
            var bytes = new byte[count];
            worker.ReadExactly(bytes);
            ranges.Add((offset, bytes));
            return bytes;
        }

        public void Verify(string expectedSha256)
        {
            // Authenticate all parsed bytes during the same sequential pass that proves
            // the worker digest. An in-place edit and restore cannot change the decision.
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[65_536];
            worker.Position = 0;
            for (ulong offset = 0; offset < Length;)
            {
                cancellation.ThrowIfCancellationRequested();
                var bytes = buffer.AsSpan(0, (int)Math.Min((ulong)buffer.Length, Length - offset));
                worker.ReadExactly(bytes);
                var end = offset + (ulong)bytes.Length;
                foreach (var (start, captured) in ranges)
                {
                    var first = Math.Max(offset, start);
                    var last = Math.Min(end, start + (ulong)captured.Length);
                    if (first < last && !bytes.Slice((int)(first - offset), (int)(last - first))
                        .SequenceEqual(captured.AsSpan((int)(first - start), (int)(last - first))))
                        throw Invalid();
                }
                hash.AppendData(bytes);
                offset = end;
            }
            if (worker.ReadByte() != -1 || Convert.ToHexStringLower(hash.GetHashAndReset()) != expectedSha256)
                throw Invalid();
            cancellation.ThrowIfCancellationRequested();
        }
    }
}
