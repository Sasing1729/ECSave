using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace ECSave.Editor
{
    internal static class AtomicFileReplacement
    {
        private const int UnableToRemoveReplaced = unchecked((int)0x80070497);
        private const int SharingViolation = unchecked((int)0x80070020);
        private const int LockViolation = unchecked((int)0x80070021);
        private const int AccessDenied = unchecked((int)0x80070005);
        private const int ReplacementAttempts = 4;
        private const uint MoveReplaceExisting = 1;

        internal static void Replace(string source, string destination, Action<string, string, string> replace = null)
        {
            try { ReplaceWithRetry(source, destination, replace ?? File.Replace); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                throw new IOException($"Could not replace '{destination}' (0x{error.HResult:X8}). {error.Message}", error);
            }
        }

        private static void ReplaceWithRetry(string source, string destination, Action<string, string, string> replace)
        {
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    try { replace(source, destination, null); }
                    catch (IOException error) when (error.HResult == UnableToRemoveReplaced &&
                        RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                    {
                        // This Windows error leaves both names available for a same-directory rename.
                        MoveOverExistingFile(source, destination);
                    }
                    return;
                }
                catch (Exception error) when (attempt < ReplacementAttempts && IsReplacementConflict(error))
                {
                    Thread.Sleep(25 * attempt);
                }
            }
        }

        private static bool IsReplacementConflict(Exception error) =>
            (error is IOException or UnauthorizedAccessException) &&
            (error.HResult is UnableToRemoveReplaced or SharingViolation or LockViolation or AccessDenied);

        private static void MoveOverExistingFile(string source, string destination)
        {
            if (MoveFileExW(Path.GetFullPath(source), Path.GetFullPath(destination), MoveReplaceExisting)) return;
            int error = Marshal.GetLastWin32Error();
            throw new IOException(new Win32Exception(error).Message, unchecked((int)0x80070000) | error);
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool MoveFileExW(string source, string destination, uint flags);

    }
}
