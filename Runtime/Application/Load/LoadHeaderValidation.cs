using System;
using ECSave.Application.Pipeline;
using ECSave.Dod.Validation;

namespace ECSave.Application.Load
{
    internal static class LoadHeaderValidation
    {
        internal static void RequireCompatible(in SaveDataView data, ushort gameDataVersion, ReadOnlySpan<byte> worldIdentityUtf8)
        {
            var header = data.Header;
            if (header.GameDataVersion > gameDataVersion)
                throw new PipelineFailureException(StoredErrorCode.NewerGameData);

            int length = header.WorldIdentityLength;
            if (length == 0) return;
            if (length != worldIdentityUtf8.Length)
                throw new PipelineFailureException(StoredErrorCode.WorldIdentityMismatch);

            for (int i = 0; i < length; i++)
                if (data.Bytes[header.WorldIdentityOffset + i] != worldIdentityUtf8[i])
                    throw new PipelineFailureException(StoredErrorCode.WorldIdentityMismatch);
        }
    }
}
