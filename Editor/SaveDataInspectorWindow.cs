using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using ECSave.Application.Load;
using ECSave.Application.Pipeline;
using ECSave.Application.Registry;
using ECSave.Schema;
using UnityEditor;
using UnityEngine.UIElements;

using static ECSave.Editor.SaveDataInspectionReport;
namespace ECSave.Editor
{
    internal sealed class SaveDataInspectorWindow : EditorWindow
    {
        private CancellationTokenSource _request;
        private Label _status, _summary;
        private Button _cancel;
        private Button _preview;
        private VisualElement _keyEntry;
        private TextField _keyField;
        private (string Path, Func<Stream> OpenRead) _encryptedFile;
        private ListView _sections;
        private TextField _details;
        private string[] _histories;
        private (string Name, string Status, LockMigrationPlan[] Path, LockType Type)[] _migrations;

        internal Func<string> SelectSaveDataFile { get; set; } =
            () => EditorUtility.OpenFilePanel("Open ECSave SaveData", "", "");

        [MenuItem("Window/ECSave/Save Data Inspector")]
        private static void Open() => GetWindow<SaveDataInspectorWindow>("Save Data Inspector");

        public void CreateGUI()
        {
            var controls = new VisualElement();
            controls.style.flexDirection = FlexDirection.Row;
            controls.style.flexWrap = Wrap.Wrap;
            controls.Add(new Button(QueueFileSelection) { name = "open-save-data", text = "Open SaveData" });
            _cancel = new Button(CancelInspection) { text = "Cancel inspection" };
            _cancel.SetEnabled(false);
            controls.Add(_cancel);

            _preview = new Button(OpenSelectedMigration) { text = "View selected migration" };
            _preview.SetEnabled(false);

            rootVisualElement.Add(controls);
            _status = new Label("Choose a SaveData file.") { name = "inspection-status" };
            _status.style.whiteSpace = WhiteSpace.Normal;
            _summary = new Label { name = "inspection-summary" };
            _summary.style.whiteSpace = WhiteSpace.Normal;
            rootVisualElement.Add(_status);
            _keyEntry = new VisualElement();
            _keyEntry.style.display = DisplayStyle.None;
            _keyField = new TextField("Encryption key")
            {
                name = "inspection-encryption-key",
                isPasswordField = true,
                tooltip = "Enter the same 32-byte key used to save the file, as 64 hexadecimal characters.",
            };
            _keyField.RegisterCallback<KeyDownEvent>(async change =>
            {
                if (change.keyCode != UnityEngine.KeyCode.Return && change.keyCode != UnityEngine.KeyCode.KeypadEnter)
                    return;
                change.StopPropagation();
                await UnlockSelectedFile();
            }, TrickleDown.TrickleDown);
            _keyEntry.Add(_keyField);
            _keyEntry.Add(new Button(async () => await UnlockSelectedFile())
            {
                name = "inspection-unlock",
                text = "Unlock and inspect",
            });
            rootVisualElement.Add(_keyEntry);
            rootVisualElement.Add(_summary);
            _sections = new ListView
            {
                name = "inspection-sections",
                makeItem = () => new Label(),
                fixedItemHeight = 22,
                selectionType = SelectionType.Single,
            };
            _sections.style.flexGrow = 1;
            _sections.selectionChanged += ShowSelectedHistory;
            rootVisualElement.Add(_sections);
            _details = new TextField("Selected type details") { multiline = true, isReadOnly = true };
            _details.style.maxHeight = 160;
            var diagnostics = new Foldout { text = "Migration details" };
            diagnostics.Add(new Button(OpenGeneratedLock) { text = "Open generated lock code" });
            diagnostics.Add(_preview);
            diagnostics.Add(_details);
            rootVisualElement.Add(diagnostics);
        }

        private void OnDisable()
        {
            EditorApplication.delayCall -= ChooseFile;
            CancelInspection();
            _request = null;
        }

