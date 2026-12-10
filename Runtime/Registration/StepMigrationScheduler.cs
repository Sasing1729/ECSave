using System;
using System.Collections.Generic;
using ECSave.Codec;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;

namespace ECSave.Registration
{
    public interface IStepMigrationScheduler
    {
        IReadOnlyList<string> SourceFieldPaths { get; }
        IReadOnlyList<string> DestinationFieldPaths { get; }
        JobHandle Schedule(in StepMigrationWork work, JobHandle dependency);
    }

    public readonly struct StepMigrationWork
    {
        [ReadOnly] public readonly NativeArray<byte> Source;
        [WriteOnly] public readonly NativeArray<byte> Destination;
        public readonly int Count;
        public readonly FixedTypeRepairMode RepairMode;
        private readonly ErrorWriter _errors;
        private readonly RepairWriter _repairs;

        internal StepMigrationWork(NativeArray<byte> source, NativeArray<byte> destination, int count,
            FixedTypeRepairMode repairMode, ErrorWriter errors, RepairWriter repairs)
        {
            Source = source;
            Destination = destination;
            Count = count;
            RepairMode = repairMode;
            _errors = errors;
            _repairs = repairs;
        }

        public unsafe byte* GetSourceRow(int row, int stride) =>
            (byte*)Source.GetUnsafeReadOnlyPtr() + (long)row * stride;

        public unsafe byte* GetDestinationRow(int row, int stride) =>
            (byte*)Destination.GetUnsafePtr() + (long)row * stride;

        public void ReportInvalidSource(int field, int row) =>
            _errors.Push(StoredErrorCode.FixedValueInvalid, fieldIndex: field, itemIndex: row);

        public void ReportInvalidDestination(int field, int row) =>
            _errors.Push(StoredErrorCode.FixedValueInvalid, fieldIndex: field, itemIndex: row, detail: 1);

        public void ReportRepair(int field) => _repairs.Push(0, field);
    }

    internal readonly struct RegisteredStepMigration
    {
        internal readonly Type LogicalType;
        internal readonly Bytes16 From, To;
        internal readonly IStepMigrationScheduler Scheduler;

        internal RegisteredStepMigration(Type logicalType, Bytes16 from, Bytes16 to, IStepMigrationScheduler scheduler)
        {
            LogicalType = logicalType;
            From = from;
            To = to;
            Scheduler = scheduler;
        }
    }
}
