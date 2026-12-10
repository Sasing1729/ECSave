using System;
using System.Collections.Generic;
using ECSave.Application.Execution;
using ECSave.Codec.Store;
using ECSave.Dod.Store;

namespace ECSave.Application.Registry
{
    internal readonly struct LockMigrationOperation
    {
        internal readonly ushort SourceOffset, DestinationOffset, Size;
        internal readonly bool FillWithZero;
        internal readonly byte[] Constant;
        internal readonly byte SourceCode, DestinationCode;

        internal LockMigrationOperation(ushort sourceOffset, ushort destinationOffset, ushort size, bool fillWithZero)
        {
            SourceOffset = sourceOffset;
            DestinationOffset = destinationOffset;
            Size = size;
            FillWithZero = fillWithZero;
            Constant = null;
            SourceCode = DestinationCode = 0;
        }

        internal LockMigrationOperation(ushort destinationOffset, byte[] constant)
        {
            SourceOffset = 0;
            DestinationOffset = destinationOffset;
            Size = checked((ushort)constant.Length);
            FillWithZero = false;
            Constant = constant;
            SourceCode = DestinationCode = 0;
        }

        internal LockMigrationOperation(ushort sourceOffset, ushort destinationOffset, byte sourceCode, byte destinationCode)
        {
            SourceOffset = sourceOffset;
            DestinationOffset = destinationOffset;
            Size = 0;
            FillWithZero = false;
            Constant = null;
            SourceCode = sourceCode;
            DestinationCode = destinationCode;
        }

        internal static bool SupportsWidening(FieldCode source, FieldCode destination) =>
            MigrationConversion.IsSupported((byte)source, (byte)destination);

        internal MigrationOp ToJobOperation(ushort constantIndex) => new MigrationOp
        {
            Kind = (byte)(SourceCode != 0 ? MigrationOpKind.Widen : Constant != null ? MigrationOpKind.ConstFill :
                FillWithZero ? MigrationOpKind.ZeroFill : MigrationOpKind.Copy),
            SrcOffset = SourceOffset, DstOffset = DestinationOffset, Size = Size,
            ConstIndex = constantIndex, SrcCode = SourceCode, DstCode = DestinationCode,
        };
    }

    internal sealed class LockMigrationPlan
    {
        internal readonly ulong TypeKey;
        internal readonly Bytes16 From, To;
        internal readonly int SourceStride, DestinationStride;
        internal readonly LockMigrationOperation[] Operations;
        internal readonly bool RequiresStep;

        internal LockMigrationPlan(ulong typeKey, Bytes16 from, Bytes16 to,
            int sourceStride, int destinationStride, LockMigrationOperation[] operations)
            : this(typeKey, from, to, sourceStride, destinationStride, operations, false)
        {
        }

        internal static LockMigrationPlan Step(ulong typeKey, Bytes16 from, Bytes16 to, int sourceStride, int destinationStride) =>
            new LockMigrationPlan(typeKey, from, to, sourceStride, destinationStride, Array.Empty<LockMigrationOperation>(), true);

        private LockMigrationPlan(ulong typeKey, Bytes16 from, Bytes16 to,
            int sourceStride, int destinationStride, LockMigrationOperation[] operations, bool requiresStep)
        {
            TypeKey = typeKey;
            From = from;
            To = to;
            SourceStride = sourceStride;
            DestinationStride = destinationStride;
            Operations = operations;
            RequiresStep = requiresStep;
        }

        internal static MigrationPlanTableView Compile(LockMigrationPlan[] layouts, TypeDescriptor[] types, BufferScope buffers)
        {
            if (layouts.Length == 0 || types.Length == 0) return default;
            var keys = new HashSet<ulong>();
            foreach (var type in types) keys.Add(type.TypeKey);
            var plans = buffers.AllocateList<MigrationPlan>();
            var operations = buffers.AllocateList<MigrationOp>();
            var constants = buffers.AllocateList<byte>();
            var seen = new HashSet<(ulong, Bytes16)>();
            foreach (var layout in layouts)
            {
                if (!keys.Contains(layout.TypeKey)) continue;
                if (!seen.Add((layout.TypeKey, layout.From)))
                    throw new InvalidOperationException($"Multiple generated migrations start at the same schema for TypeKey {layout.TypeKey}.");

                var plan = new MigrationPlan
                {
                    TypeKey = layout.TypeKey, FromSchemaHash = layout.From, ToSchemaHash = layout.To,
                    SrcStride = layout.SourceStride, DstStride = layout.DestinationStride,
                    OpStart = operations.Length, OpCount = layout.Operations.Length,
                    RequiresStep = layout.RequiresStep,
                };
                foreach (var operation in layout.Operations)
                {
                    ushort index = 0;
                    if (operation.Constant != null)
                    {
                        if (constants.Length > ushort.MaxValue)
                            throw new InvalidOperationException("The generated migration constant table exceeds its addressable range.");
                        index = (ushort)constants.Length;
                        foreach (byte value in operation.Constant) constants.Add(value);
                    }
                    operations.Add(operation.ToJobOperation(index));
                }
                if (!MigrationPlanValidator.IsValid(plan, operations.AsArray().AsReadOnly(), constants.AsArray().AsReadOnly()))
                    throw new InvalidOperationException($"The generated migration plan is invalid for TypeKey {layout.TypeKey}. Run schema update.");
                plans.Add(plan);
            }

            return new MigrationPlanTableView(plans.AsArray().AsReadOnly(), operations.AsArray().AsReadOnly(), constants.AsArray().AsReadOnly());
        }
    }
}