        internal void CancelInspection()
        {
            _request?.Cancel();
            if (_encryptedFile.OpenRead == null) return;
            HideKeyEntry();
            _status.text = "Inspection canceled.";
            _cancel.SetEnabled(false);
        }

        private void QueueFileSelection()
        {
            EditorApplication.delayCall -= ChooseFile;
            EditorApplication.delayCall += ChooseFile;
        }

        private async void ChooseFile()
        {
            try
            {
                string path = SelectSaveDataFile();
                if (string.IsNullOrEmpty(path))
                {
                    if (_request == null && _encryptedFile.OpenRead == null && _summary.text.Length == 0)
                        _status.text = "No file selected. Choose a SaveData file.";
                    return;
                }
                await InspectFile(path);
            }
            catch (Exception error)
            {
                if (this != null) _status.text = $"Could not open SaveData: {error.GetBaseException().Message}";
            }
        }

        internal Task InspectFile(string path) => InspectFile(path, () => File.OpenRead(path));

        internal Task InspectFile(string path, Func<Stream> openRead) => InspectFile(path, openRead, null);

        internal Task UnlockSelectedFile()
        {
            var file = _encryptedFile;
            if (file.OpenRead == null) return Task.CompletedTask;
            bool parsed = SaveDataInspectionInput.TryReadKey(_keyField.value, out var key);
            _keyField.SetValueWithoutNotify("");
            if (parsed) return InspectFile(file.Path, file.OpenRead, key);

            _status.text = $"{Path.GetFileName(file.Path)} — Enter the 32-byte key as 64 hexadecimal characters.";
            _keyField.Focus();
            return Task.CompletedTask;
        }

        private void ShowKeyEntry(string path, Func<Stream> openRead)
        {
            _encryptedFile = (path, openRead);
            _keyEntry.style.display = DisplayStyle.Flex;
            _keyField.Focus();
        }

        private void HideKeyEntry()
        {
            _encryptedFile = default;
            _keyField?.SetValueWithoutNotify("");
            if (_keyEntry != null) _keyEntry.style.display = DisplayStyle.None;
        }

