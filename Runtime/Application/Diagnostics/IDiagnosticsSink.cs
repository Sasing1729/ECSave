using ECSave;

namespace ECSave.Application.Diagnostics
{
    /// <summary>Append-only sink for warnings and diagnostics produced by one operation.</summary>
    internal interface IDiagnosticsSink
    {
        void AddWarning(in WarningItem warning);
        void AddDiagnostic(in DiagnosticItem diagnostic);
    }
}
