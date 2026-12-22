using System;
using ECSave.Codec.Format;
using Unity.Collections;

namespace ECSave.Dod.Store
{
    internal unsafe interface IPiHasher
    {
        void Hash128(byte* data, int length, out ulong low, out ulong high);
    }

    internal enum PiAllocationMode : byte
    {
        NonDeterministic = 0,
        Seed = 1,
        Sequence = 2,
    }

    internal struct PiAllocator<THasher> where THasher : struct, IPiHasher
    {
        private THasher _hasher;
        private PiAllocationMode _mode;
        private ulong _value;
        private ulong _counter;

        public PiAllocationMode Mode => _mode;
        public ulong Counter => _counter;

        public static PiAllocator<THasher> NonDeterministic()
        {
            return new PiAllocator<THasher> { _hasher = default, _mode = PiAllocationMode.NonDeterministic };
        }

        public static PiAllocator<THasher> Seed(ulong seed)
        {
            return new PiAllocator<THasher> { _hasher = default, _mode = PiAllocationMode.Seed, _value = seed };
        }

        public static PiAllocator<THasher> Sequence(ulong start)
        {
            return new PiAllocator<THasher> { _hasher = default, _mode = PiAllocationMode.Sequence, _value = start };
        }

        public StoredPersistentId Next(in PiStore store, NativeParallelHashSet<StoredPersistentId>.ReadOnly reserved = default)
        {
            while (true)
            {
                StoredPersistentId id = Make();
                if (!store.Contains(id) && (!reserved.IsCreated || !reserved.Contains(id))) return id;
            }
        }

        private unsafe StoredPersistentId Make()
        {
            ulong low, high;
            switch (_mode)
            {
                case PiAllocationMode.Seed:
                {
                    byte* buffer = stackalloc byte[16];
                    CanonicalFormat.WriteU64(buffer, _value);
                    CanonicalFormat.WriteU64(buffer + 8, _counter);
                    _hasher.Hash128(buffer, 16, out low, out high);
                    _counter++;
                    break;
                }
                case PiAllocationMode.Sequence:
                    unchecked { low = _value + _counter; }
                    high = 0;
                    _counter++;
                    break;
                default:
                {
                    byte[] guid = Guid.NewGuid().ToByteArray();
                    fixed (byte* p = guid)
                    {
                        low = CanonicalFormat.ReadU64(p);
                        high = CanonicalFormat.ReadU64(p + 8);
                    }
                    break;
                }
            }
            return new StoredPersistentId(StoredPersistentIdKind.AutoAssigned, 0, low, high);
        }
    }
}
