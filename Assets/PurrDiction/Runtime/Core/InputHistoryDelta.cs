using System;
using System.Runtime.CompilerServices;
using PurrNet.Packing;

namespace PurrNet.Prediction
{
    internal static class InputHistoryDelta
    {
        // PurrDiction inputs start with a 1-bit presence flag followed by byte-aligned INPUT fields.
        // Putting bit 0 in its own 1-bit chunk aligns every subsequent 8-bit chunk with the fields of INPUT,
        // and writing exact mask/tail bit widths avoids wasted padding bits.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int TotalChunks(int length)
            => length <= 1 ? length : 1 + ((length - 1 + 7) >> 3);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int ChunkOriginOffset(int chunk)
            => chunk == 0 ? 0 : 1 + ((chunk - 1) << 3);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int ChunkWidth(int chunk, int length)
            => chunk == 0 ? 1 : Math.Min(8, length - (1 + ((chunk - 1) << 3)));

        internal static bool TryWrite(BitPacker destination, in BitData previous, in BitData current)
        {
            int length = (int)previous.bitLength.value;
            if (length <= 0 || length != (int)current.bitLength.value)
                return false;

            int rawBits = length + PrefixBits(length);
            int totalChunks = TotalChunks(length);
            int encodedBits = totalChunks;
            if (encodedBits >= rawBits)
                return false;

            if (length <= 513)
                return TryWriteBuffered(destination, previous, current, length, totalChunks, rawBits, encodedBits);

            for (int c = 0; c < totalChunks; c++)
            {
                if (PeekChunk(previous, c, length) == PeekChunk(current, c, length))
                    continue;
                encodedBits += ChunkWidth(c, length);
                if (encodedBits >= rawBits)
                    return false;
            }

            for (int first = 0; first < totalChunks; first += 8)
            {
                int count = Math.Min(8, totalChunks - first);
                byte mask = 0;
                for (int i = 0; i < count; i++)
                {
                    if (PeekChunk(previous, first + i, length) != PeekChunk(current, first + i, length))
                        mask |= (byte)(1 << i);
                }
                destination.WriteBits(mask, (byte)count);
                for (int i = 0; i < count; i++)
                {
                    if ((mask & (1 << i)) != 0)
                    {
                        int c = first + i;
                        destination.WriteBits(PeekChunk(current, c, length), (byte)ChunkWidth(c, length));
                    }
                }
            }
            return true;
        }

        private static bool TryWriteBuffered(BitPacker destination, in BitData previous, in BitData current,
            int length, int totalChunks, int rawBits, int encodedBits)
        {
            Span<byte> masks = stackalloc byte[9];
            Span<byte> values = stackalloc byte[66];
            Span<byte> widths = stackalloc byte[66];
            int groupCount = 0;
            int valueCount = 0;

            var previousBuffer = previous.packer.buffer;
            var currentBuffer = current.packer.buffer;
            int previousOrigin = (int)previous.bitOrigin.value;
            int currentOrigin = (int)current.bitOrigin.value;

            // Group 0: chunk 0 is bit 0 (1 bit), chunks 1..7 are body bytes 0..6 (up to 56 bits).
            {
                int count = Math.Min(8, totalChunks);
                byte mask = 0;
                byte prevBit0 = PeekBit(previousBuffer, previousOrigin);
                byte curBit0 = PeekBit(currentBuffer, currentOrigin);
                if (prevBit0 != curBit0)
                {
                    encodedBits += 1;
                    if (encodedBits >= rawBits)
                        return false;
                    mask |= 1;
                    values[valueCount] = curBit0;
                    widths[valueCount] = 1;
                    valueCount++;
                }

                if (count > 1)
                {
                    int bodyBits = Math.Min(56, length - 1);
                    ulong curWord = PeekWord(currentBuffer, currentOrigin + 1, bodyBits);
                    ulong changed = curWord ^ PeekWord(previousBuffer, previousOrigin + 1, bodyBits);
                    for (int i = 1; i < count; i++)
                    {
                        int byteShift = (i - 1) << 3;
                        if ((byte)(changed >> byteShift) == 0)
                            continue;
                        int w = Math.Min(8, bodyBits - byteShift);
                        encodedBits += w;
                        if (encodedBits >= rawBits)
                            return false;
                        mask |= (byte)(1 << i);
                        values[valueCount] = (byte)(curWord >> byteShift);
                        widths[valueCount] = (byte)w;
                        valueCount++;
                    }
                }

                masks[groupCount++] = mask;
            }

            // Remaining groups: 8 aligned body bytes each, starting at chunk 8 (body byte 7).
            for (int first = 8; first < totalChunks; first += 8)
            {
                int count = Math.Min(8, totalChunks - first);
                int bodyBitStart = 1 + ((first - 1) << 3);
                int bits = Math.Min(64, length - bodyBitStart);
                ulong curWord = PeekWord(currentBuffer, currentOrigin + bodyBitStart, bits);
                ulong changed = curWord ^ PeekWord(previousBuffer, previousOrigin + bodyBitStart, bits);
                byte mask = 0;
                for (int i = 0; i < count; i++)
                {
                    int byteShift = i << 3;
                    if ((byte)(changed >> byteShift) == 0)
                        continue;
                    int w = Math.Min(8, bits - byteShift);
                    encodedBits += w;
                    if (encodedBits >= rawBits)
                        return false;
                    mask |= (byte)(1 << i);
                    values[valueCount] = (byte)(curWord >> byteShift);
                    widths[valueCount] = (byte)w;
                    valueCount++;
                }
                masks[groupCount++] = mask;
            }

            int v = 0;
            for (int g = 0; g < groupCount; g++)
            {
                int first = g << 3;
                int count = Math.Min(8, totalChunks - first);
                byte mask = masks[g];
                destination.WriteBits(mask, (byte)count);
                for (int i = 0; i < count; i++)
                {
                    if ((mask & (1 << i)) != 0)
                    {
                        destination.WriteBits(values[v], widths[v]);
                        v++;
                    }
                }
            }
            return true;
        }

