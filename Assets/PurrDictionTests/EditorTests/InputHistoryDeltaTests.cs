using System;
using System.Collections.Generic;
using NUnit.Framework;
using PurrNet.Packing;

namespace PurrNet.Prediction.Tests.Editor
{
    public sealed class InputHistoryDeltaTests
    {
        [TestCase(0)]
        [TestCase(1)]
        [TestCase(2)]
        [TestCase(3)]
        [TestCase(4)]
        [TestCase(5)]
        [TestCase(6)]
        [TestCase(7)]
        public void SparseChangesRoundTripAcrossBitAndGroupBoundaries(int alignment)
        {
            int[] lengths = { 1, 7, 8, 9, 15, 16, 17, 31, 32, 33, 55, 56, 57, 63,
                64, 65, 71, 72, 73, 127, 128, 129, 255, 256, 257, 511, 512, 513 };
            foreach (int length in lengths)
            {
                var before = Pattern(length);
                var after = (byte[])before.Clone();
                after[(length - 1) / 8] ^= (byte)(1 << ((length - 1) & 7));
                using var baseline = Input(before, length, alignment, out var previous);
                using var current = Input(after, length, (alignment + 3) & 7, out var next);
                using var encoded = new BitPacker(1);
                int encodedOrigin = (alignment + 5) & 7;
                if (encodedOrigin > 0)
                    encoded.WriteBits(0x7f, (byte)encodedOrigin);
                int baselineCursor = baseline.positionInBits;
                int currentCursor = current.positionInBits;
                var untouched = (byte[])encoded.buffer.Clone();
                int totalChunks = length <= 1 ? length : 1 + ((length - 1 + 7) >> 3);
                int lastChunkWidth = length == 1 ? 1 : Math.Min(8, length - (1 + ((totalChunks - 2) << 3)));
                int encodedBits = totalChunks + lastChunkWidth;

                bool written = InputHistoryDelta.TryWrite(encoded, previous, next);
                int rawBits = length + (length < 128 ? 8 : 16);
                Assert.That(written, Is.EqualTo(encodedBits < rawBits), $"length={length}");
                Assert.That(baseline.positionInBits, Is.EqualTo(baselineCursor));
                Assert.That(current.positionInBits, Is.EqualTo(currentCursor));
                if (!written)
                {
                    Assert.That(encoded.positionInBits, Is.EqualTo(encodedOrigin));
                    Assert.That(encoded.buffer, Is.EqualTo(untouched));
                    continue;
                }

                int end = encoded.positionInBits;
                Assert.That(end - encodedOrigin, Is.EqualTo(encodedBits));
                encoded.WriteBits(0xff, 8); // A following record must remain unread.
                encoded.ResetMode(true);
                encoded.SetBitPosition(encodedOrigin);
                using var reconstructed = new BitPacker(1);
                int outputOrigin = (alignment + 1) & 7;
                if (outputOrigin > 0)
                    reconstructed.WriteBits(0x7f, (byte)outputOrigin);
                InputHistoryDelta.Read(encoded, end, previous, reconstructed);
                Assert.That(new BitData(reconstructed, outputOrigin, length).Equals(next), Is.True,
                    $"alignment={alignment}, length={length}");
                Assert.That(reconstructed.positionInBits, Is.EqualTo(outputOrigin + length));
                Assert.That(encoded.positionInBits, Is.EqualTo(end));
                Assert.That(encoded.ReadBits(8), Is.EqualTo(0xff));
                Assert.That(reconstructed.buffer[0] & ((1 << outputOrigin) - 1),
                    Is.EqualTo((1 << outputOrigin) - 1));
            }
        }

        [Test]
        public void WireMasksOrderChangesAndAlignBodyBytesAfterLeadingBit()
        {
            // 137 bits = 1 leading bit (chunk 0) + 17 aligned body bytes (chunks 1..17) = 18 chunks (groups of 8, 8, 2).
            using var baseline = new BitPacker(32);
            using var current = new BitPacker(32);
            baseline.WriteBits(0, 3);
            current.WriteBits(0, 6);
            baseline.WriteBits(1, 1); // bit 0 unchanged
            current.WriteBits(1, 1);
            var beforeBody = new byte[17];
            var afterBody = new byte[17];
            afterBody[0] = 0xab;  // chunk 1 (group 0 bit 1)
            afterBody[6] = 0xcd;  // chunk 7 (group 0 bit 7)
            afterBody[7] = 0xef;  // chunk 8 (group 1 bit 0)
            afterBody[16] = 0x55; // chunk 17 (group 2 bit 1)
            baseline.WriteBytes(beforeBody);
            current.WriteBytes(afterBody);
            var previous = new BitData(baseline, 3, 137);
            var next = new BitData(current, 6, 137);
            using var encoded = new BitPacker(1);
            Assert.That(InputHistoryDelta.TryWrite(encoded, previous, next), Is.True);
            // Masks: 8 + 8 + 2 = 18 bits. Changed chunks: 4 * 8 = 32 bits. Total = 50 bits (down from 56 bits!).
            Assert.That(encoded.positionInBits, Is.EqualTo(50));
            encoded.ResetPositionAndMode(true);
            using var decoded = new BitPacker(32);
            InputHistoryDelta.Read(encoded, 50, previous, decoded);
            Assert.That(new BitData(decoded, 0, 137).Equals(next), Is.True);
        }

