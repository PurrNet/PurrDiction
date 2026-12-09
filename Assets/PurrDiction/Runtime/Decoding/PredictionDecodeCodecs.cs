using System;
using System.Collections.Generic;
using System.Runtime.Serialization;
using PurrNet.Packing;

namespace PurrNet.Prediction.Decoding
{
    internal enum DecodedIdentityKind
    {
        Unsupported,
        Stateful,
        Deterministic,
        Stateless,
        Static
    }

    internal sealed class DecodedIdentityValue
    {
        public PredictedIdentityState prediction;
        public object state;

        public DecodedIdentityValue(PredictedIdentityState prediction, object state)
        {
            this.prediction = prediction;
            this.state = state;
        }
    }

    internal sealed class DecodedModuleValue
    {
        public ModulePredictedState prediction;
        public object state;

        public DecodedModuleValue(ModulePredictedState prediction, object state)
        {
            this.prediction = prediction;
            this.state = state;
        }
    }

    internal abstract class IdentityDecodeCodec
    {
        public DecodedIdentityKind kind;
        public Type stateType;
        public InputDecodeCodec input;

        public abstract DecodedIdentityValue ReadFirst(BitPacker packer, PredictedIdentity template);

        public abstract DecodedIdentityValue ReadChanged(BitPacker packer, PredictedIdentity template,
            DecodedIdentityValue baseline);

        public virtual object ReadPacked(BitPacker packer)
            => throw new NotSupportedException($"{kind} identities have no packed state.");

        public virtual object CopyState(object state) => state;

        public virtual object DefaultState() => null;

        private static readonly Dictionary<Type, IdentityDecodeCodec> _cache = new();

        public static IdentityDecodeCodec For(Type identityType)
        {
            if (_cache.TryGetValue(identityType, out var codec))
                return codec;
            codec = Create(identityType);
            _cache[identityType] = codec;
            return codec;
        }

        private static IdentityDecodeCodec Create(Type identityType)
        {
            Type inputType = null;
            for (var type = identityType; type != null && type != typeof(PredictedIdentity); type = type.BaseType)
            {
                if (type == typeof(StatelessPredictedIdentity))
                    return new MetadataDecodeCodec(DecodedIdentityKind.Stateless);
                if (type == typeof(StaticPredictedIdentity))
                    return new MetadataDecodeCodec(DecodedIdentityKind.Static);
                if (!type.IsGenericType)
                    continue;

                var definition = type.GetGenericTypeDefinition();
                var arguments = type.GetGenericArguments();
                if (definition == typeof(PredictedIdentity<,>) || definition == typeof(DeterministicIdentity<,>))
                {
                    inputType ??= arguments[0];
                    continue;
                }

                IdentityDecodeCodec created = null;
                if (definition == typeof(PredictedIdentity<>))
                    created = (IdentityDecodeCodec)Activator.CreateInstance(
                        typeof(StatefulDecodeCodec<>).MakeGenericType(arguments[0]));
                else if (definition == typeof(DeterministicIdentity<>))
                    created = (IdentityDecodeCodec)Activator.CreateInstance(
                        typeof(DeterministicDecodeCodec<>).MakeGenericType(arguments[0]));

                if (created != null)
                {
                    if (inputType != null)
                        created.input = InputDecodeCodec.For(inputType);
                    return created;
                }
            }

            return new UnsupportedDecodeCodec();
        }
    }

    internal sealed class UnsupportedDecodeCodec : IdentityDecodeCodec
    {
        public UnsupportedDecodeCodec() => kind = DecodedIdentityKind.Unsupported;

        public override DecodedIdentityValue ReadFirst(BitPacker packer, PredictedIdentity template)
            => throw new NotSupportedException(
                $"{template.GetType().Name} does not derive from a known PredictedIdentity base; its wire format is custom.");

        public override DecodedIdentityValue ReadChanged(BitPacker packer, PredictedIdentity template,
            DecodedIdentityValue baseline)
            => ReadFirst(packer, template);
    }

