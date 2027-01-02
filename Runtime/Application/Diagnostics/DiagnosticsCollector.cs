using System.Collections.Generic;
using ECSave;

namespace ECSave.Application.Diagnostics
{
    /// <summary>Append-only diagnostics accumulator scoped to one save or load operation.</summary>
    internal sealed class DiagnosticsCollector : IDiagnosticsSink
    {
        private List<WarningItem> _warnings;
        private List<DiagnosticItem> _diagnostics;

        public void AddWarning(in WarningItem warning)
        {
            if (_warnings == null) _warnings = new List<WarningItem>();
            _warnings.Add(warning);
        }

        public void AddDiagnostic(in DiagnosticItem diagnostic)
        {
            if (_diagnostics == null) _diagnostics = new List<DiagnosticItem>();
            if (diagnostic.Code == DiagnosticCode.ChunkComponentRollbackLimit)
                foreach (var existing in _diagnostics)
                    if (existing.Code == diagnostic.Code && existing.Target.Name == diagnostic.Target.Name) return;
            _diagnostics.Add(diagnostic);
        }

        public void AddUnresolvedReferenceOverflow(int omittedCount)
        {
            if (omittedCount <= 0) return;
            AddWarning(new WarningItem(WarningCode.UnresolvedEntityReference, WarningSeverity.RecommendedFix,
                omittedCount + " additional unresolved entity reference warning detail(s) were omitted because the per-load detail limit was reached.",
                "Entity references", "Review the recorded unresolved entity reference warnings."));
        }

        public WarningItem[] GetWarnings() => _warnings == null ? System.Array.Empty<WarningItem>() : _warnings.ToArray();
        public DiagnosticItem[] GetDiagnostics() => _diagnostics == null ? System.Array.Empty<DiagnosticItem>() : _diagnostics.ToArray();
    }
}
