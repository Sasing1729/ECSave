using System.Collections.Generic;
using ECSave;

namespace ECSave.Application.Diagnostics
{
    /// <summary>Append-only diagnostics accumulator scoped to one save or load operation.</summary>
    internal sealed class DiagnosticsCollector : IDiagnosticsSink
    {
        private readonly List<WarningItem> _warnings = new List<WarningItem>();
        private readonly List<DiagnosticItem> _diagnostics = new List<DiagnosticItem>();

        public void AddWarning(in WarningItem warning) => _warnings.Add(warning);
        public void AddDiagnostic(in DiagnosticItem diagnostic)
        {
            if (diagnostic.Code == DiagnosticCode.ChunkComponentRollbackLimit)
                foreach (var existing in _diagnostics)
                    if (existing.Code == diagnostic.Code && existing.Target.Name == diagnostic.Target.Name) return;
            _diagnostics.Add(diagnostic);
        }

        public void AddUnresolvedReferenceOverflow(int omittedCount)
        {
            if (omittedCount <= 0) return;
            _warnings.Add(new WarningItem(WarningCode.UnresolvedEntityReference, WarningSeverity.RecommendedFix,
                omittedCount + " additional unresolved entity reference warning detail(s) were omitted because the per-load detail limit was reached.",
                "Entity references", "Review the recorded unresolved entity reference warnings."));
        }

        public WarningItem[] GetWarnings() => _warnings.ToArray();
        public DiagnosticItem[] GetDiagnostics() => _diagnostics.ToArray();
    }
}
