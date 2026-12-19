using System;
using ECSave;

namespace ECSave.Application.Pipeline
{
    /// <summary>Expected pipeline failure carrying the stable contract error code.</summary>
    internal sealed class PipelineFailureException : Exception
    {
        public StoredErrorCode ErrorCode { get; }

        public PipelineFailureException(StoredErrorCode errorCode, string message = null)
            : base(message ?? errorCode.ToString())
        {
            ErrorCode = errorCode;
        }
    }
}
