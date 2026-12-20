namespace Plank.Reading.Logical.Internal;

ref struct DeltaBinaryPackedReader
{
    readonly ReadOnlySpan<byte> _buffer;
    int _offset;
    ulong _bitBuffer;
    int _bufferedBits;

    internal DeltaBinaryPackedReader(ReadOnlySpan<byte> buffer)
    {
        _buffer = buffer;
        _offset = 0;
        _bitBuffer = 0;
        _bufferedBits = 0;
    }

    internal int Offset
        => _offset;

    internal int RemainingBytes
        => _buffer.Length - _offset;

    internal ulong ReadUnsignedVarInt()
    {
        var b = ReadByte();
        if ((b & 0x80) == 0)
            return b;

        ulong value = (uint)(b & 0x7F);
        for (var shift = 7; ; shift += 7)
        {
            b = ReadByte();
            // The tenth byte either terminates the value or fails this width check.
            if (shift == 63 && (b & 0xFE) != 0)
                throw new CorruptParquetException("Delta-binary-packed UInt64 varint exceeds 64 bits.");
            value |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
                return value;
        }
    }

    internal long ReadZigZagInt64()
    {
        var value = ReadUnsignedVarInt();
        return (long)(value >> 1) ^ -((long)value & 1L);
    }

    internal byte ReadByte()
    {
        if ((uint)_offset >= (uint)_buffer.Length)
            throw new CorruptParquetException("Unexpected end of delta-binary-packed payload.");

        _bitBuffer = 0;
        _bufferedBits = 0;
        return _buffer[_offset++];
    }

    internal ReadOnlySpan<byte> ReadBytesWithLookahead(int count, int lookahead)
    {
        if (count < 0 || count > _buffer.Length - _offset)
            throw new CorruptParquetException("Unexpected end of delta-binary-packed mini-block.");

        // The returned lookahead is not consumed; it only permits safe unaligned word loads.
        var available = Math.Min(_buffer.Length - _offset, checked(count + lookahead));
        var bytes = _buffer.Slice(_offset, available);
        _offset += count;
        _bitBuffer = 0;
        _bufferedBits = 0;
        return bytes;
    }

    internal ulong ReadPackedUnsigned(int bitWidth)
    {
        ulong value = 0;
        var writtenBits = 0;
        while (writtenBits < bitWidth)
        {
            if (_bufferedBits == 0)
            {
                if ((uint)_offset >= (uint)_buffer.Length)
                    throw new CorruptParquetException("Unexpected end of delta-binary-packed mini-block.");

                _bitBuffer = _buffer[_offset++];
                _bufferedBits = 8;
            }

            var bitsToRead = Math.Min(bitWidth - writtenBits, _bufferedBits);
            var chunkMask = bitsToRead == 64 ? ulong.MaxValue : (1UL << bitsToRead) - 1UL;
            value |= (_bitBuffer & chunkMask) << writtenBits;
            _bitBuffer >>= bitsToRead;
            _bufferedBits -= bitsToRead;
            writtenBits += bitsToRead;
        }

        return value;
    }
}