        private async Task InspectFile(string path, Func<Stream> openRead, byte[] key)
        {
            CancelInspection();
            HideKeyEntry();
            using var request = new CancellationTokenSource();
            _request = request;
            string fileName = path;
            try
            {
                fileName = Path.GetFileName(path);
                _status.text = $"Inspecting {fileName}…";
                _cancel.SetEnabled(true);
                _summary.text = "";
                _details.value = "";
                _migrations = null;
                _histories = null;
                _preview.SetEnabled(false);
                _sections.itemsSource = null;
                string project = Directory.GetParent(UnityEngine.Application.dataPath).FullName;
                string lockPath = Path.Combine(project, "ECSave.lock.json");
                var inspection = Task.Run(() =>
                    Inspect(() => SaveDataInspectionInput.Open(openRead, key), lockPath, request.Token), request.Token);
                try
                {
                    await inspection.ConfigureAwait(false);
                }
                finally
                {
                    await UnityEngine.Awaitable.MainThreadAsync();
                }
                if (_request != request) return;
                request.Token.ThrowIfCancellationRequested();
                var result = inspection.Result;
                var data = result.Data;
                string authentication = key == null ? "" : "Encrypted file authenticated. ";
                _status.text = $"{fileName} — {authentication}File format validated. Load into a World is unverified. {result.LockStatus}";
                _summary.text = $"Format {data.FormatVersion} / Game data {data.GameDataVersion} / World {data.WorldIdentity}\n" +
                    $"Persistent IDs {data.ExistingPersistentIds + data.MissingPersistentIds} " +
                    $"({data.ExistingPersistentIds} exist, {data.MissingPersistentIds} missing) / Without ID {data.EntitiesWithoutPersistentId}";
                if (data.FormatVersion == SaveFormatConstants.FullRestoreFormatVersion)
                    _summary.text += "\nFull restore required. Merge and partial restore are unavailable because deletion history is incomplete.";
                _sections.bindItem = (element, index) => ((Label)element).text = result.Rows[index];
                _histories = result.Histories;
                _migrations = result.Migrations;
                _sections.itemsSource = result.Rows;
            }
            catch (OperationCanceledException) when (request.IsCancellationRequested)
            {
                if (_request == request) _status.text = "Inspection canceled.";
            }
            catch (SaveDataInspectionInputException input)
            {
                if (_request == request && !request.IsCancellationRequested)
                {
                    _status.text = $"{fileName} — {input.Message}";
                    if (input.NeedsKey) ShowKeyEntry(path, openRead);
                }
            }
            catch (Exception error) when
                (key != null && error is InvalidDataException or EndOfStreamException)
            {
                if (_request == request && !request.IsCancellationRequested)
                {
                    _status.text = error is EndOfStreamException
                        ? $"{fileName} — The encrypted file is incomplete. Restore an intact copy."
                        : $"{fileName} — Could not authenticate the encrypted file. Check the key or restore an intact copy.";
                    ShowKeyEntry(path, openRead);
                }
            }
            catch (Exception error) when
                (key != null && error is InspectionFormatVersionException or PipelineFailureException)
            {
                if (_request == request)
                    _status.text = $"{fileName} — The encrypted SaveData contents could not be validated. Check the source build or restore an intact copy.";
            }
            catch (InspectionFormatVersionException error)
            {
                if (_request == request) _status.text = $"{fileName} — {FormatVersionDiagnostic(error)}";
            }
            catch (PipelineFailureException error)
            {
                if (_request == request) _status.text = $"{fileName} — Inspection failed: {FormatDiagnostic(error.ErrorCode)}";
            }
            catch (Exception error)
            {
                if (_request == request) _status.text = $"{fileName} — Inspection failed: {error.GetBaseException().Message}";
            }
            finally
            {
                if (key != null) CryptographicOperations.ZeroMemory(key);
                if (_request == request)
                {
                    if (request.IsCancellationRequested) _status.text = "Inspection canceled.";
                    _request = null;
                    _cancel.SetEnabled(_encryptedFile.OpenRead != null);
                }
            }
        }

        private void ShowSelectedHistory(IEnumerable<object> selection)
        {
            int index = _sections.selectedIndex;
            bool showType = _migrations != null && (uint)index < (uint)_migrations.Length && _migrations[index].Name != null;
            _details.value = showType ? $"{_migrations[index].Status}\n\n{_histories[index]}" : "";
            _preview.SetEnabled(showType);
        }

        private void OpenSelectedMigration()
        {
            int index = _sections.selectedIndex;
            if (_migrations == null || (uint)index >= (uint)_migrations.Length) return;
            var (name, status, path, type) = _migrations[index];
            if (name == null) return;
            string text = path == null ? $"{name}\n\n{status}" : MigrationCodePreview.Format(name, path, type);
            var window = CreateInstance<MigrationSourceWindow>();
            window.Source = text;
            window.titleContent = new UnityEngine.GUIContent("ECSave Migration");
            window.ShowUtility();
        }

        private static void OpenGeneratedLock()
        {
            var asset = AssetDatabase.LoadAssetAtPath<UnityEngine.Object>("Assets/ECSaveGenerated/" + LockDataPublisher.SourceName);
            if (asset != null) AssetDatabase.OpenAsset(asset);
            else EditorUtility.DisplayDialog("Generated lock code", "Run schema update to generate the lock code.", "Close");
        }
    }

    internal sealed class MigrationSourceWindow : EditorWindow
    {
        internal string Source { get; set; }

        public void CreateGUI()
        {
            var source = new TextField { value = Source, multiline = true, isReadOnly = true };
            source.style.flexGrow = 1;
            rootVisualElement.Add(source);
        }
    }
}
