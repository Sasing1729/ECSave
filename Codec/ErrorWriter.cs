using Unity.Collections.LowLevel.Unsafe;
using ECSave;
using ECSave.Codec.Store;

namespace ECSave.Codec
{
    /// <summary>Restricted append-only access to an operation's bounded error buffer.</summary>
    public unsafe struct ErrorWriter
    {
        [NativeDisableUnsafePtrRestriction]
        private ErrorBuffer* _buffer;

        internal ErrorWriter(ErrorBuffer* buffer) { _buffer = buffer; }

        public void Push(StoredErrorCode code, int typeIndex = -1, int sectionIndex = -1,
            int fieldIndex = -1, long itemIndex = -1, long detail = 0)
        {
            if (_buffer == null) return;
            var record = new ErrorRecord
            {
                Code = (ushort)code,
                Flags = 0,
                TypeIndex = typeIndex,
                SectionIndex = sectionIndex,
                FieldIndex = fieldIndex,
                ItemIndex = itemIndex,
                Detail = detail,
            };
            _buffer->TryWrite(record);
        }
    }

    /// <summary>Restricted append-only access to per-field fixed-value repair counters.</summary>
    public unsafe struct RepairWriter
    {
        [NativeDisableUnsafePtrRestriction]
        private RepairBuffer* _buffer;

        internal RepairWriter(RepairBuffer* buffer) { _buffer = buffer; }

        public void Push(int typeIndex, int fieldIndex)
        {
            if (_buffer != null) _buffer->TryIncrement(typeIndex, fieldIndex);
        }
    }
}
