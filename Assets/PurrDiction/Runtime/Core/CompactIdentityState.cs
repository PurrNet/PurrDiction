using System.Runtime.CompilerServices;
using PurrNet.Packing;
using PurrNet.Modules;
using UnityEngine;

namespace PurrNet.Prediction
{
    // History snapshots repeat ownership on every entry. Store the nullable ID without
    // Nullable<PlayerID>'s padding while retaining the public metadata and its wire codec.
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, Pack = 1)]
    internal struct CompactIdentityState : IPackedAuto
    {
        private ulong _ownerId;
        private byte _ownerFlags;
        public bool wasOnSimulationStartCalled;

        public PlayerID? owner
        {
            get => (_ownerFlags & 1) != 0 ? new PlayerID(_ownerId, (_ownerFlags & 2) != 0) : (PlayerID?)null;
            set
            {
                _ownerId = OwnerId(value);
                _ownerFlags = OwnerFlags(value);
            }
        }

        internal static ulong OwnerId(PlayerID? owner)
            => owner.HasValue ? owner.GetValueOrDefault().id.value : 0;

        internal static byte OwnerFlags(PlayerID? owner)
            => owner.HasValue ? (byte)(1 | (owner.GetValueOrDefault().isBot ? 2 : 0)) : (byte)0;

        internal bool HasOwner(ulong ownerId, byte ownerFlags) => _ownerId == ownerId && _ownerFlags == ownerFlags;

        // Takes an owner already encoded by OwnerId and OwnerFlags.
        internal void SetOwner(ulong ownerId, byte ownerFlags)
        {
            _ownerId = ownerId;
            _ownerFlags = ownerFlags;
        }

        public static implicit operator PredictedIdentityState(CompactIdentityState value)
            => new PredictedIdentityState { owner = value.owner, wasOnSimulationStartCalled = value.wasOnSimulationStartCalled };

        public static implicit operator CompactIdentityState(PredictedIdentityState value)
            => new CompactIdentityState { owner = value.owner, wasOnSimulationStartCalled = value.wasOnSimulationStartCalled };

        public void Dispose() { }

        // Both conversions and the owner setter produce canonical flags and a zero ID
        // for an absent owner. Compare those fields without rebuilding nullable IDs.
        public bool HasSameContents(in CompactIdentityState other)
            => _ownerId == other._ownerId && _ownerFlags == other._ownerFlags &&
               wasOnSimulationStartCalled == other.wasOnSimulationStartCalled;

        public override string ToString() => ((PredictedIdentityState)this).ToString();
    }

    internal static class CompactIdentityStatePacking
    {
        [UsedByIL]
        public static void Write(BitPacker packer, CompactIdentityState value)
            => Packer<PredictedIdentityState>.Write(packer, value);

        [UsedByIL]
        public static void Read(BitPacker packer, ref CompactIdentityState value)
        {
            PredictedIdentityState metadata = default;
            Packer<PredictedIdentityState>.Read(packer, ref metadata);
            value = metadata;
        }

        [UsedByIL]
        public static bool WriteDelta(BitPacker packer, CompactIdentityState baseline, CompactIdentityState value)
            => DeltaPacker<PredictedIdentityState>.Write(packer, baseline, value);

        [UsedByIL]
        public static void ReadDelta(BitPacker packer, CompactIdentityState baseline, ref CompactIdentityState value)
        {
            PredictedIdentityState metadata = value;
            DeltaPacker<PredictedIdentityState>.Read(packer, baseline, ref metadata);
            value = metadata;
        }
    }

    // BitPacker must NOT be the first parameter on static methods, or PurrNet codegen discovers them as global serializers.
    internal static class QuantizedDeltaCodec
    {
        private const float InvPrecision = 1000f;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int Quantize(float value) => Mathf.RoundToInt(value * InvPrecision);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static float Dequantize(int value) => value * CompressedFloat.PRECISION;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool WriteIntDelta(int oldValue, int newValue, BitPacker packer)
        {
            int delta = unchecked(newValue - oldValue);
            if (delta == 0)
            {
                packer.WriteBit(false);
                return false;
            }

            uint zigzag = unchecked((uint)((delta << 1) ^ (delta >> 31)));
            if (zigzag < (1u << 6))
                packer.WriteBits(((ulong)zigzag << 3) | 1UL, 9);
            else if (zigzag < (1u << 9))
                packer.WriteBits(((ulong)zigzag << 3) | 3UL, 12);
            else if (zigzag < (1u << 13))
                packer.WriteBits(((ulong)zigzag << 3) | 5UL, 16);
            else
            {
                packer.WriteBits(7UL, 3);
                Packer<PackedInt>.Write(packer, delta);
            }

            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int ReadIntDelta(int oldValue, BitPacker packer)
        {
            if (!packer.ReadBit())
                return oldValue;

            int bucket = (int)packer.ReadBits(2);
            uint zigzag;
            switch (bucket)
            {
                case 0: zigzag = (uint)packer.ReadBits(6); break;
                case 1: zigzag = (uint)packer.ReadBits(9); break;
                case 2: zigzag = (uint)packer.ReadBits(13); break;
                default: return unchecked(oldValue + (int)Packer<PackedInt>.Read(packer));
            }

            int delta = unchecked((int)((zigzag >> 1) ^ -(int)(zigzag & 1u)));
            return unchecked(oldValue + delta);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool WriteFloatDelta(float oldValue, float newValue, BitPacker packer)
            => WriteIntDelta(Quantize(oldValue), Quantize(newValue), packer);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static float ReadFloatDelta(float oldValue, BitPacker packer)
        {
            int oldQ = Quantize(oldValue);
            int newQ = ReadIntDelta(oldQ, packer);
            return newQ == oldQ ? oldValue : Dequantize(newQ);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool WriteVector3Delta(in Vector3 oldValue, in Vector3 newValue, BitPacker packer)
        {
            int ox = Quantize(oldValue.x), oy = Quantize(oldValue.y), oz = Quantize(oldValue.z);
            int nx = Quantize(newValue.x), ny = Quantize(newValue.y), nz = Quantize(newValue.z);
            if (ox == nx && oy == ny && oz == nz)
            {
                packer.WriteBit(false);
                return false;
            }

            packer.WriteBit(true);
            WriteIntDelta(ox, nx, packer);
            WriteIntDelta(oy, ny, packer);
            WriteIntDelta(oz, nz, packer);
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static Vector3 ReadVector3Delta(in Vector3 oldValue, BitPacker packer)
        {
            if (!packer.ReadBit())
                return oldValue;

            int x = ReadIntDelta(Quantize(oldValue.x), packer);
            int y = ReadIntDelta(Quantize(oldValue.y), packer);
            int z = ReadIntDelta(Quantize(oldValue.z), packer);
            return new Vector3(Dequantize(x), Dequantize(y), Dequantize(z));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool WriteVector2Delta(in Vector2 oldValue, in Vector2 newValue, BitPacker packer)
        {
            int ox = Quantize(oldValue.x), oy = Quantize(oldValue.y);
            int nx = Quantize(newValue.x), ny = Quantize(newValue.y);
            if (ox == nx && oy == ny)
            {
                packer.WriteBit(false);
                return false;
            }

            packer.WriteBit(true);
            WriteIntDelta(ox, nx, packer);
            WriteIntDelta(oy, ny, packer);
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static Vector2 ReadVector2Delta(in Vector2 oldValue, BitPacker packer)
        {
            if (!packer.ReadBit())
                return oldValue;

            int x = ReadIntDelta(Quantize(oldValue.x), packer);
            int y = ReadIntDelta(Quantize(oldValue.y), packer);
            return new Vector2(Dequantize(x), Dequantize(y));
        }
    }
}
