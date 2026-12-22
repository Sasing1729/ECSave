using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Content;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace ECSave.Editor
{
    [InitializeOnLoad]
    internal static class PlacedSubSceneIdentities
    {
        static PlacedSubSceneIdentities() => EditorSceneManager.sceneSaving += UpdateScene;

        private static void UpdateScene(Scene scene, string path)
        {
            var prefabStage = PrefabStageUtility.GetCurrentPrefabStage();
            if (EditorApplication.isPlayingOrWillChangePlaymode ||
                (prefabStage != null && prefabStage.scene == scene)) return;
            try { Assign(FindPlacements(scene), ReadOwner, ResolveOwner); }
            catch (InvalidOperationException error) { Debug.LogError(error.Message); }
        }

        internal static PlacedSubSceneInstance[] FindPlacements(Scene scene) =>
            scene.GetRootGameObjects().SelectMany(root => root.GetComponentsInChildren<PlacedSubSceneInstance>(true)).ToArray();

        internal static void Assign(PlacedSubSceneInstance[] placements, Func<PlacedSubSceneInstance, string> readOwner,
            Func<string, PlacedSubSceneInstance> resolveOwner)
        {
            var used = new HashSet<ulong>(placements.Select(placement => placement.InstanceKey));
            var updates = new List<(PlacedSubSceneInstance Placement, ulong Key, string Owner)>();
            foreach (var group in placements.GroupBy(placement => placement.InstanceKey))
            {
                var originals = group.Key == 0 ? Array.Empty<PlacedSubSceneInstance>() :
                    group.Select(placement => resolveOwner(placement.KeyOwner))
                        .Where(owner => owner != null && owner.InstanceKey == group.Key).Distinct().ToArray();
                if (originals.Length > 1 || (group.Key != 0 && group.Skip(1).Any() && originals.Length == 0))
                    throw new InvalidOperationException($"Cannot identify the original SubScene placement for key {group.Key}. Restore its original scene before assigning a new key.");
                var original = originals.FirstOrDefault();

                foreach (var placement in group)
                {
                    ulong key = group.Key;
                    string owner = readOwner(placement);
                    if (key == 0 || (original != null && placement != original))
                    {
                        do { key = BitConverter.ToUInt64(Guid.NewGuid().ToByteArray(), 0); }
                        while (key == 0 || !used.Add(key));
                    }
                    if (key != placement.InstanceKey || owner != placement.KeyOwner)
                        updates.Add((placement, key, owner));
                }
            }
            foreach (var (placement, key, owner) in updates)
            {
                placement.SetEditorIdentity(key, owner);
                PrefabUtility.RecordPrefabInstancePropertyModifications(placement);
                EditorUtility.SetDirty(placement);
            }
        }

        private static string ReadOwner(PlacedSubSceneInstance placement)
        {
            var id = GlobalObjectId.GetGlobalObjectIdSlow(placement);
            return id.targetObjectId == 0 ? placement.KeyOwner : id.ToString();
        }

        private static PlacedSubSceneInstance ResolveOwner(string owner) =>
            !string.IsNullOrEmpty(owner) && GlobalObjectId.TryParse(owner, out var id)
                ? GlobalObjectId.GlobalObjectIdentifierToObjectSlow(id) as PlacedSubSceneInstance
                : null;
    }

    internal sealed class PlacedSubSceneBuildValidation : AssetPostprocessor
    {
        private void OnProcessScene(Scene scene, SceneImportContext context)
        {
            if (!BuildPipeline.isBuildingPlayer) return;
            var keys = new HashSet<ulong>();
            foreach (var placement in PlacedSubSceneIdentities.FindPlacements(scene))
            {
                try { placement.ValidateSource(); }
                catch (ArgumentException error)
                {
                    throw new BuildFailedException($"SubScene placement '{placement.name}' in '{scene.path}': {error.Message}");
                }
                if (placement.InstanceKey == 0)
                    throw new BuildFailedException($"Save '{scene.path}' to assign an ID to SubScene placement '{placement.name}'.");
                if (!keys.Add(placement.InstanceKey))
                    throw new BuildFailedException($"Resolve duplicate SubScene placement IDs in '{scene.path}' before building.");
            }
        }
    }
}
