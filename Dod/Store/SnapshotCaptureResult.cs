namespace ECSave
{
    public enum SnapshotPublicationStatus : byte
    {
        NotScheduled,
        Succeeded,
        Failed
    }

    public readonly struct SnapshotPublicationResult
    {
        private readonly StoredErrorCode _errorCode;

        public SnapshotPublicationStatus Status { get; }
        public StoredErrorCode? ErrorCode => Status == SnapshotPublicationStatus.Failed ? _errorCode : (StoredErrorCode?)null;

        internal SnapshotPublicationResult(SnapshotPublicationStatus status, StoredErrorCode errorCode = default)
        {
            Status = status;
            _errorCode = errorCode;
        }
    }
}
