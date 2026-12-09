using System;
using PurrNet.Packing;

namespace PurrNet.Prediction
{
    // Component IDs decouple records from local system order; bit lengths let receivers
    // skip unknown records without byte-aligning their payloads.
    internal static class AddressedPredictionRecords
    {
        internal delegate void ReadRecord(
            PredictedComponentID id,
            bool isFullState,
            BitPacker payload,
            int payloadBitCount);

        // The source is already past the failed record, so callers can continue the section.
        internal delegate void RecordFailure(
            PredictedComponentID id,
            Exception error,
            int declaredBits,
            int consumedBits);

        // A leading BitPacker would make codegen discover this as a global serializer.
        internal static void WriteSectionCount(int count, BitPacker packer)
        {
            Packer<PackedUInt>.Write(packer, (uint)count);
        }

        // Lets a receiver step over a whole section without reading each record header.
        // A leading BitPacker would make codegen discover this as the global BitPacker serializer.
        internal static void WriteLengthPrefixed(int sectionBits, BitPacker section, BitPacker destination)
        {
            Packer<PackedUInt>.Write(destination, (uint)sectionBits);
            destination.WriteBitsWithoutConsumingIt(section, sectionBits);
        }

        internal static void CompleteSection(int count, int sectionOrigin, int recordsOrigin, BitPacker destination)
        {
            using var header = BitPackerPool.Get();
            header.SetBitPosition(sectionOrigin);
            WriteSectionCount(count, header);
            ReplaceSectionHeader(sectionOrigin, recordsOrigin, header, destination);
        }

        // Records already occupy the frame. Usually the count has the reserved width,
        // so completing the section touches only its header. Varints change by whole
        // bytes; overlap-safe byte moves handle those width changes without bit shifting.
        internal static void ReplaceSectionHeader(int sectionOrigin, int recordsOrigin,
            BitPacker header, BitPacker destination)
        {
            int oldEnd = destination.positionInBits;
            int headerBits = header.positionInBits - sectionOrigin;
            int newRecordsOrigin = checked(sectionOrigin + headerBits);
            int payloadBits = oldEnd - recordsOrigin;
            int shift = newRecordsOrigin - recordsOrigin;
            int newEnd = checked(oldEnd + shift);

            if (shift != 0 && payloadBits != 0)
            {
                if ((shift & 7) == 0)
                {
                    if (shift > 0)
                        destination.EnsureBitsExist(shift);
                    var bytes = destination.buffer;
                    int offset = recordsOrigin & 7;
                    int length = (offset + payloadBits + 7) >> 3;
                    int firstByte = newRecordsOrigin >> 3;
                    int prefixMask = (1 << offset) - 1;
                    byte prefix = (byte)(bytes[firstByte] & prefixMask);
                    Array.Copy(bytes, recordsOrigin >> 3, bytes, firstByte, length);
                    bytes[firstByte] = (byte)((bytes[firstByte] & ~prefixMask) | prefix);
                }
                else
                {
                    // Preserve arbitrary custom header codecs as well as byte varints.
                    using var records = BitPackerPool.Get();
                    records.WriteBitDataWithoutConsumingIt(new BitData(destination, recordsOrigin, payloadBits));
                    destination.SetBitPosition(newRecordsOrigin);
                    destination.WriteBitsWithoutConsumingIt(records, payloadBits);
                }
            }

            destination.SetBitPosition(sectionOrigin);
            destination.WriteBitDataWithoutConsumingIt(new BitData(header, sectionOrigin, headerBits));
            destination.SetBitPosition(newEnd);
        }

        internal struct IdState
        {
            internal bool hasPrevious;
            internal PredictedComponentID previous;
        }

        // BitPacker is not the first parameter so PurrNet codegen does not discover this as a global serializer.
        internal static void WriteComponentId(PredictedComponentID id, ref IdState state, BitPacker destination)
        {
            if (state.hasPrevious)
            {
                uint prevObj = state.previous.objectId.instanceId.value;
                uint curObj = id.objectId.instanceId.value;
                if (curObj == prevObj && id.componentId.value > state.previous.componentId.value)
                {
                    destination.WriteBit(true);
                    uint compDelta = id.componentId.value - state.previous.componentId.value - 1u;
                    if (compDelta == 0u)
                        destination.WriteBit(true);
                    else
                    {
                        destination.WriteBit(false);
                        Packer<PackedUInt>.Write(destination, compDelta);
                    }
                    state.previous = id;
                    return;
                }

                destination.WriteBit(false);
                if (curObj > prevObj)
                {
                    destination.WriteBit(true);
                    Packer<PackedUInt>.Write(destination, curObj - prevObj);
                }
                else
                {
                    destination.WriteBit(false);
                    Packer<PackedUInt>.Write(destination, curObj);
                }
            }
            else
            {
                Packer<PackedUInt>.Write(destination, id.objectId.instanceId);
                state.hasPrevious = true;
            }

            if (id.componentId.value == 0u)
                destination.WriteBit(false);
            else
            {
                destination.WriteBit(true);
                Packer<PackedUInt>.Write(destination, id.componentId);
            }

            state.previous = id;
        }