    internal sealed class StatefulDecodeCodec<STATE> : IdentityDecodeCodec
        where STATE : struct, IPredictedData<STATE>
    {
        public StatefulDecodeCodec()
        {
            kind = DecodedIdentityKind.Stateful;
            stateType = typeof(STATE);
        }

        public override DecodedIdentityValue ReadFirst(BitPacker packer, PredictedIdentity template)
        {
            var identity = (PredictedIdentity<STATE>)template;
            var baseline = identity.DecodeFirstStateBaseline();
            PredictedIdentityState prediction = default;
            STATE state = default;
            DeltaPacker<PredictedIdentityState>.Read(packer, default, ref prediction);
            identity.DecodeFirstStateValue(packer, in baseline, ref state);
            return new DecodedIdentityValue(prediction, state);
        }

        public override DecodedIdentityValue ReadChanged(BitPacker packer, PredictedIdentity template,
            DecodedIdentityValue baseline)
        {
            CompactIdentityState basePrediction = baseline != null ? baseline.prediction : default;
            STATE baseState = baseline is { state: STATE value } ? value : default;
            PredictedIdentityState prediction = IdentityMetadataDelta.Read(packer, basePrediction);
            STATE state = default;
            ((PredictedIdentity<STATE>)template).DecodeDeltaState(packer, in baseState, ref state);
            return new DecodedIdentityValue(prediction, state);
        }

        public override object ReadPacked(BitPacker packer)
        {
            STATE value = default;
            Packer<STATE>.Read(packer, ref value);
            return value;
        }

        public override object CopyState(object state)
            => state is STATE value ? PurrCopy<STATE>.Copy(in value) : state;

        public override object DefaultState() => default(STATE);
    }

    internal sealed class DeterministicDecodeCodec<STATE> : IdentityDecodeCodec
        where STATE : struct, IPredictedData<STATE>
    {
        public DeterministicDecodeCodec()
        {
            kind = DecodedIdentityKind.Deterministic;
            stateType = typeof(STATE);
        }

        public override DecodedIdentityValue ReadFirst(BitPacker packer, PredictedIdentity template)
        {
            var baseline = ((DeterministicIdentity<STATE>)template).DecodeFirstStateBaseline();
            PredictedIdentityState prediction = default;
            STATE state = default;
            DeltaPacker<PredictedIdentityState>.Read(packer, default, ref prediction);
            DeltaPacker<STATE>.Read(packer, baseline, ref state);
            return new DecodedIdentityValue(prediction, state);
        }

        public override DecodedIdentityValue ReadChanged(BitPacker packer, PredictedIdentity template,
            DecodedIdentityValue baseline)
            => MetadataDecodeCodec.ReadMetadataDelta(packer, baseline);

        public override object CopyState(object state)
            => state is STATE value ? PurrCopy<STATE>.Copy(in value) : state;
    }

    internal sealed class MetadataDecodeCodec : IdentityDecodeCodec
    {
        public MetadataDecodeCodec(DecodedIdentityKind kind) => this.kind = kind;

        public override DecodedIdentityValue ReadFirst(BitPacker packer, PredictedIdentity template)
        {
            PredictedIdentityState metadata = default;
            Packer<PredictedIdentityState>.Read(packer, ref metadata);
            return new DecodedIdentityValue(metadata, null);
        }

        public override DecodedIdentityValue ReadChanged(BitPacker packer, PredictedIdentity template,
            DecodedIdentityValue baseline)
            => ReadMetadataDelta(packer, baseline);

        internal static DecodedIdentityValue ReadMetadataDelta(BitPacker packer, DecodedIdentityValue baseline)
        {
            PredictedIdentityState basePrediction = baseline != null ? baseline.prediction : default;
            PredictedIdentityState metadata = default;
            DeltaPacker<PredictedIdentityState>.Read(packer, basePrediction, ref metadata);
            return new DecodedIdentityValue(metadata, null);
        }
    }

    internal abstract class InputDecodeCodec
    {
        public Type inputType;

        public abstract object Read(BitPacker packer);

        private static readonly Dictionary<Type, InputDecodeCodec> _cache = new();

        public static InputDecodeCodec For(Type inputType)
        {
            if (_cache.TryGetValue(inputType, out var codec))
                return codec;
            codec = (InputDecodeCodec)Activator.CreateInstance(typeof(InputDecodeCodec<>).MakeGenericType(inputType));
            codec.inputType = inputType;
            _cache[inputType] = codec;
            return codec;
        }
    }