        internal static void Read(BitPacker source, int sourceEndBit, in BitData previous,
            BitPacker destination)
        {
            int length = (int)previous.bitLength.value;
            if (length <= 0)
                return;

            int totalChunks = TotalChunks(length);
            var previousBuffer = previous.packer.buffer;
            int previousOrigin = (int)previous.bitOrigin.value;

            // Group 0: chunk 0 (bit 0) + up to 7 body bytes.
            {
                int count = Math.Min(8, totalChunks);
                byte mask = ReadBitsChecked(source, sourceEndBit, count);
                byte bit0 = (mask & 1) != 0
                    ? ReadBitsChecked(source, sourceEndBit, 1)
                    : PeekBit(previousBuffer, previousOrigin);
                destination.WriteBits(bit0, 1);

                if (count > 1)
                {
                    int bodyBits = Math.Min(56, length - 1);
                    ulong word = PeekWord(previousBuffer, previousOrigin + 1, bodyBits);
                    for (int i = 1; i < count; i++)
                    {
                        if ((mask & (1 << i)) == 0)
                            continue;
                        int byteShift = (i - 1) << 3;
                        int w = Math.Min(8, bodyBits - byteShift);
                        byte value = ReadBitsChecked(source, sourceEndBit, w);
                        ulong fieldMask = ((1UL << w) - 1UL) << byteShift;
                        word = (word & ~fieldMask) | ((ulong)value << byteShift);
                    }
                    destination.WriteBits(word, (byte)bodyBits);
                }
            }

            for (int first = 8; first < totalChunks; first += 8)
            {
                int count = Math.Min(8, totalChunks - first);
                byte mask = ReadBitsChecked(source, sourceEndBit, count);
                int bodyBitStart = 1 + ((first - 1) << 3);
                int bits = Math.Min(64, length - bodyBitStart);
                ulong word = PeekWord(previousBuffer, previousOrigin + bodyBitStart, bits);
                for (int i = 0; i < count; i++)
                {
                    if ((mask & (1 << i)) == 0)
                        continue;
                    int byteShift = i << 3;
                    int w = Math.Min(8, bits - byteShift);
                    byte value = ReadBitsChecked(source, sourceEndBit, w);
                    ulong fieldMask = ((1UL << w) - 1UL) << byteShift;
                    word = (word & ~fieldMask) | ((ulong)value << byteShift);
                }
                destination.WriteBits(word, (byte)bits);
            }
        }

        private static int PrefixBits(int length)
        {
            int bits = 8;
            for (int remaining = length >> 7; remaining != 0; remaining >>= 7)
                bits += 8;
            return bits;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static byte ReadBitsChecked(BitPacker source, int endBit, int bits)
        {
            if (endBit - source.positionInBits < bits)
                throw new MissingPredictionBaselineException("Truncated authoritative input delta.");
            return (byte)source.ReadBits((byte)bits);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static byte PeekBit(byte[] buffer, int bitPosition)
            => (byte)((buffer[bitPosition >> 3] >> (bitPosition & 7)) & 1);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static byte PeekChunk(in BitData data, int chunk, int length)
        {
            int offset = ChunkOriginOffset(chunk);
            int position = (int)data.bitOrigin.value + offset;
            int bytePosition = position >> 3;
            int shift = position & 7;
            int bits = ChunkWidth(chunk, length);
            var buffer = data.packer.buffer;
            int value = buffer[bytePosition] >> shift;
            if (shift + bits > 8)
                value |= buffer[bytePosition + 1] << (8 - shift);
            return (byte)(value & ((1 << bits) - 1));
        }

        // Content hash for spotting identical inputs; equal hashes still need a bit comparison.
        internal static ulong Hash(in BitData bits)
        {
            int length = (int)bits.bitLength.value;
            int origin = (int)bits.bitOrigin.value;
            var buffer = bits.packer.buffer;
            ulong hash = 0x9E3779B97F4A7C15UL ^ (ulong)length;
            for (int offset = 0; offset < length; offset += 64)
            {
                hash = (hash ^ PeekWord(buffer, origin + offset, Math.Min(64, length - offset))) * 0xFF51AFD7ED558CCDUL;
                hash ^= hash >> 32;
            }
            return hash;
        }

        // Up to 64 bits starting at an arbitrary bit, with the bits past the requested count cleared.
        private static unsafe ulong PeekWord(byte[] buffer, int bitPosition, int bits)
        {
            int bytePosition = bitPosition >> 3;
            int shift = bitPosition & 7;
            ulong raw;
            if (BitConverter.IsLittleEndian && buffer.Length - bytePosition >= 9)
            {
                fixed (byte* b = &buffer[bytePosition])
                {
                    raw = *(ulong*)b >> shift;
                    if (shift + bits > 64)
                        raw |= (ulong)b[8] << (64 - shift);
                }
            }
            else
            {
                raw = 0;
                int needed = (shift + bits + 7) >> 3;
                for (int i = 0; i < needed && i < 8; i++)
                    raw |= (ulong)buffer[bytePosition + i] << (i * 8);
                raw >>= shift;
                if (needed > 8)
                    raw |= (ulong)buffer[bytePosition + 8] << (64 - shift);
            }
            return bits >= 64 ? raw : raw & ((1UL << bits) - 1);
        }
    }
}