        internal static PredictedComponentID ReadComponentId(ref IdState state, BitPacker source)
        {
            uint objId;
            if (state.hasPrevious)
            {
                if (source.ReadBit())
                {
                    objId = state.previous.objectId.instanceId.value;
                    uint compDelta = source.ReadBit() ? 0u : (uint)Packer<PackedUInt>.Read(source);
                    var sameObj = new PredictedComponentID(
                        new PredictedObjectID(objId),
                        state.previous.componentId.value + 1u + compDelta);
                    state.previous = sameObj;
                    return sameObj;
                }

                bool ascending = source.ReadBit();
                uint rawObj = Packer<PackedUInt>.Read(source);
                objId = ascending ? state.previous.objectId.instanceId.value + rawObj : rawObj;
            }
            else
            {
                objId = Packer<PackedUInt>.Read(source);
                state.hasPrevious = true;
            }

            uint compId = source.ReadBit() ? (uint)Packer<PackedUInt>.Read(source) : 0u;
            var decoded = new PredictedComponentID(new PredictedObjectID(objId), compId);
            state.previous = decoded;
            return decoded;
        }

        public static void WriteRecord(
            BitPacker destination,
            PredictedComponentID id,
            bool isFullState,
            BitPacker payload)
        {
            IdState idState = default;
            WriteRecord(destination, id, isFullState, payload, ref idState);
        }

        internal static void WriteRecord(
            BitPacker destination,
            PredictedComponentID id,
            bool isFullState,
            BitPacker payload,
            ref IdState idState)
        {
            int payloadBits = payload.positionInBits;
            WriteComponentId(id, ref idState, destination);
            Packer<bool>.Write(destination, isFullState);
            Packer<PackedUInt>.Write(destination, (uint)payloadBits);
            destination.WriteBitsWithoutConsumingIt(payload, payloadBits);
        }

        // Keep the codec body at its original bit origin while avoiding a concatenation copy.
        internal static void WritePrefixedRecord(
            PredictedComponentID id,
            bool isFullState,
            BitPacker prefix,
            BitPacker body,
            BitPacker destination)
        {
            IdState idState = default;
            WritePrefixedRecord(id, isFullState, prefix, body, destination, ref idState);
        }

        internal static void WritePrefixedRecord(
            PredictedComponentID id,
            bool isFullState,
            BitPacker prefix,
            BitPacker body,
            BitPacker destination,
            ref IdState idState)
        {
            int prefixBits = prefix.positionInBits;
            int bodyBits = body.positionInBits;
            WriteComponentId(id, ref idState, destination);
            Packer<bool>.Write(destination, isFullState);
            Packer<PackedUInt>.Write(destination, checked((uint)(prefixBits + bodyBits)));
            destination.WriteBitsWithoutConsumingIt(prefix, prefixBits);
            destination.WriteBitsWithoutConsumingIt(body, bodyBits);
        }

        // Writes a delta or full state record without renting a staging BitPacker for the 1-bit ownBaseline prefix.
        internal static void WriteStateRecord(
            PredictedComponentID id,
            bool isFullState,
            bool ownBaseline,
            uint ownBaselineOffset,
            BitPacker body,
            BitPacker destination,
            ref IdState idState)
        {
            int bodyBits = body.positionInBits;
            int prefixBits = isFullState ? 0 : (ownBaseline ? 1 + PackedUIntBits(ownBaselineOffset) : 1);
            WriteComponentId(id, ref idState, destination);
            Packer<bool>.Write(destination, isFullState);
            Packer<PackedUInt>.Write(destination, checked((uint)(prefixBits + bodyBits)));
            if (!isFullState)
            {
                Packer<bool>.Write(destination, ownBaseline);
                if (ownBaseline)
                    Packer<PackedUInt>.Write(destination, ownBaselineOffset);
            }
            destination.WriteBitsWithoutConsumingIt(body, bodyBits);
        }

        private static int PackedUIntBits(uint value)
        {
            int bits = 8;
            for (value >>= 7; value != 0; value >>= 7)
                bits += 8;
            return bits;
        }

