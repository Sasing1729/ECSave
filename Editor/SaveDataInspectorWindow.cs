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
                _sections.bindItem = (element, index) => ((Label)element).text = result.Rows[index];
                _histories = result.Histories;
                _migrations = result.Migrations;
                _sections.itemsSource = result.Rows;
            }
            catch (OperationCanceledException) when (request.IsCancellationRequested)
            {
                if (_request == request) _status.text = "Inspection canceled.";
            }
            catch (SaveStorageReadException error) when (error.InnerException is SaveDataInspectionInputException input)
            {
                if (_request == request && !request.IsCancellationRequested)
                {
                    _status.text = $"{fileName} — {input.Message}";
                    if (input.NeedsKey) ShowKeyEntry(path, openRead);
                }
            }
            catch (SaveStorageReadException error) when
                (key != null && error.InnerException is InvalidDataException or EndOfStreamException)
            {
                if (_request == request && !request.IsCancellationRequested)
                {
                    _status.text = error.InnerException is EndOfStreamException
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

        internal static string FormatVersionDiagnostic(InspectionFormatVersionException error)
        {
            string supported = $"FormatVersion {error.FormatVersion} (supported: {error.OldestSupported}–{error.NewestSupported}).";
            return error.IsNewer
                ? $"Inspection unavailable: {StoredErrorCode.UnsupportedFormat}. {supported} fix: Open the file with a newer ECSave Inspector."
                : $"Version mismatch: {StoredErrorCode.UnsupportedFormat}. {supported} fix: Open or migrate the file with an ECSave version that supports it.";
        }

        internal static string FormatDiagnostic(StoredErrorCode code)
        {
            var (cause, fix) = code switch
            {
                StoredErrorCode.BadMagic => ("The file does not have an ECSave signature.", "Select the binary data written by ECSave."),
                StoredErrorCode.BadChecksum => ("The file checksum does not match.", "Restore an intact backup or regenerate the save."),
                StoredErrorCode.BoundsExceeded => ("The file is truncated or contains data outside its declared bounds.", "Check that storage wrote the entire save; restore a backup if needed."),
                StoredErrorCode.LimitExceeded => ("A size or count exceeds the format limit.", "Check the source build's save sizes and regenerate the save."),
                StoredErrorCode.SectionMalformed => ("A required section is missing, a section is malformed, or a section or TypeKey is duplicated.", "Restore a valid save or regenerate it with the source build."),
                StoredErrorCode.PiDuplicate => ("A persistent ID occurs more than once.", "Inspect identity assignments in the source World and regenerate the save."),
                StoredErrorCode.RefOffsetsMismatch => ("Reference offsets are invalid for the saved layout.", "Check the registered layout in the source build and regenerate the save."),
                StoredErrorCode.RefOutOfRange => ("An entity reference uses an identifier outside the saved entity table.", "Restore an intact backup or regenerate the save."),
                StoredErrorCode.UnsupportedFormat => ("The file format or encoding is unsupported.", "Open the file with an ECSave version that supports its format and compression."),
                StoredErrorCode.FeatureMismatch => ("The file uses an unsupported format feature.", "Open the file with a compatible ECSave build."),
                StoredErrorCode.SchemaNotFound => ("The TypeKey is unregistered in the project lock.", "Use the lock history from the source project or register the missing type and update the lock."),
                StoredErrorCode.MigrationMissing => ("No migration path connects the saved schema to the current schema in the project lock.", "Restore the missing lock history or declare the required migration and run schema update."),
                _ => ("The SaveData could not be validated.", "Check the file and the ECSave version that produced it."),
            };
            return $"{code}. {cause} fix: {fix}";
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

        private static (SaveDataInspection Data, string[] Rows, string[] Histories,
            (string Name, string Status, LockMigrationPlan[] Path, LockType Type)[] Migrations, string LockStatus) Inspect(
            Func<Stream> openRead, string lockPath, CancellationToken token)
        {
            var data = SaveDataInspection.Read(openRead, token);
            var types = new Dictionary<ulong, LockType>();
            var plans = new Dictionary<(ulong, Bytes16), LockMigrationPlan>();
            var histories = new Dictionary<ulong, string>();
            var archived = new HashSet<ulong>();
            string lockStatus = "Schema comparison is unverified.";
            bool hasValidLock = false;
            if (File.Exists(lockPath))
            {
                try
                {
                    var file = SchemaCli.ReadLock(lockPath);
                    SchemaUpdate.RequireValid(file);
                    foreach (var plan in MigrationPlans.Build(file)) plans.Add((plan.TypeKey, plan.From), plan);
                    foreach (var type in file.ArchivedTypes) archived.Add(type.TypeKey);
                    foreach (var type in file.Types.Concat(file.ArchivedTypes))
                        types.Add(type.TypeKey, type);
                    lockStatus = "Compared with the project lock.";
                    hasValidLock = true;
                }
                catch (Exception error) when (error is SchemaUpdateException or ArgumentException or IOException)
                {
                    types.Clear();
                    plans.Clear();
                    archived.Clear();
                    histories.Clear();
                    string diagnostic = error is SchemaUpdateException schemaError ? schemaError.DiagnosticId : "ECSS010";
                    lockStatus = $"Schema comparison is unverified: {diagnostic}. {error.Message} fix: Validate the project lock with schema validate.";
                }
            }
            var rows = new string[data.Sections.Length];
            var details = new string[rows.Length];
            var migrations = new (string, string, LockMigrationPlan[], LockType)[rows.Length];
            for (int index = 0; index < rows.Length; index++)
            {
                token.ThrowIfCancellationRequested();
                var section = data.Sections[index];
                rows[index] = $"{section.Kind} · {section.Count} entries · {section.Length} bytes";
                if (section.TypeKey == 0) continue;
                string key = TypeKeyFormatter.Format(section.TypeKey);
                rows[index] += $" · {key}";
                if (section.Kind == nameof(SectionKind.FilterMatch)) continue;
                rows[index] += $" · {MigrationCodePreview.FormatHash(section.SchemaHash)}";
                if (!types.TryGetValue(section.TypeKey, out var type))
                {
                    rows[index] += hasValidLock ? $" · {StoredErrorCode.SchemaNotFound}" : " · schema unverified";
                    migrations[index] = (key, hasValidLock ? FormatDiagnostic(StoredErrorCode.SchemaNotFound) : lockStatus, null, null);
                    continue;
                }
                rows[index] += $" · {type.FullName} · {type.ConfirmedVersion ?? "unconfirmed"}";
                bool isArchived = archived.Contains(section.TypeKey);
                LockMigrationPlan[] migrationPath = null;
                string status = isArchived ? "Type is archived" : DescribeSchema(section, type, plans, out migrationPath);
                rows[index] += $" · {status}";
                migrations[index] = (type.FullName, status, migrationPath, type);
                if (!histories.TryGetValue(section.TypeKey, out string history))
                {
                    var lines = new List<string>();
                    SchemaShow.WriteType(type, isArchived ? "Archived" : "Active", lines.Add);
                    history = string.Join("\n", lines);
                    histories.Add(section.TypeKey, history);
                }
                details[index] = history;
            }
            return (data, rows, details, migrations, lockStatus);
        }

        private static string DescribeSchema(SaveDataInspection.Section section, LockType type,
            Dictionary<(ulong, Bytes16), LockMigrationPlan> plans, out LockMigrationPlan[] path)
        {
            path = null;
            var hash = section.SchemaHash;
            if (MigrationCodePreview.FormatHash(hash) == type.Current.SchemaHash) return "Schema matches. No migration is needed";
            var steps = new List<LockMigrationPlan>();
            for (int index = 0; index < type.History.Count; index++)
            {
                if (!plans.TryGetValue((section.TypeKey, hash), out var plan)) break;
                steps.Add(plan);
                hash = plan.To;
                if (MigrationCodePreview.FormatHash(hash) == type.Current.SchemaHash)
                {
                    path = steps.ToArray();
                    return "Migration path recorded";
                }
            }
            return FormatDiagnostic(StoredErrorCode.MigrationMissing);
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
