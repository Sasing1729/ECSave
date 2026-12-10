using System;
using ECSave;

namespace ECSave.Application.Pipeline
{
    /// <summary>Expected pipeline failure carrying the stable contract error code.</summary>
    internal sealed class PipelineFailureException : Exception
    {
        public StoredErrorCode ErrorCode { get; }

        public PipelineFailureException(StoredErrorCode errorCode)
            : base(errorCode.ToString())
        {
            ErrorCode = errorCode;
        }
    }
}
