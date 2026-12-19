using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ECSave.Application.Load;
using ECSave.Application.Registry;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEngine;
using UnityEngine.UIElements;

namespace ECSave.Editor
{
    internal sealed class LegacySingletonApprovalWindow : EditorWindow
    {
        private Type _scope;
        private string _project;
        private Type[] _components;
        private ushort _fileVersion;
        private string _fileIdentity, _fingerprint;

        internal static Type[] ListComponents(Type scope)
        {
            var instance = (SaveScope)CreateInstance(scope);
            try
            {
                return instance.Build().Registrations.Where(type => type.RestoreToExistingSingleton)
                    .Select(type => type.Type).OrderBy(type => type.FullName, StringComparer.Ordinal).ToArray();
            }
            finally { DestroyImmediate(instance); }
        }

        internal static void Open(string project, Type scope, Type[] components)
        {
            var window = CreateInstance<LegacySingletonApprovalWindow>();
            window.titleContent = new GUIContent("Approve restore migration");
            window._project = project;
            window._scope = scope;
            window._components = components;
            window.minSize = new Vector2(430, 235);
            window.ShowUtility();
        }

        public void CreateGUI()
        {
            if (_scope == null || _components == null || _components.Length == 0) return;
            var root = new ScrollView();
            rootVisualElement.Add(root);
            root.Add(new Label(_scope.FullName));
            var names = _components.Select(type => type.FullName).ToList();
            var component = new PopupField<string>("Component", names, 0);
            root.Add(component);
            var mode = new PopupField<string>("Apply approval to",
                new List<string> { "One legacy save file", "A legacy game data version", "Changed singleton restore conditions" }, 0);
            root.Add(mode);
            var versionOptions = new VisualElement();
            var version = new IntegerField("Old game data version");
            var worldIdentity = new TextField("World identity (optional)");
            var attestation = new Toggle("All matching saves used this component for the same role");
            versionOptions.Add(version);
            versionOptions.Add(worldIdentity);
            versionOptions.Add(attestation);
            root.Add(versionOptions);
            var fileOptions = new VisualElement();
            root.Add(fileOptions);
            var details = new HelpBox("Choose the legacy file to identify the saved rows.", HelpBoxMessageType.Info);
            string conditionFile = null;
            SingletonConditionApproval reviewed = default;
            var sameRole = new Toggle("The saved group should use the current restore conditions");
            sameRole.style.display = DisplayStyle.None;
            var rows = new PopupField<int>();
            rows.label = "Saved Entity index";
            rows.style.display = DisplayStyle.None;
            fileOptions.Add(new Button(() =>
            {
                string path = EditorUtility.OpenFilePanel("Select a SaveData file", "", "");
                if (string.IsNullOrEmpty(path)) return;
                _fingerprint = null;
                conditionFile = null;
                sameRole.value = false;
                sameRole.style.display = DisplayStyle.None;
                rows.style.display = DisplayStyle.None;
                try
                {
                    var type = _components[component.index];
                    if (mode.index == 2)
                    {
                        reviewed = SchemaRestoreApprovals.InspectSingletonConditionChange(_project, _scope, type, path, out var typeNames);
                        conditionFile = path;
                        details.messageType = HelpBoxMessageType.Info;
                        details.text = $"{Path.GetFileName(path)} · Restore conditions changed\n{string.Join("\n", typeNames)}";
                        sameRole.style.display = DisplayStyle.Flex;
                        return;
                    }
                    var schema = SchemaProjectFiles.ReadLock(Path.Combine(_project, SchemaProjectFiles.DefaultLock));
                    ulong key = schema.Types.Single(entry => entry.Kind == "component" && entry.FullName == type.FullName).TypeKey;
                    var savedRows = LegacySingletonMigration.Inspect(() => File.OpenRead(path), key,
                        out _fileVersion, out _fileIdentity, out _fingerprint);
                    rows.choices = savedRows;
                    rows.index = 0;
                    rows.style.display = savedRows.Count > 1 ? DisplayStyle.Flex : DisplayStyle.None;
                    details.messageType = HelpBoxMessageType.Info;
                    details.text = $"{Path.GetFileName(path)} · version {_fileVersion} · {savedRows.Count} matching saved row(s)";
                }
                catch (Exception error)
                {
                    _fingerprint = null;
                    details.messageType = HelpBoxMessageType.Error;
                    details.text = error.Message;
                }
            }) { text = "Choose save…" });
            fileOptions.Add(details);
            fileOptions.Add(rows);
            fileOptions.Add(sameRole);
            var status = new HelpBox("", HelpBoxMessageType.Error);
            status.style.display = DisplayStyle.None;
            root.Add(status);
            root.Add(new Button(() =>
            {
                try
                {
                    if (EditorApplication.isCompiling || EditorApplication.isUpdating || EditorApplication.isPlayingOrWillChangePlaymode)
                        throw new InvalidOperationException("Wait for Edit Mode and compilation to finish.");
                    var type = _components[component.index];
                    if (mode.index == 2)
                    {
                        if (conditionFile == null || !sameRole.value)
                            throw new InvalidOperationException("Choose a version 4 or later save with singleton bindings and confirm that its group should use the current conditions.");
                        SchemaRestoreApprovals.PublishSingletonConditionApproval(_project, _scope, type, conditionFile, in reviewed);
                    }
                    else
                    {
                        bool useFile = mode.index == 0;
                        if (useFile && _fingerprint == null)
                            throw new InvalidOperationException("Choose a legacy save for this component.");
                        if (!useFile && (!attestation.value || version.value < 0 || version.value > ushort.MaxValue))
                            throw new InvalidOperationException("Enter the old version and confirm that the matching saves used the same role.");
                        string identity = useFile ? _fileIdentity :
                            string.IsNullOrEmpty(worldIdentity.value) ? null : new WorldIdentity(worldIdentity.value).Value;
                        SchemaRestoreApprovals.PublishLegacySingletonApproval(_project, _scope, type,
                            useFile ? _fileVersion : (ushort)version.value, identity, useFile ? _fingerprint : null,
                            useFile && rows.choices.Count > 1 ? (int?)rows.value : null);
                    }
                    AssetDatabase.Refresh();
                    CompilationPipeline.RequestScriptCompilation();
                    Close();
                }
                catch (Exception error)
                {
                    status.text = error.Message;
                    status.style.display = DisplayStyle.Flex;
                }
            }) { text = "Save approval" });
            void ResetFileReview()
            {
                _fingerprint = null;
                conditionFile = null;
                sameRole.value = false;
                sameRole.style.display = DisplayStyle.None;
                rows.style.display = DisplayStyle.None;
                details.messageType = HelpBoxMessageType.Info;
                details.text = "Choose a save for the selected component.";
            }
            component.RegisterValueChangedCallback(_ => ResetFileReview());
            void RefreshMode()
            {
                fileOptions.style.display = mode.index == 1 ? DisplayStyle.None : DisplayStyle.Flex;
                versionOptions.style.display = mode.index == 1 ? DisplayStyle.Flex : DisplayStyle.None;
                ResetFileReview();
            }
            mode.RegisterValueChangedCallback(_ => RefreshMode());
            RefreshMode();
        }

    }
}
