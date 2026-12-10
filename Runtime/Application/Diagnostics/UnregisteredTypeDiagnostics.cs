using System;
using System.Collections.Generic;
using ECSave.Dod.Store;
using ECSave.EcsGateway.Managed;
using Unity.Entities;

namespace ECSave.Application.Diagnostics
{
    internal static class UnregisteredTypeDiagnostics
    {
        internal static bool IsEnabled => UnityEngine.Application.isEditor || UnityEngine.Debug.isDebugBuild;

        internal static void Collect(EntityManager manager, in CompiledRegistryView registry,
            IReadOnlyCollection<Type> ignoredTypes, IDiagnosticsSink diagnostics, Func<Type, bool?> canRegister)
        {
            var candidates = EcsTypes.GetPresentDiagnosticTypeIndices(manager);
            foreach (var registration in registry.Types)
                candidates.Remove(registration.Kind == TypeKind.ChunkComponent
                    ? EcsTypes.GetChunkComponentQueryType(registration.TypeIndex).TypeIndex.Value
                    : registration.TypeIndex);

            var ignored = ignoredTypes == null ? new HashSet<Type>() : new HashSet<Type>(ignoredTypes);
            var eligible = new SortedSet<string>(StringComparer.Ordinal);
            bool incomplete = false;
            foreach (int index in candidates)
            {
                var type = EcsTypes.GetRuntimeType(index);
                if (EcsTypes.IsDiagnosticInfrastructureType(type) || ignored.Contains(type)) continue;
                var result = canRegister(type);
                if (result == true) eligible.Add(UnregisteredTypeCatalog.TypeKey(type));
                else if (!result.HasValue) incomplete = true;
            }

            foreach (string type in eligible)
                diagnostics.AddWarning(new WarningItem(WarningCode.UnregisteredTypeDetected, WarningSeverity.Info,
                    "A save-compatible component present in the World is unregistered.", type,
                    "Register the type or explicitly exclude it from detection."));
            if (incomplete)
                diagnostics.AddWarning(new WarningItem(WarningCode.UnregisteredTypeDetectionUnavailable, WarningSeverity.Info,
                    "The save eligibility of some World component types could not be determined.", "World",
                    "Check the development build diagnostics and rebuild the player."));
        }
    }
}
