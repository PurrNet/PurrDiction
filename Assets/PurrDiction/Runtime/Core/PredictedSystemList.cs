using System;
using System.Collections;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace PurrNet.Prediction
{
    // Every pass walks all registered systems several times; an indexer that IL2CPP can inline
    // keeps those loops cheap. Indexing reads the live array, so loops observe insertions
    // made while they run exactly as they would with a List.
    internal sealed class PredictedSystemList : IEnumerable<PredictedIdentity>
    {
        private PredictedIdentity[] _items = new PredictedIdentity[16];
        // Each system's PredictedIdentity.simulationPhases, so a pass can skip the systems it
        // has nothing to run on without touching them.
        private byte[] _phases = new byte[16];
        private byte[] _extraPhases = new byte[16];
        private readonly List<PredictedIdentity> _eventHandlers = new (2);
        private int _prepareInputCount;
        private int _deterministicCount;
        private int _count;

        // Changes with every mutation, so per-tick scans can reuse rosters built from this list.
        public uint revision { get; private set; }

        public List<PredictedIdentity> eventHandlers => _eventHandlers;

        public bool hasPrepareInput => _prepareInputCount > 0;

        public bool hasDeterministic => _deterministicCount > 0;

        public int Count
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => _count;
        }

        public PredictedIdentity this[int index]
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => _items[index];
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Runs(int index, byte phase) => (_phases[index] & phase) != 0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool RunsExtra(int index, byte phase) => (_extraPhases[index] & phase) != 0;

        public void RefreshPhases(PredictedIdentity item)
        {
            int index = IndexOf(item);
            if (index >= 0)
            {
                _phases[index] = item.simulationPhases;
                byte oldExtra = _extraPhases[index];
                byte newExtra = item.extraPhases;
                _extraPhases[index] = newExtra;
                bool hadPrep = (oldExtra & PredictedIdentity.PrepareInputPhase) != 0;
                bool hasPrep = (newExtra & PredictedIdentity.PrepareInputPhase) != 0;
                if (hadPrep != hasPrep)
                    _prepareInputCount += hasPrep ? 1 : -1;
            }
        }

        public void Add(PredictedIdentity item) => Insert(_count, item);

        public void Insert(int index, PredictedIdentity item)
        {
            if ((uint)index > (uint)_count)
                throw new ArgumentOutOfRangeException(nameof(index));
            if (_count == _items.Length)
            {
                Array.Resize(ref _items, _items.Length * 2);
                Array.Resize(ref _phases, _items.Length);
                Array.Resize(ref _extraPhases, _items.Length);
            }
            if (index < _count)
            {
                Array.Copy(_items, index, _items, index + 1, _count - index);
                Array.Copy(_phases, index, _phases, index + 1, _count - index);
                Array.Copy(_extraPhases, index, _extraPhases, index + 1, _count - index);
            }
            _items[index] = item;
            _phases[index] = item ? item.simulationPhases : PredictedIdentity.AllSimulationPhases;
            byte extra = item ? item.extraPhases : PredictedIdentity.AllExtraPhases;
            _extraPhases[index] = extra;
            if ((extra & PredictedIdentity.PrepareInputPhase) != 0)
                _prepareInputCount++;
            if (item && item.isEventHandler)
                _eventHandlers.Add(item);
            if (item && item.isDeterministic)
                _deterministicCount++;
            _count++;
            revision++;
        }

        public void RemoveAt(int index)
        {
            if ((uint)index >= (uint)_count)
                throw new ArgumentOutOfRangeException(nameof(index));
            var removed = _items[index];
            if ((_extraPhases[index] & PredictedIdentity.PrepareInputPhase) != 0)
                _prepareInputCount--;
            if (removed && removed.isEventHandler)
                _eventHandlers.Remove(removed);
            if (removed && removed.isDeterministic)
                _deterministicCount--;
            _count--;
            if (index < _count)
            {
                Array.Copy(_items, index + 1, _items, index, _count - index);
                Array.Copy(_phases, index + 1, _phases, index, _count - index);
                Array.Copy(_extraPhases, index + 1, _extraPhases, index, _count - index);
            }
            _items[_count] = null;
            revision++;
        }

        public bool Remove(PredictedIdentity item)
        {
            int index = IndexOf(item);
            if (index < 0)
                return false;
            RemoveAt(index);
            return true;
        }

        public int IndexOf(PredictedIdentity item) => Array.IndexOf(_items, item, 0, _count);

        public bool Contains(PredictedIdentity item) => IndexOf(item) >= 0;

        public void Reverse()
        {
            Array.Reverse(_items, 0, _count);
            Array.Reverse(_phases, 0, _count);
            Array.Reverse(_extraPhases, 0, _count);
            _eventHandlers.Reverse();
            revision++;
        }

        public void Clear()
        {
            Array.Clear(_items, 0, _count);
            _eventHandlers.Clear();
            _prepareInputCount = 0;
            _deterministicCount = 0;
            _count = 0;
            revision++;
        }

        public IEnumerator<PredictedIdentity> GetEnumerator()
        {
            for (var i = 0; i < _count; i++)
                yield return _items[i];
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
