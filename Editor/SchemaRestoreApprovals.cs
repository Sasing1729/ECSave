using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using ECSave.Application.Registry;
using ECSave.Application.Load;
using ECSave.Model;
using ECSave.Registration;
using ECSave.Schema;
using UnityEditor;
using UnityEditor.Compilation;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine;
using static ECSave.Editor.SchemaProjectFiles;
using static ECSave.Editor.SchemaScopeReader;
using static ECSave.Editor.SchemaProjectValidation;

namespace ECSave.Editor
{
    internal static class SchemaRestoreApprovals
    {
        internal static void PublishLegacySingletonApproval(string project, Type scope, Type component,
            ushort gameDataVersion, string worldIdentity, string frameSha256, int? entityIndex)
        {
            string path = Path.Combine(project, DefaultLock);
            string original = File.ReadAllText(path, Utf8);
            var current = ParseLock(original, path);
            ValidateCurrentBuildInputs(project, current, ReadScopes(new HashSet<string>(StringComparer.Ordinal) { scope.FullName }),
                allScopes: false, release: false);
            var instance = (SaveScope)ScriptableObject.CreateInstance(scope);
            try
            {
                var definition = instance.Build();
                var registration = definition.Registrations.Single(type => type.Type == component && type.RestoreToExistingSingleton);
                if (gameDataVersion > definition.GameDataVersion)
                    throw new ArgumentException("The approved game data version cannot exceed the current SaveScope version.");
                var type = current.Types.Single(entry => entry.Kind == "component" && entry.FullName == component.FullName);
                var match = registration.Match;
                var condition = SingletonRestoreSignature.ForCondition(in match);
                var approval = new LockLegacySingletonApproval
                {
                    Scope = scope.Assembly.GetName().Name + ":" + scope.FullName, TypeKey = type.TypeKey,
                    GameDataVersion = gameDataVersion, WorldIdentity = worldIdentity, FrameSha256 = frameSha256,
                    EntityIndex = entityIndex, ConditionLow = condition.Low, ConditionHigh = condition.High,
                };
                current.LegacySingletonApprovals.RemoveAll(a => a.Scope == approval.Scope && a.TypeKey == approval.TypeKey &&
                    a.GameDataVersion == approval.GameDataVersion && a.WorldIdentity == approval.WorldIdentity &&
                    string.Equals(a.FrameSha256, approval.FrameSha256, StringComparison.OrdinalIgnoreCase));
                current.LegacySingletonApprovals.Add(approval);
                var validated = LockFile.Parse(current.ToJson());
                Publish(validated, original, path, Path.Combine(project, GeneratedDirectory), ResolveRuntimeAssembly());
            }
            finally { UnityEngine.Object.DestroyImmediate(instance); }
        }

        internal static SingletonConditionApproval InspectSingletonConditionChange(string project, Type scope,
            Type component, string file, out string[] typeNames)
        {
            var schema = ReadLock(Path.Combine(project, DefaultLock));
            ulong key = schema.Types.Single(entry => entry.Kind == "component" && entry.FullName == component.FullName).TypeKey;
            var instance = (SaveScope)ScriptableObject.CreateInstance(scope);
            try { return LegacySingletonMigration.InspectConditionChange(() => File.OpenRead(file), instance, key, out typeNames); }
            finally { UnityEngine.Object.DestroyImmediate(instance); }
        }

        internal static void PublishSingletonConditionApproval(string project, Type scope, Type component,
            string file, in SingletonConditionApproval reviewed)
        {
            string path = Path.Combine(project, DefaultLock);
            string original = File.ReadAllText(path, Utf8);
            var schema = ParseLock(original, path);
            ValidateCurrentBuildInputs(project, schema, ReadScopes(new HashSet<string>(StringComparer.Ordinal) { scope.FullName }),
                allScopes: false, release: false);
            var current = InspectSingletonConditionChange(project, scope, component, file, out _);
            if (current.Scope != reviewed.Scope || current.Saved != reviewed.Saved || current.Current != reviewed.Current)
                throw new InvalidOperationException("The saved group or current conditions changed. Review the approval again.");
            var approval = new LockSingletonConditionApproval
            {
                Scope = current.Scope, SavedLow = current.Saved.Low, SavedHigh = current.Saved.High,
                CurrentLow = current.Current.Low, CurrentHigh = current.Current.High,
            };
            if (schema.SingletonConditionApprovals.Any(a => a.Scope == approval.Scope &&
                a.SavedLow == approval.SavedLow && a.SavedHigh == approval.SavedHigh &&
                a.CurrentLow == approval.CurrentLow && a.CurrentHigh == approval.CurrentHigh)) return;
            schema.SingletonConditionApprovals.Add(approval);
            Publish(LockFile.Parse(schema.ToJson()), original, path, Path.Combine(project, GeneratedDirectory), ResolveRuntimeAssembly());
        }
    }
}