        internal static void ReadSection(ReadRecord readRecord, BitPacker source, RecordFailure onRecordFailure = null)
        {
            PackedUInt count = default;
            Packer<PackedUInt>.Read(source, ref count);
            if (count.value == 0)
                return;

            // Readers copy what they keep, so one bounded payload can serve every record.
            using var boundedPayload = BitPackerPool.Get();
            IdState idState = default;
            for (uint i = 0; i < count.value; i++)
                ReadOne(readRecord, source, boundedPayload, onRecordFailure, ref idState);
        }

        // Decodes each payload straight from the frame instead of staging it. Readers see the
        // payload at its frame bit offset, so they must read forward from the current position
        // and never address the payload from bit zero.
        internal static void ReadSectionInPlace(ReadRecord readRecord, BitPacker source,
            RecordFailure onRecordFailure = null)
        {
            PackedUInt count = default;
            Packer<PackedUInt>.Read(source, ref count);
            IdState idState = default;
            for (uint i = 0; i < count.value; i++)
                ReadOneInPlace(readRecord, source, onRecordFailure, ref idState);
        }

        static void ReadOneInPlace(ReadRecord readRecord, BitPacker source, RecordFailure onRecordFailure,
            ref IdState idState)
        {
            PredictedComponentID id = ReadComponentId(ref idState, source);

            bool isFullState = default;
            Packer<bool>.Read(source, ref isFullState);

            PackedUInt payloadBits = default;
            Packer<PackedUInt>.Read(source, ref payloadBits);

            int payloadLength = checked((int)payloadBits.value);
            int origin = source.positionInBits;
            int end = checked(origin + payloadLength);
            Exception failure = null;

            try
            {
                readRecord?.Invoke(id, isFullState, source, payloadLength);
            }
            catch (Exception exception)
            {
                failure = exception;
            }

            int consumedBits = source.positionInBits - origin;
            source.SetBitPosition(end);
            if (failure != null || (consumedBits != payloadLength && consumedBits != 0))
                ReportFailure(id, failure, payloadLength, consumedBits, onRecordFailure);
        }

        // Gap replay needs the trailing event transcript before ordinary states are decoded.
        internal static void SkipSection(BitPacker source, int endBit, uint maximumRecords = uint.MaxValue)
        {
            if (source.positionInBits >= endBit)
                throw new InvalidOperationException("Missing addressed section header.");
            uint count = Packer<PackedUInt>.Read(source);
            if (source.positionInBits > endBit || count > maximumRecords ||
                count > (uint)(endBit - source.positionInBits))
                throw new InvalidOperationException("Addressed section count exceeds its frame.");
            IdState idState = default;
            for (uint i = 0; i < count; i++)
            {
                ReadComponentId(ref idState, source);
                Packer<bool>.Read(source);
                uint bits = Packer<PackedUInt>.Read(source);
                int next = checked(source.positionInBits + checked((int)bits));
                if (next > endBit)
                    throw new InvalidOperationException("Addressed record exceeds its frame.");
                source.SetBitPosition(next);
            }
        }

        internal static void ReadOne(ReadRecord readRecord, BitPacker source, RecordFailure onRecordFailure = null)
        {
            using var boundedPayload = BitPackerPool.Get();
            IdState idState = default;
            ReadOne(readRecord, source, boundedPayload, onRecordFailure, ref idState);
        }

        static void ReadOne(ReadRecord readRecord, BitPacker source, BitPacker boundedPayload,
            RecordFailure onRecordFailure, ref IdState idState)
        {
            PredictedComponentID id = ReadComponentId(ref idState, source);

            bool isFullState = default;
            Packer<bool>.Read(source, ref isFullState);

            PackedUInt payloadBits = default;
            Packer<PackedUInt>.Read(source, ref payloadBits);

            int payloadLength = checked((int)payloadBits.value);
            boundedPayload.ResetPositionAndMode(false);
            boundedPayload.WriteBits(source, payloadLength);
            boundedPayload.ResetPositionAndMode(true);

            Exception failure = null;

            try
            {
                readRecord?.Invoke(id, isFullState, boundedPayload, payloadLength);
            }
            catch (Exception exception)
            {
                failure = exception;
            }

            ReportFailure(id, failure, payloadLength, boundedPayload.positionInBits, onRecordFailure);
        }

        static void ReportFailure(PredictedComponentID id, Exception failure, int payloadLength,
            int consumedBits, RecordFailure onRecordFailure)
        {
            if (failure == null && consumedBits != payloadLength && consumedBits != 0)
            {
                failure = new InvalidOperationException(
                    $"Prediction record {id} consumed {consumedBits} bits " +
                    $"of its declared {payloadLength}-bit payload.");
            }

            if (failure == null)
                return;

            if (onRecordFailure != null)
            {
                onRecordFailure(id, failure, payloadLength, consumedBits);
                return;
            }

            throw new InvalidOperationException(
                $"Failed to read prediction record {id}: {failure.Message}",
                failure);
        }
    }
}
