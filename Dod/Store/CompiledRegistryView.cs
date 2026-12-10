using Unity.Collections;
using ECSave.Codec.Store;

namespace ECSave.Dod.Store
{
    /// <summary>Non-owning read-only view over the compiled registry's native tables.</summary>
    internal readonly struct CompiledRegistryView
    {
        public readonly NativeArray<TypeDescriptor>.ReadOnly Types;
        public readonly NativeArray<FieldDescriptor>.ReadOnly Fields;
        public readonly NativeArray<EntityRefDescriptor>.ReadOnly Refs;
        public readonly NativeArray<FilterDescriptor>.ReadOnly Filters;
        public readonly NativeArray<int>.ReadOnly FilterTypeIndices;
        public readonly MigrationPlanTableView Migrations;

        public CompiledRegistryView(NativeArray<TypeDescriptor>.ReadOnly types,
            NativeArray<FieldDescriptor>.ReadOnly fields, NativeArray<EntityRefDescriptor>.ReadOnly refs,
            NativeArray<FilterDescriptor>.ReadOnly filters, NativeArray<int>.ReadOnly filterTypeIndices,
            MigrationPlanTableView migrations)
        {
            Types = types;
            Fields = fields;
            Refs = refs;
            Filters = filters;
            FilterTypeIndices = filterTypeIndices;
            Migrations = migrations;
        }

        public int TypeCount => Types.Length;

        public bool TryFindByTypeKey(ulong typeKey, out int typeIndex)
        {
            int low = 0;
            int high = Types.Length - 1;
            while (low <= high)
            {
                int middle = low + ((high - low) >> 1);
                ulong candidate = Types[middle].TypeKey;
                if (candidate == typeKey)
                {
                    typeIndex = middle;
                    return true;
                }
                if (candidate < typeKey) low = middle + 1;
                else high = middle - 1;
            }
            typeIndex = -1;
            return false;
        }
    }
}
