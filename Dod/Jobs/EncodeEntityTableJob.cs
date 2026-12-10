using ECSave.Codec.Format;
using ECSave.Dod.Store;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;

namespace ECSave.Dod.Jobs
{
    [BurstCompile]
    internal unsafe struct EncodeEntityTableJob : IJob
    {
        [ReadOnly] internal EntityTable Table;
        [WriteOnly] internal NativeArray<byte> Payload;

        public void Execute()
        {
            byte* output = (byte*)Payload.GetUnsafePtr();
            int count = Table.Exists.Length;
            EntityTableFormat.WriteHeader(output, (uint)count, (uint)Table.PiCount);
            byte* row = output + EntityTableFormat.HeaderSize;
            for (int index = 0; index < count; index++)
            {
                var id = new StoredPersistentId((StoredPersistentIdKind)Table.Kind[index], Table.IdentityType[index],
                    Table.Low[index], Table.High[index]);
                row += EntityTableFormat.WriteRow(row, in id, Table.LogicalEntityId[index], Table.Exists[index], Table.StateMarker[index]);
            }
        }
    }
}