        [TestCase(64, 64, 8)]
        [TestCase(257, 257, 33)]
        [TestCase(128, 129, 1)]
        [TestCase(0, 0, 0)]
        public void UnhelpfulOrDifferentLengthDeltasLeaveDestinationUntouched(
            int previousLength, int currentLength, int changedBytes)
        {
            var before = new byte[(previousLength + 7) / 8];
            var after = new byte[(currentLength + 7) / 8];
            for (int i = 0; i < changedBytes; i++)
                after[i] = 0xff;
            using var baseline = Input(before, previousLength, 2, out var previous);
            using var current = Input(after, currentLength, 5, out var next);
            using var encoded = new BitPacker(1);
            encoded.WriteBits(0x5b, 7);
            var snapshot = (byte[])encoded.buffer.Clone();
            Assert.That(InputHistoryDelta.TryWrite(encoded, previous, next), Is.False);
            Assert.That(encoded.positionInBits, Is.EqualTo(7));
            Assert.That(encoded.buffer, Is.EqualTo(snapshot));
        }

        [Test]
        public void EveryTruncatedPatchStopsAtTheSuppliedFrameBoundary()
        {
            var before = new byte[18];
            var after = new byte[18];
            after[0] = 3;
            after[8] = 7;
            after[17] = 1;
            using var baseline = Input(before, 137, 5, out var previous);
            using var current = Input(after, 137, 2, out var next);
            using var encoded = new BitPacker(1);
            encoded.WriteBits(0x1f, 5);
            Assert.That(InputHistoryDelta.TryWrite(encoded, previous, next), Is.True);
            int end = encoded.positionInBits;
            encoded.WriteBits(ulong.MaxValue, 64);
            encoded.ResetMode(true);
            for (int boundary = 5; boundary < end; boundary++)
            {
                encoded.SetBitPosition(5);
                using var output = new BitPacker(1);
                Assert.Throws<MissingPredictionBaselineException>(() =>
                    InputHistoryDelta.Read(encoded, boundary, previous, output), $"boundary={boundary}");
                Assert.That(encoded.positionInBits, Is.LessThanOrEqualTo(boundary));
                Assert.That(output.positionInBits, Is.LessThanOrEqualTo(137));
            }
        }

        [Test]
        public void TightFinalMaskAndTailWidthHaveNoWastedPaddingBits()
        {
            // 66 bits = bit 0 (1b) + 8 body bytes (64b) + 1 tail bit (1b) = 10 chunks (groups of 8 and 2).
            using var baseline = new BitPacker(16);
            using var current = new BitPacker(16);
            baseline.WriteBits(1, 1);
            current.WriteBits(1, 1);
            baseline.WriteBytes(new byte[8]);
            current.WriteBytes(new byte[8]);
            baseline.WriteBits(0, 1);
            current.WriteBits(1, 1); // only final 1-bit chunk changed
            var previous = new BitData(baseline, 0, 66);
            var next = new BitData(current, 0, 66);
            using var encoded = new BitPacker(1);
            Assert.That(InputHistoryDelta.TryWrite(encoded, previous, next), Is.True);
            // 8b mask (0) + 2b mask (0b10) + 1b value (1) = 11 bits total!
            Assert.That(encoded.positionInBits, Is.EqualTo(11));
            encoded.ResetPositionAndMode(true);
            using var output = new BitPacker(16);
            InputHistoryDelta.Read(encoded, 11, previous, output);
            Assert.That(new BitData(output, 0, 66).Equals(next), Is.True);
        }

        [TestCase(97)]
        [TestCase(512)]
        [TestCase(513)]
        [TestCase(4097)]
        public void AppendingManyDeltasPreservesEveryBaselineAcrossBufferGrowth(int length)
        {
            var expected = Pattern(length);
            using var initial = Input(expected, length, 3, out var first);
            using var payload = new BitPacker(1);
            payload.WriteBits(0x1f, 5);
            payload.WriteBitDataWithoutConsumingIt(first);
            var previous = new BitData(payload, 5, length);
            var history = new List<(BitData span, byte[] bytes)> { (previous, (byte[])expected.Clone()) };
            int grows = 0;
            for (int tick = 0; tick < 40; tick++)
            {
                expected[(tick * 37) % expected.Length] ^= 1;
                using var current = Input(expected, length, tick & 7, out var next);
                using var encoded = new BitPacker(1);
                Assert.That(InputHistoryDelta.TryWrite(encoded, previous, next), Is.True);
                int end = encoded.positionInBits;
                encoded.ResetPositionAndMode(true);
                int origin = payload.positionInBits;
                var buffer = payload.buffer;
                InputHistoryDelta.Read(encoded, end, previous, payload);
                if (!ReferenceEquals(buffer, payload.buffer))
                    grows++;
                previous = new BitData(payload, origin, length);
                Assert.That(previous.Equals(next), Is.True, $"tick={tick}");
                history.Add((previous, (byte[])expected.Clone()));
            }
            Assert.That(grows, Is.GreaterThanOrEqualTo(3));
            foreach (var saved in history)
            {
                using var input = Input(saved.bytes, length, 0, out var expectedSpan);
                Assert.That(saved.span.Equals(expectedSpan), Is.True);
            }
        }

