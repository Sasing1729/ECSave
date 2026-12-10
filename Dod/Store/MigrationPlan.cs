using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Burst;
using Unity.Jobs;
using ECSave;
using ECSave.Codec.Format;

namespace ECSave.Dod.Store
{
    /// <summary>Operations used by the layer 1 and layer 2 migration kernel.</summary>
    internal enum MigrationOpKind : byte
    {
        Copy = 0,
        ZeroFill = 1,
        ConstFill = 2,
        Widen = 3,
        Skip = 4,
    }

    /// <summary>One compact migration instruction. Widen stores its canonical source and destination codes.</summary>
    internal struct MigrationOp
    {
        public byte Kind;
        public ushort SrcOffset;
        public ushort DstOffset;
        public ushort Size;
        public ushort ConstIndex;
        public byte SrcCode;
        public byte DstCode;

        public MigrationOpKind Operation => (MigrationOpKind)Kind;
    }

    /// <summary>Immutable per-generation layout conversion, stored in persistent native arrays.</summary>
    internal struct MigrationPlan
    {
        public ulong TypeKey;
        public Bytes16 FromSchemaHash;
        public Bytes16 ToSchemaHash;
        public int SrcStride;
        public int DstStride;
        public int OpStart;
        public int OpCount;
        public bool RequiresStep;
    }

    /// <summary>Read-only view of the migration data emitted by the schema tool.</summary>
    internal readonly struct MigrationPlanTableView
    {
        public readonly NativeArray<MigrationPlan>.ReadOnly Plans;
        public readonly NativeArray<MigrationOp>.ReadOnly Ops;
        public readonly NativeArray<byte>.ReadOnly Constants;

        public MigrationPlanTableView(
            NativeArray<MigrationPlan>.ReadOnly plans,
            NativeArray<MigrationOp>.ReadOnly ops,
            NativeArray<byte>.ReadOnly constants)
        {
            Plans = plans;
            Ops = ops;
            Constants = constants;
        }

        public int Count => Plans.Length;

        /// <summary>Builds a unique, ordered chain of verified schema transitions.</summary>
        public bool TryBuildChain(ulong typeKey, Bytes16 from, Bytes16 to, NativeList<int> planIndices)
        {
            if (!planIndices.IsCreated || typeKey == 0) return false;
            planIndices.Clear();
            if (from == to) return true;

            Bytes16 current = from;
            for (int depth = 0; depth < Plans.Length; depth++)
            {
                int match = -1;
                for (int i = 0; i < Plans.Length; i++)
                {
                    MigrationPlan candidate = Plans[i];
                    if (candidate.TypeKey != typeKey || candidate.FromSchemaHash != current) continue;
                    if (match >= 0) { planIndices.Clear(); return false; }
                    match = i;
                }

                if (match < 0) { planIndices.Clear(); return false; }
                MigrationPlan plan = Plans[match];
                if (!MigrationPlanValidator.IsValid(plan, Ops, Constants) || plan.ToSchemaHash == current)
                {
                    planIndices.Clear();
                    return false;
                }

                planIndices.Add(match);
                current = plan.ToSchemaHash;
                if (current == to) return true;
            }

            planIndices.Clear();
            return false;
        }
    }

    /// <summary>Builds an operation stream and folds adjacent byte copies together.</summary>
    internal static class MigrationOpBuilder
    {
        public static bool TryAppend(NativeList<MigrationOp> operations, MigrationOp operation)
        {
            if (operations.IsCreated == false || !IsValid(operation)) return false;

            if (operation.Operation == MigrationOpKind.Copy && operations.Length > 0)
            {
                int lastIndex = operations.Length - 1;
                MigrationOp previous = operations[lastIndex];
                int combinedSize = previous.Size + operation.Size;
                if (previous.Operation == MigrationOpKind.Copy &&
                    previous.SrcOffset + previous.Size == operation.SrcOffset &&
                    previous.DstOffset + previous.Size == operation.DstOffset &&
                    combinedSize <= ushort.MaxValue)
                {
                    previous.Size = (ushort)combinedSize;
                    operations[lastIndex] = previous;
                    return true;
                }
            }

            operations.Add(operation);
            return true;
        }

        private static bool IsValid(MigrationOp operation)
        {
            if ((byte)operation.Operation != operation.Kind) return false;
            switch (operation.Operation)
            {
                case MigrationOpKind.Copy:
                    return operation.Size > 0 && operation.SrcCode == 0 && operation.DstCode == 0 && operation.ConstIndex == 0;
                case MigrationOpKind.ZeroFill:
                    return operation.Size > 0 && operation.SrcCode == 0 && operation.DstCode == 0 && operation.ConstIndex == 0;
                case MigrationOpKind.ConstFill:
                    return operation.Size > 0 && operation.SrcCode == 0 && operation.DstCode == 0;
                case MigrationOpKind.Widen:
                    return operation.Size == 0 && operation.ConstIndex == 0 &&
                        MigrationConversion.IsSupported(operation.SrcCode, operation.DstCode);
                case MigrationOpKind.Skip:
                    return operation.Size == 0 && operation.SrcCode == 0 && operation.DstCode == 0 && operation.ConstIndex == 0;
                default:
                    return false;
            }
        }
    }

