using System.Buffers.Binary;

namespace Besm6.Runtime.Storage;

/// <summary>Result codes mirroring reference standard tape format MTSE_* for the subset used by BESM MG/ES.</summary>
public enum TapeRecordStatus
{
    Ok = 0,
    TapeMark,
    Bot,
    Eom,
    WriteProtected,
    Invalid,
}

/// <summary>
/// In-memory reference standard tape image (4-byte little-endian record length,
/// even-padded data, trailing length; a zero length is a tape mark).
/// Records are stored as data byte arrays or <c>null</c> tape marks; rewinding
/// and forward/reverse positioning follow documented tape record positioning.
/// </summary>
public sealed class TapeRecordImage
{
    private const uint TapeMarkLength = 0;
    private const uint EndOfMedium = 0xFFFFFFFF;
    private const uint GapMarker = 0xFFFFFFFE;
    private const uint ForwardHalfGap = 0xFFFEFFFF;
    private const uint ErrorFlag = 0x80000000;
    private const int MaxRecordLength = 16 * 1024 * 1024;

    private readonly List<byte[]?> _records = new();
    private int _position;

    public bool ReadOnly { get; }
    public int Position => _position;
    public int RecordCount => _records.Count;
    public bool AtBot => _position == 0;

    public TapeRecordImage(ReadOnlySpan<byte> bytes, bool readOnly = false)
    {
        ReadOnly = readOnly;
        int offset = 0;
        while (offset + 4 <= bytes.Length)
        {
            uint rawLength = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(offset, 4));
            offset += 4;
            if (rawLength == TapeMarkLength)
            {
                _records.Add(null);
                continue;
            }
            if (rawLength == EndOfMedium)
            {
                // EOM marker ends the medium; nothing after it is visible.
                break;
            }
            if (rawLength is GapMarker or ForwardHalfGap)
            {
                continue;
            }
            uint length = rawLength & ~ErrorFlag;
            if (length > MaxRecordLength)
                throw new ArgumentException("Tape record length is out of range.", nameof(bytes));
            int padded = (int)((length + 1) & ~1u);
            if (offset + padded + 4 > bytes.Length)
                throw new ArgumentException("Truncated tape record.", nameof(bytes));
            _records.Add(bytes.Slice(offset, (int)length).ToArray());
            offset += padded;
            uint trailing = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(offset, 4));
            if ((trailing & ~ErrorFlag) != length)
                throw new ArgumentException("Tape trailing record length does not match.", nameof(bytes));
            offset += 4;
        }
        if (offset != bytes.Length)
            throw new ArgumentException("Truncated standard tape record length.", nameof(bytes));
    }

    public static TapeRecordImage FromRecords(IEnumerable<byte[]?> records, bool readOnly = false)
    {
        var tape = new TapeRecordImage(ReadOnlySpan<byte>.Empty, readOnly);
        foreach (var record in records)
            tape._records.Add(record is null ? null : (byte[])record.Clone());
        return tape;
    }

    public void Rewind() => _position = 0;

    public TapeRecordStatus ReadForward(out byte[]? data)
    {
        data = null;
        if (_position >= _records.Count) return TapeRecordStatus.Eom;
        byte[]? record = _records[_position++];
        if (record is null) return TapeRecordStatus.TapeMark;
        data = (byte[])record.Clone();
        return TapeRecordStatus.Ok;
    }

    public TapeRecordStatus SpaceForward()
    {
        if (_position >= _records.Count) return TapeRecordStatus.Eom;
        byte[]? record = _records[_position++];
        return record is null ? TapeRecordStatus.TapeMark : TapeRecordStatus.Ok;
    }

    public TapeRecordStatus SpaceReverse()
    {
        if (_position == 0) return TapeRecordStatus.Bot;
        _position--;
        return _records[_position] is null ? TapeRecordStatus.TapeMark : TapeRecordStatus.Ok;
    }

    public TapeRecordStatus WriteRecord(ReadOnlySpan<byte> data)
    {
        if (ReadOnly) return TapeRecordStatus.WriteProtected;
        byte[] record = data.ToArray();
        if (_position < _records.Count) _records[_position] = record;
        else _records.Add(record);
        _position++;
        return TapeRecordStatus.Ok;
    }

    public TapeRecordStatus WriteTapeMark()
    {
        if (ReadOnly) return TapeRecordStatus.WriteProtected;
        if (_position < _records.Count) _records[_position] = null;
        else _records.Add(null);
        _position++;
        return TapeRecordStatus.Ok;
    }

    /// <summary>Serialize the current record list in standard tape format.</summary>
    public byte[] ToBytes()
    {
        int size = 0;
        foreach (byte[]? record in _records)
            size += record is null ? 4 : 8 + ((record.Length + 1) & ~1);
        var bytes = new byte[size];
        int offset = 0;
        foreach (byte[]? record in _records)
        {
            if (record is null)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset, 4), TapeMarkLength);
                offset += 4;
                continue;
            }
            uint length = (uint)record.Length;
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset, 4), length);
            offset += 4;
            record.CopyTo(bytes, offset);
            int padded = (record.Length + 1) & ~1;
            offset += padded;
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset, 4), length);
            offset += 4;
        }
        return bytes;
    }
}
