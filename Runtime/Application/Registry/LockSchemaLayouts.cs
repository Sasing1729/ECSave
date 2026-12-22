using System;
using System.Collections.Generic;

namespace ECSave.Application.Registry
{
    internal readonly struct CurrentSchemaLayout
    {
        internal readonly ulong TypeKey;
        internal readonly Bytes16 SchemaHash;
        internal readonly TypeKind Kind;

        internal CurrentSchemaLayout(ulong typeKey, Bytes16 schemaHash, TypeKind kind)
        {
            TypeKey = typeKey;
            SchemaHash = schemaHash;
            Kind = kind;
        }
    }

    internal readonly struct HistoricalSchemaLayout
    {
        internal readonly ulong TypeKey;
        internal readonly Bytes16 SchemaHash;
        internal readonly uint ElementSize;
        internal readonly int RefStart;
        internal readonly int RefCount;

        internal HistoricalSchemaLayout(ulong typeKey, Bytes16 schemaHash, uint elementSize, int refStart, int refCount)
        {
            TypeKey = typeKey;
            SchemaHash = schemaHash;
            ElementSize = elementSize;
            RefStart = refStart;
            RefCount = refCount;
        }

        internal int CompareKey(ulong typeKey, Bytes16 schemaHash)
        {
            int key = TypeKey.CompareTo(typeKey);
            if (key != 0) return key;
            int low = SchemaHash.Low.CompareTo(schemaHash.Low);
            return low != 0 ? low : SchemaHash.High.CompareTo(schemaHash.High);
        }
    }

    /// <summary>Historical layout data compiled into the Runtime assembly by the schema tool.</summary>
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
    internal sealed partial class LockSchemaLayouts
    {
        private readonly HistoricalSchemaLayout[] _layouts;
        private readonly uint[] _refOffsets;
        private readonly ulong[] _archivedTypeKeys;
        private readonly IReadOnlyDictionary<Bytes16, CurrentSchemaLayout> _currentTypes;
        private readonly IReadOnlyDictionary<Bytes16, ulong> _identityTypes;
        internal readonly LockMigrationPlan[] MigrationPlans;
        internal readonly LegacySingletonApproval[] LegacySingletonApprovals;
        internal readonly SingletonConditionApproval[] SingletonConditionApprovals;

        internal static LockSchemaLayouts Generated { get; } = ReadGenerated();

        internal LockSchemaLayouts(HistoricalSchemaLayout[] layouts, uint[] refOffsets, ulong[] archivedTypeKeys,
            IReadOnlyDictionary<Bytes16, CurrentSchemaLayout> currentTypes = null,
            IReadOnlyDictionary<Bytes16, ulong> identityTypes = null,
            LockMigrationPlan[] migrationPlans = null, LegacySingletonApproval[] legacySingletonApprovals = null,
            SingletonConditionApproval[] singletonConditionApprovals = null)
        {
            _layouts = layouts;
            _refOffsets = refOffsets;
            _archivedTypeKeys = archivedTypeKeys;
            _currentTypes = currentTypes ?? new Dictionary<Bytes16, CurrentSchemaLayout>();
            _identityTypes = identityTypes ?? new Dictionary<Bytes16, ulong>();
            MigrationPlans = migrationPlans ?? Array.Empty<LockMigrationPlan>();
            LegacySingletonApprovals = legacySingletonApprovals == null ? Array.Empty<LegacySingletonApproval>() :
                (LegacySingletonApproval[])legacySingletonApprovals.Clone();
            SingletonConditionApprovals = singletonConditionApprovals == null ? Array.Empty<SingletonConditionApproval>() :
                (SingletonConditionApproval[])singletonConditionApprovals.Clone();
        }

        internal bool TryGetIdentity(Bytes16 fullNameHash, out ulong typeKey) => _identityTypes.TryGetValue(fullNameHash, out typeKey);

        private static LockSchemaLayouts ReadGenerated()
        {
            LockSchemaLayouts generated = null;
            Populate(ref generated);
            return generated ?? new LockSchemaLayouts(Array.Empty<HistoricalSchemaLayout>(), Array.Empty<uint>(), Array.Empty<ulong>());
        }

        static partial void Populate(ref LockSchemaLayouts layouts);

        internal bool IsArchived(ulong typeKey) => Array.BinarySearch(_archivedTypeKeys, typeKey) >= 0;

        internal bool TryGetCurrent(Bytes16 fullNameHash, out CurrentSchemaLayout layout) => _currentTypes.TryGetValue(fullNameHash, out layout);

        internal bool TryGet(ulong typeKey, Bytes16 schemaHash, out HistoricalSchemaLayout layout)
        {
            int low = 0;
            int high = _layouts.Length - 1;
            while (low <= high)
            {
                int middle = low + ((high - low) >> 1);
                var candidate = _layouts[middle];
                int order = candidate.CompareKey(typeKey, schemaHash);
                if (order == 0)
                {
                    layout = candidate;
                    return true;
                }
                if (order < 0) low = middle + 1;
                else high = middle - 1;
            }
            layout = default;
            return false;
        }

        internal ReadOnlySpan<uint> GetRefOffsets(in HistoricalSchemaLayout layout) =>
            new ReadOnlySpan<uint>(_refOffsets, layout.RefStart, layout.RefCount);
    }
}