    /// <summary>Checks a generated migration plan before it is admitted to the runtime table.</summary>
    internal static class MigrationPlanValidator
    {
        public static bool IsValid(in MigrationPlan plan, NativeArray<MigrationOp>.ReadOnly operations,
            NativeArray<byte>.ReadOnly constants)
        {
            if (plan.TypeKey == 0 || plan.FromSchemaHash == plan.ToSchemaHash ||
                plan.SrcStride < 0 || plan.DstStride < 0 ||
                plan.OpStart < 0 || plan.OpCount < 0 || plan.OpStart > operations.Length - plan.OpCount)
                return false;
            if (plan.RequiresStep) return plan.OpCount == 0;

            for (int i = 0; i < plan.OpCount; i++)
            {
                MigrationOp op = operations[plan.OpStart + i];
                if ((byte)op.Operation != op.Kind) return false;
                switch (op.Operation)
                {
                    case MigrationOpKind.Copy:
                        if (op.Size == 0 || op.ConstIndex != 0 || op.SrcCode != 0 || op.DstCode != 0 ||
                            !InBounds(op.SrcOffset, op.Size, plan.SrcStride) ||
                            !InBounds(op.DstOffset, op.Size, plan.DstStride)) return false;
                        break;
                    case MigrationOpKind.ZeroFill:
                        if (op.Size == 0 || op.ConstIndex != 0 || op.SrcCode != 0 || op.DstCode != 0 ||
                            !InBounds(op.DstOffset, op.Size, plan.DstStride)) return false;
                        break;
                    case MigrationOpKind.ConstFill:
                        if (op.Size == 0 || op.SrcCode != 0 || op.DstCode != 0 ||
                            !InBounds(op.DstOffset, op.Size, plan.DstStride) ||
                            op.ConstIndex > constants.Length - op.Size) return false;
                        break;
                    case MigrationOpKind.Widen:
                    {
                        int sourceSize = MigrationConversion.SizeOf(op.SrcCode);
                        int destinationSize = MigrationConversion.SizeOf(op.DstCode);
                        if (op.Size != 0 || op.ConstIndex != 0 || sourceSize == 0 || destinationSize == 0 ||
                            !MigrationConversion.IsSupported(op.SrcCode, op.DstCode) ||
                            !InBounds(op.SrcOffset, sourceSize, plan.SrcStride) ||
                            !InBounds(op.DstOffset, destinationSize, plan.DstStride)) return false;
                        break;
                    }
                    case MigrationOpKind.Skip:
                        if (op.Size != 0 || op.ConstIndex != 0 || op.SrcCode != 0 || op.DstCode != 0) return false;
                        break;
                    default:
                        return false;
                }
            }
            return true;
        }

        private static bool InBounds(int offset, int size, int length)
        {
            return offset >= 0 && size >= 0 && offset <= length - size;
        }
    }

    /// <summary>Applies one verified layer 1/layer 2 plan to canonical rows.</summary>
    [BurstCompile]
    internal unsafe struct MigrateSectionJob : IJobParallelFor
    {
        [ReadOnly] public NativeArray<byte> Source;
        [WriteOnly] public NativeArray<byte> Destination;
        [ReadOnly] public NativeArray<MigrationOp>.ReadOnly Operations;
        [ReadOnly] public NativeArray<byte>.ReadOnly Constants;
        public int Count;
        public int SourceStride;
        public int DestinationStride;
        public int OpStart;
        public int OpCount;

        public void Execute(int index)
        {
            if ((uint)index >= (uint)Count) return;
            byte* sourceBase = (byte*)NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(Source) + (long)index * SourceStride;
            byte* destinationBase = (byte*)NativeArrayUnsafeUtility.GetUnsafePtr(Destination) + (long)index * DestinationStride;
            CanonicalFormat.ZeroFill(destinationBase, DestinationStride);

            for (int i = 0; i < OpCount; i++)
            {
                MigrationOp op = Operations[OpStart + i];
                switch (op.Operation)
                {
                    case MigrationOpKind.Copy:
                        CanonicalFormat.CopyBlock(destinationBase + op.DstOffset, sourceBase + op.SrcOffset, op.Size);
                        break;
                    case MigrationOpKind.ZeroFill:
                        CanonicalFormat.ZeroFill(destinationBase + op.DstOffset, op.Size);
                        break;
                    case MigrationOpKind.ConstFill:
                        for (int byteIndex = 0; byteIndex < op.Size; byteIndex++)
                            destinationBase[op.DstOffset + byteIndex] = Constants[op.ConstIndex + byteIndex];
                        break;
                    case MigrationOpKind.Widen:
                        MigrationConversion.TryConvert(sourceBase + op.SrcOffset, destinationBase + op.DstOffset,
                            op.SrcCode, op.DstCode);
                        break;
                }
            }
        }
    }
}