        [TestCase(0)]
        [TestCase(1)]
        [TestCase(2)]
        [TestCase(3)]
        [TestCase(4)]
        [TestCase(5)]
        [TestCase(6)]
        [TestCase(7)]
        public void BufferedAndLargePatchesKeepTheExistingWireFormat(int alignment)
        {
            foreach (int length in new[] { 0, 1, 9, 55, 64, 65, 97, 127, 128, 129, 255, 256, 257, 511, 512, 513, 1025 })
            foreach (int stride in new[] { 1, 3, 9, 10000 })
            {
                var before = Pattern(length);
                var after = (byte[])before.Clone();
                for (int i = 0; i < after.Length; i += stride)
                    after[i] ^= 0xA5;
                var reference = ReferencePatch(before, after, length);
                using var baseline = Input(before, length, alignment, out var previous);
                using var current = Input(after, length, (alignment + 3) & 7, out var next);
                using var expected = new BitPacker(1);
                using var actual = new BitPacker(1);
                int origin = (alignment + 5) & 7;
                expected.WriteBits(0x7F, (byte)origin);
                actual.WriteBits(0x7F, (byte)origin);
                var untouched = (byte[])actual.buffer.Clone();
                bool written = InputHistoryDelta.TryWrite(actual, previous, next);
                Assert.That(written, Is.EqualTo(reference != null), $"length={length}, stride={stride}");
                if (reference == null)
                    Assert.That(actual.buffer, Is.EqualTo(untouched));
                else
                {
                    expected.WriteBitDataWithoutConsumingIt(new BitData(reference, 0, reference.positionInBits));
                    reference.Dispose();
                }
                Assert.That(actual.positionInBits, Is.EqualTo(expected.positionInBits));
                Assert.That(new BitData(actual, 0, actual.positionInBits).Equals(
                    new BitData(expected, 0, expected.positionInBits)), Is.True);
            }
        }

        // Protocol reference over bit-0-aligned chunks, independent of BitData origins and writer buffering.
        private static BitPacker ReferencePatch(byte[] before, byte[] after, int length)
        {
            if (length == 0) return null;
            int totalChunks = length == 1 ? 1 : 1 + ((length - 1 + 7) >> 3);
            static byte ReadChunk(byte[] arr, int chunk, int len)
            {
                int bitOffset = chunk == 0 ? 0 : 1 + ((chunk - 1) << 3);
                int width = chunk == 0 ? 1 : Math.Min(8, len - bitOffset);
                int bytePos = bitOffset >> 3;
                int shift = bitOffset & 7;
                int v = arr[bytePos] >> shift;
                if (shift + width > 8)
                    v |= arr[bytePos + 1] << (8 - shift);
                return (byte)(v & ((1 << width) - 1));
            }
            var encoded = new BitPacker(32);
            for (int first = 0; first < totalChunks; first += 8)
            {
                int count = Math.Min(8, totalChunks - first);
                byte mask = 0;
                for (int i = 0; i < count; i++)
                {
                    if (ReadChunk(before, first + i, length) != ReadChunk(after, first + i, length))
                        mask |= (byte)(1 << i);
                }
                encoded.WriteBits(mask, (byte)count);
                for (int i = 0; i < count; i++)
                {
                    if ((mask & (1 << i)) == 0) continue;
                    int c = first + i;
                    int w = c == 0 ? 1 : Math.Min(8, length - (1 + ((c - 1) << 3)));
                    encoded.WriteBits(ReadChunk(after, c, length), (byte)w);
                }
            }
            int prefixBits = 8;
            for (int remaining = length >> 7; remaining != 0; remaining >>= 7)
                prefixBits += 8;
            if (encoded.positionInBits < length + prefixBits)
                return encoded;
            encoded.Dispose();
            return null;
        }

        private static byte[] Pattern(int length)
        {
            var bytes = new byte[(length + 7) / 8];
            for (int i = 0; i < bytes.Length; i++)
                bytes[i] = (byte)(i * 73 + 29);
            return bytes;
        }

        private static BitPacker Input(byte[] bytes, int length, int origin, out BitData span)
        {
            var result = new BitPacker(1);
            if (origin > 0)
                result.WriteBits(0x7f, (byte)origin);
            for (int i = 0; i < bytes.Length; i++)
                result.WriteBits(bytes[i], (byte)Math.Min(8, length - i * 8));
            span = new BitData(result, origin, length);
            result.WriteBits(0xff, 8); // Dirty adjacent bits are outside the input span.
            return result;
        }
    }
}
