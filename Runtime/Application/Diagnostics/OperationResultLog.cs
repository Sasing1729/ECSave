using System.Collections.Generic;
using UnityEngine;

namespace ECSave.Application.Diagnostics
{
    internal sealed class OperationResultLog
    {
        private readonly ILogSink _sink;
        private readonly bool _warningsEnabled;
        private readonly bool _failuresEnabled;

        internal OperationResultLog(ILogSink sink, bool warningsEnabled, bool failuresEnabled)
        {
            _sink = sink ?? UnityLogSink.Instance;
            _warningsEnabled = warningsEnabled;
            _failuresEnabled = failuresEnabled;
        }

        internal void Write(SerializeResult result) => Write("Save", result.Kind, result.FailureKind, result.Warnings, result.Diagnostics);

        internal void Write(LoadResult result) => Write("Load", result.Kind, result.FailureKind, result.Warnings, result.Diagnostics);

        private void Write(string operation, ResultKind kind, FailureKind? failure,
            IReadOnlyList<WarningItem> warnings, IReadOnlyList<DiagnosticItem> diagnostics)
        {
            if (_warningsEnabled)
                foreach (var warning in warnings)
                    WriteSafely(LogLevel.Warning, $"[ECSave {operation}] {warning.Code} {warning.Message} {warning.Remedy}".TrimEnd());

            if (!_failuresEnabled || (kind != ResultKind.Failure && kind != ResultKind.RollbackFailure)) return;
            WriteSafely(LogLevel.Error, $"[ECSave {operation}] {kind} ({failure})");
            foreach (var diagnostic in diagnostics)
                WriteSafely(LogLevel.Error, $"[ECSave {operation}] {diagnostic.Code} {diagnostic.Message} {diagnostic.Remedy}".TrimEnd());
        }

        private void WriteSafely(LogLevel level, string message)
        {
            try { _sink.Write(level, message); }
            catch { }
        }

        [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
        private sealed class UnityLogSink : ILogSink
        {
            internal static readonly UnityLogSink Instance = new UnityLogSink();

            public void Write(LogLevel level, string message)
            {
                if (level == LogLevel.Warning) Debug.LogWarning(message);
                else Debug.LogError(message);
            }
        }
    }
}
