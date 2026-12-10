namespace ECSave
{
    public enum SnapshotCaptureStatus : byte
    {
        NotScheduled = (byte)SnapshotPublicationStatus.NotScheduled,
        Succeeded = (byte)SnapshotPublicationStatus.Succeeded,
        Failed = (byte)SnapshotPublicationStatus.Failed
    }

    public readonly struct SnapshotCaptureResult
    {
        private readonly SnapshotPublicationResult _publication;
        internal SnapshotCaptureResult(SnapshotPublicationResult publication) => _publication = publication;

        public SnapshotCaptureStatus Status => (SnapshotCaptureStatus)_publication.Status;
        public ErrorCode? ErrorCode => (ErrorCode?)_publication.ErrorCode;
    }
}