    internal sealed class InputDecodeCodec<INPUT> : InputDecodeCodec
    {
        public override object Read(BitPacker packer)
        {
            if (!Packer<bool>.Read(packer))
                return null;
            INPUT input = default;
            Packer<INPUT>.Read(packer, ref input);
            return input;
        }
    }

    internal abstract class ModuleDecodeCodec
    {
        public Type moduleType;
        public Type stateType;
        public object template;

        public abstract DecodedModuleValue ReadFirst(BitPacker packer);

        public abstract DecodedModuleValue ReadChanged(BitPacker packer, DecodedModuleValue baseline);

        public abstract object CopyState(object state);

        public abstract object DefaultState();

        private static readonly Dictionary<Type, ModuleDecodeCodec> _cache = new();

        public static ModuleDecodeCodec For(Type moduleType, out string error)
        {
            error = null;
            if (_cache.TryGetValue(moduleType, out var codec))
                return codec;

            Type stateType = null;
            for (var type = moduleType; type != null; type = type.BaseType)
            {
                if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(PredictedModule<>))
                {
                    stateType = type.GetGenericArguments()[0];
                    break;
                }
            }

            if (stateType == null)
            {
                error = $"module {moduleType.Name} does not derive from PredictedModule<TState>; its wire format is custom";
                return null;
            }

            object template;
            try
            {
                template = FormatterServices.GetUninitializedObject(moduleType);
            }
            catch (Exception exception)
            {
                error = $"cannot create a detached {moduleType.Name} for its first-state baseline: {exception.Message}";
                return null;
            }

            codec = (ModuleDecodeCodec)Activator.CreateInstance(typeof(ModuleDecodeCodec<>).MakeGenericType(stateType));
            codec.moduleType = moduleType;
            codec.stateType = stateType;
            codec.template = template;
            _cache[moduleType] = codec;
            return codec;
        }
    }

    internal sealed class ModuleDecodeCodec<TState> : ModuleDecodeCodec where TState : struct, IPredictedData<TState>
    {
        public override DecodedModuleValue ReadFirst(BitPacker packer)
        {
            var baseline = ((PredictedModule<TState>)template).DecodeFirstStateBaseline();
            ModulePredictedState prediction = default;
            TState state = default;
            DeltaPacker<ModulePredictedState>.Read(packer, default, ref prediction);
            DeltaPacker<TState>.Read(packer, baseline, ref state);
            return new DecodedModuleValue(prediction, state);
        }

        public override DecodedModuleValue ReadChanged(BitPacker packer, DecodedModuleValue baseline)
        {
            ModulePredictedState basePrediction = baseline != null ? baseline.prediction : default;
            TState baseState = baseline is { state: TState value } ? value : default;
            ModulePredictedState prediction = default;
            TState state = default;
            DeltaPacker<ModulePredictedState>.Read(packer, basePrediction, ref prediction);
            DeltaPacker<TState>.Read(packer, baseState, ref state);
            return new DecodedModuleValue(prediction, state);
        }

        public override object CopyState(object state)
            => state is TState value ? PurrCopy<TState>.Copy(in value) : state;

        public override object DefaultState() => default(TState);
    }

    internal sealed class DecodedTickStore<T> where T : class
    {
        private readonly List<ulong> _ticks = new();
        private readonly List<T> _values = new();

        public int Count => _ticks.Count;

        public void Write(ulong tick, T value)
        {
            int index = _ticks.BinarySearch(tick);
            if (index >= 0)
            {
                _values[index] = value;
                return;
            }

            index = ~index;
            _ticks.Insert(index, tick);
            _values.Insert(index, value);
        }

        public bool ReadOrPrevious(ulong tick, out T value)
        {
            int index = _ticks.BinarySearch(tick);
            if (index < 0)
                index = ~index - 1;
            if (index < 0)
            {
                value = null;
                return false;
            }

            value = _values[index];
            return true;
        }

        public bool HasAtOrBefore(ulong tick) => _ticks.Count > 0 && _ticks[0] <= tick;

        public void Prune(ulong floor)
        {
            int index = _ticks.BinarySearch(floor);
            if (index < 0)
                index = ~index - 1;
            if (index <= 0)
                return;
            _ticks.RemoveRange(0, index);
            _values.RemoveRange(0, index);
        }
    }
}
