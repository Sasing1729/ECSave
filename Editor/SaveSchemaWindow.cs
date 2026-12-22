using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ECSave.Registration;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEngine;
using UnityEngine.UIElements;

namespace ECSave.Editor
{
    internal sealed class SaveSchemaWindow : EditorWindow
    {
        [SerializeField] private string selectedScope;
        private HelpBox _status;
        private Label _currentScope;
        private readonly Dictionary<string, string> _scopeStates = new(StringComparer.Ordinal);
        private string[] _scopeNames;
        private ListView _scopeList;
        private readonly HashSet<string> _affectedScopes = new(StringComparer.Ordinal);
        private VisualElement _affectedLinks;
        private IVisualElementScheduledItem _scopeScan;
        private Button _update;
        private Button _approveLegacy;
        private Label _approvalStatus;
        private TextField _preview;
        private Foldout _failureDetails;
        private Label _failureLog;
        private Button _openLock, _openScope, _openAnalyzer, _openConsole;
        private string _scopeAsset;
        private string _reviewedStamp;
        private Type[] _scopeTypes;
        private Dictionary<string, List<string>> _scopeUsage;
        [SerializeField] private bool awaitingCompilation;
        [SerializeField] private bool compilationFailed;
        private static readonly string[] RequiredAssemblies = { "ECSave.Runtime" };

        [MenuItem("Window/ECSave/Save Schema")]
        private static void Open() => GetWindow<SaveSchemaWindow>("ECSave Save Schema");

        private static string GeneratedPath => $"{SchemaProjectFiles.GeneratedDirectory}/{LockDataPublisher.SourceName}";

        public void CreateGUI()
        {
            rootVisualElement.Clear();
            var root = new ScrollView { style = { flexGrow = 1, paddingLeft = 8, paddingRight = 8 } };

            _scopeScan?.Pause();
            _scopeStates.Clear();
            _scopeList = null;
            _scopeTypes = TypeCache.GetTypesDerivedFrom<SaveScope>()
                .Where(type => !type.IsAbstract && !type.ContainsGenericParameters)
                .OrderBy(type => type.FullName, StringComparer.Ordinal).ToArray();
            _scopeNames = _scopeTypes.Select(type => type.FullName).Distinct().ToArray();
            if (_scopeNames.Length == 0)
            {
                rootVisualElement.Add(root);
                root.Add(new HelpBox("Register a component in a SaveScope to see it here.", HelpBoxMessageType.Info));
                root.Add(new Label("protected override void Configure(ISaveDefinitionBuilder builder)\n{\n    builder.RegisterComponent<PlayerStats>();\n}"));
                AddProjectFiles(root);
                return;
            }

            if (!_scopeNames.Contains(selectedScope)) selectedScope = _scopeNames.Length == 1 ? _scopeNames[0] : null;
            var split = new TwoPaneSplitView(0, 310, TwoPaneSplitViewOrientation.Horizontal)
            {
                name = "save-schema-layout",
                style = { flexGrow = 1 }
            };
            var listPane = new VisualElement { name = "save-schema-scopes", style = { minWidth = 190 } };
            var header = CreateScopeRow();
            BindScopeRow(header, "SaveScope", "", "Status");
            header.style.unityFontStyleAndWeight = FontStyle.Bold;
            listPane.Add(header);

            var shortNames = _scopeNames.Select(name => name.Substring(name.LastIndexOf('.') + 1)).ToArray();
            var ambiguousNames = shortNames.GroupBy(name => name, StringComparer.Ordinal)
                .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
            _scopeList = new ListView
            {
                name = "save-schema-scope-list",
                itemsSource = _scopeNames,
                selectionType = SelectionType.Single,
                showAlternatingRowBackgrounds = AlternatingRowBackground.ContentOnly,
                fixedItemHeight = 22,
                makeItem = CreateScopeRow,
                bindItem = (row, index) =>
                {
                    string name = _scopeNames[index];
                    string shortName = shortNames[index];
                    BindScopeRow(row, ambiguousNames.Contains(shortName) ? name : shortName, name,
                        _scopeStates.TryGetValue(name, out string status) ? status : "Not checked");
                }
            };
            _scopeList.style.flexGrow = 1;
            _scopeList.selectionChanged += items => SelectScope(items.OfType<string>().FirstOrDefault());
            listPane.Add(_scopeList);
            split.Add(listPane);
            root.name = "save-schema-details";
            root.style.minWidth = 250;
            split.Add(root);
            rootVisualElement.Add(split);

            _currentScope = Step("");
            _currentScope.style.whiteSpace = WhiteSpace.Normal;
            root.Add(_currentScope);
            _status = new HelpBox { name = "save-schema-status" };
            root.Add(_status);

            root.Add(Step("Restore migration"));
            _approveLegacy = new Button { text = "Approve restore migration…", name = "approve-legacy-migration" };
            root.Add(_approveLegacy);
            _approvalStatus = new Label { name = "restore-migration-status", style = { whiteSpace = WhiteSpace.Normal } };
            root.Add(_approvalStatus);

            _openScope = new Button(() => OpenAsset(_scopeAsset)) { text = "Open affected file" };
            _openAnalyzer = new Button(SelectAnalyzer) { text = "Find ECSave Source Generator" };
            _openConsole = new Button(() => EditorApplication.ExecuteMenuItem("Window/General/Console")) { text = "Open Console" };
            root.Add(_openScope);
            root.Add(_openAnalyzer);
            root.Add(_openConsole);
            _preview = new TextField("Proposed changes") { multiline = true, isReadOnly = true };
            root.Add(_preview);
            _affectedLinks = new VisualElement();
            root.Add(_affectedLinks);
            _update = new Button(UpdateSchema) { name = "update-schema", text = "Update schema" };
            root.Add(_update);
            _failureDetails = new Foldout { text = "Update error details" };
            _failureLog = new Label { style = { whiteSpace = WhiteSpace.Normal } };
            _failureDetails.Add(_failureLog);
            root.Add(_failureDetails);
            AddProjectFiles(root);
            RefreshStatus();
            QueueScopeScan();
        }

        internal static VisualElement CreateScopeRow()
        {
            var row = new VisualElement
            {
                pickingMode = PickingMode.Ignore,
                style = { flexDirection = FlexDirection.Row, alignItems = Align.Center, flexGrow = 1, paddingLeft = 6 }
            };
            row.Add(new Label
            {
                name = "scope-status",
                pickingMode = PickingMode.Ignore,
                style = { width = 112, flexShrink = 0, marginRight = 8 }
            });
            row.Add(new Label
            {
                name = "scope-name",
                pickingMode = PickingMode.Ignore,
                style = { flexGrow = 1, minWidth = 0, overflow = Overflow.Hidden, textOverflow = TextOverflow.Ellipsis }
            });
            return row;
        }

        internal static void BindScopeRow(VisualElement row, string name, string fullName, string status)
        {
            row.Q<Label>("scope-name").text = name;
            row.Q<Label>("scope-status").text = status;
            row.tooltip = fullName;
        }


        private static Label Step(string text) => new Label(text)
            { style = { unityFontStyleAndWeight = FontStyle.Bold, marginTop = 8 } };

        private void AddProjectFiles(VisualElement root)
        {
            var files = new Foldout { text = "Project files" };
            files.Add(new Label("ECSave.lock.json · project root (shared by all SaveScopes)")
                { style = { whiteSpace = WhiteSpace.Normal } });
            _openLock = new Button(() => EditorUtility.RevealInFinder(Path.Combine(ProjectDirectory, SchemaProjectFiles.DefaultLock)))
                { text = "Reveal schema lock" };
            files.Add(_openLock);
            root.Add(files);
            RefreshFileActions();
        }

        private void OnEnable()
        {
            CompilationPipeline.compilationStarted += StartCompilation;
            CompilationPipeline.assemblyCompilationFinished += RecordCompilationErrors;
            CompilationPipeline.compilationFinished += FinishCompilation;
            EditorApplication.projectChanged += OnFocus;
            EditorApplication.playModeStateChanged += PlayModeChanged;
        }

        private void OnDisable()
        {
            CompilationPipeline.compilationStarted -= StartCompilation;
            CompilationPipeline.assemblyCompilationFinished -= RecordCompilationErrors;
            CompilationPipeline.compilationFinished -= FinishCompilation;
            EditorApplication.projectChanged -= OnFocus;
            EditorApplication.playModeStateChanged -= PlayModeChanged;
            EditorApplication.delayCall -= OnFocus;
            _scopeScan?.Pause();
        }

        private void PlayModeChanged(PlayModeStateChange state) => OnFocus();

        private void StartCompilation(object context) => compilationFailed = false;

        private void RecordCompilationErrors(string assemblyPath, CompilerMessage[] messages)
        {
            if (awaitingCompilation && messages.Any(message => message.type == CompilerMessageType.Error))
                compilationFailed = true;
        }

        private void FinishCompilation(object context)
        {
            awaitingCompilation = compilationFailed;
            EditorApplication.delayCall += OnFocus;
        }

        private void OnFocus()
        {
            if (_status == null || _status.panel == null) return;
            _scopeUsage = null;
            RefreshStatus();
            QueueScopeScan();
        }

        private void SelectScope(string scope)
        {
            selectedScope = scope;
            RefreshStatus();
        }

        private void QueueScopeScan()
        {
            _scopeScan?.Pause();
            bool busy = EditorApplication.isCompiling || EditorApplication.isUpdating ||
                EditorApplication.isPlayingOrWillChangePlaymode || awaitingCompilation;
            foreach (string name in _scopeNames)
                _scopeStates[name] = busy ? "Not checked" : "Checking…";
            _scopeList?.RefreshItems();
            if (busy || _scopeNames.Length == 0) return;

            var pending = new Queue<string>(_scopeNames);
            _scopeScan = rootVisualElement.schedule.Execute(() =>
            {
                if (pending.Count == 0 || EditorApplication.isCompiling ||
                    EditorApplication.isUpdating || EditorApplication.isPlayingOrWillChangePlaymode)
                {
                    _scopeScan?.Pause();
                    return;
                }

                string name = pending.Dequeue();
                var matches = _scopeTypes.Where(type => type.FullName == name).ToArray();
                if (EditorUtility.scriptCompilationFailed || matches.Length != 1 ||
                    !GeneratedConfigurations.TryGet(matches[0], out _))
                {
                    SetScopeRow(name, "Action required");
                    return;
                }

                bool reviewed = false;
                var status = SchemaProjectUpdate.InspectSetup(ProjectDirectory, matches[0], _ => { }, _ => reviewed = true);
                SetScopeRow(name, ScopeStatus(status.Ready, status.CanUpdate, reviewed));
            }).Every(50);
        }

        internal static string ScopeStatus(bool ready, bool canUpdate, bool reviewed) =>
            ready ? "Ready" : canUpdate && reviewed ? "Changes available" : "Action required";

        private void SetScopeRow(string scope, string status)
        {
            _scopeStates[scope] = status;
            int index = Array.IndexOf(_scopeNames, scope);
            if (index >= 0) _scopeList?.RefreshItem(index);
        }

        private static string ProjectDirectory => Directory.GetParent(UnityEngine.Application.dataPath).FullName;

        private void RefreshStatus()
        {
            RefreshFileActions();
            _reviewedStamp = null;
            _preview.value = "";
            _openScope.style.display = DisplayStyle.None;
            _openAnalyzer.style.display = DisplayStyle.None;
            _openConsole.style.display = DisplayStyle.None;
            _approveLegacy.SetEnabled(false);
            _approvalStatus.text = selectedScope == null
                ? "Select a SaveScope to check whether migration approval is available."
                : "Approval is available after the selected schema is ready.";
            int selectedIndex = Array.IndexOf(_scopeNames, selectedScope);
            if (_scopeList != null && _scopeList.selectedIndex != selectedIndex)
                _scopeList.SetSelectionWithoutNotify(selectedIndex < 0 ? Array.Empty<int>() : new[] { selectedIndex });
            _failureDetails.style.display = DisplayStyle.None;
            _currentScope.text = selectedScope ?? "Choose a SaveScope";
            _affectedScopes.Clear();
            _affectedLinks.Clear();
            if (selectedScope == null)
            {
                Report("Select the SaveScope you want to use.", true, false);
                return;
            }
            if (EditorApplication.isCompiling || EditorApplication.isUpdating || EditorApplication.isPlayingOrWillChangePlaymode)
            {
                Report(EditorApplication.isPlayingOrWillChangePlaymode ? "Return to Edit Mode to update the schema."
                    : awaitingCompilation ? "Files generated. Unity is compiling the updated schema."
                    : "Unity is compiling or importing files.", true, false);
                return;
            }
            if (awaitingCompilation)
            {
                Report(compilationFailed ? "Files generated. Fix the Console compilation errors before using the updated schema."
                    : "Files generated. Waiting for Unity to compile the updated schema.", false, false);
                _openConsole.style.display = compilationFailed ? DisplayStyle.Flex : DisplayStyle.None;
                return;
            }
            if (EditorUtility.scriptCompilationFailed)
            {
                Report("Fix the Console compilation errors to check this SaveScope.", false, false);
                _openConsole.style.display = DisplayStyle.Flex;
                return;
            }

            var matches = TypeCache.GetTypesDerivedFrom<SaveScope>().Where(type => type.FullName == selectedScope)
                .ToArray();
            if (matches.Length != 1)
            {
                Report("The selected SaveScope must identify one compiled type. Reopen Save Schema after compilation.", false, false);
                return;
            }

            Type scope = matches[0];
            string assemblyName = scope.Assembly.GetName().Name;
            var project = CompilationPipeline.GetProjects(ProjectTarget.Editor)
                .FirstOrDefault(candidate => candidate.name == assemblyName);
            _scopeAsset = project?.sourceFileRelativePaths
                .Select(relativePath => relativePath.Replace('/', Path.DirectorySeparatorChar))
                .Select(relativePath => Path.IsPathRooted(relativePath)
                    ? relativePath
                    : Path.Combine(ProjectDirectory, relativePath))
                .FirstOrDefault(path => Path.GetFileNameWithoutExtension(path) == scope.Name);
            var missing = RequiredAssemblies.Where(name =>
                project == null || !project.referencedProjects.Contains(name, StringComparer.Ordinal));
            string missingList = string.Join(", ", missing);
            if (missingList.Length != 0)
            {
                _scopeAsset = project?.projectFilePath;
                ShowAffectedFile();
                Report($"Add {missingList} to assembly '{scope.Assembly.GetName().Name}', then recompile.", false, false);
                return;
            }
            if (!GeneratedConfigurations.TryGet(scope, out _))
            {
                _openAnalyzer.style.display = DisplayStyle.Flex;
                Report($"Assembly '{assemblyName}' has no generated registration for '{selectedScope}'. Check Console errors and verify that the ECSave Source Generator has the RoslynAnalyzer label.", false, false);
                return;
            }

            var lines = new List<string>();
            var status = SchemaProjectUpdate.InspectSetup(ProjectDirectory, scope, lines.Add, stamp => _reviewedStamp = stamp, OtherScopes);
            if (status.Ready)
            {
                var singletonTypes = LegacySingletonApprovalWindow.ListComponents(scope);
                if (singletonTypes.Length != 0)
                {
                    _approveLegacy.clickable = new Clickable(() =>
                        LegacySingletonApprovalWindow.Open(ProjectDirectory, scope, singletonTypes));
                    _approveLegacy.SetEnabled(true);
                    _approvalStatus.text = "Review an existing Singleton restore migration before approving it.";
                }
                else _approvalStatus.text = "This scope has no existing Singleton restoration to approve.";
                Report("Ready to use. You can Save or Load with this scope.", true, false);
                return;
            }
            bool canApply = status.CanUpdate && _reviewedStamp != null;
            if (!canApply) ShowAffectedFile();
            foreach (string affectedScope in _affectedScopes.OrderBy(name => name, StringComparer.Ordinal))
                _affectedLinks.Add(new Button(() => SelectScope(affectedScope)) { text = $"Review affected scope: {affectedScope}" });
            _preview.label = status.CanUpdate ? "Proposed changes" : "Unapplied changes";
            _preview.value = string.Join("\n", lines);
            Report(canApply ? status.Message + "\nReview the proposed changes and select Update schema."
                : $"Cannot update the schema.\n{status.Message}", false, canApply);
            if (!canApply) _status.messageType = HelpBoxMessageType.Error;
        }

        private IReadOnlyList<string> OtherScopes(string name)
        {
            _scopeUsage ??= SchemaScopeReader.ReadScopeUsage(_scopeTypes);
            if (!_scopeUsage.TryGetValue(name, out var scopes)) return Array.Empty<string>();
            var affected = scopes.Where(scope => scope != selectedScope).ToArray();
            _affectedScopes.UnionWith(affected);
            return affected;
        }

        private void ShowAffectedFile() => _openScope.style.display =
            string.IsNullOrEmpty(_scopeAsset) ? DisplayStyle.None : DisplayStyle.Flex;

        private void RefreshFileActions()
        {
            _openLock.SetEnabled(File.Exists(Path.Combine(ProjectDirectory, SchemaProjectFiles.DefaultLock)));
        }

        private static void OpenAsset(string path)
        {
            var asset = AssetDatabase.LoadMainAssetAtPath(path);
            if (asset == null) return;
            if (asset is MonoScript) AssetDatabase.OpenAsset(asset);
            else
            {
                Selection.activeObject = asset;
                EditorGUIUtility.PingObject(asset);
            }
        }

        private void SelectAnalyzer()
        {
            string path = AssetDatabase.GetAllAssetPaths().FirstOrDefault(candidate =>
                Path.GetFileName(candidate) == "ECSave.SourceGenerator.dll");
            if (path != null) OpenAsset(path);
            else Report("ECSave.SourceGenerator.dll is missing. Reimport the ECSave package.", false, false);
        }

        private void Report(string message, bool ready, bool canUpdate)
        {
            _status.text = message;
            _status.messageType = ready ? HelpBoxMessageType.Info : HelpBoxMessageType.Warning;
            _update.SetEnabled(canUpdate);
            _update.style.display = canUpdate ? DisplayStyle.Flex : DisplayStyle.None;
            _preview.style.display = string.IsNullOrEmpty(_preview.value) ? DisplayStyle.None : DisplayStyle.Flex;
        }

        private void UpdateSchema()
        {
            string reviewedStamp = _reviewedStamp;
            if (reviewedStamp == null || EditorApplication.isCompiling || EditorApplication.isUpdating ||
                EditorApplication.isPlayingOrWillChangePlaymode) return;
            string path = Path.Combine(ProjectDirectory, GeneratedPath);
            string before = File.Exists(path) ? File.ReadAllText(path) : null;
            var output = new List<string>();
            if (SchemaProjectUpdate.UpdateReviewedScope(ProjectDirectory, selectedScope, reviewedStamp, output.Add))
            {
                awaitingCompilation = before != File.ReadAllText(path);
                compilationFailed = false;
                AssetDatabase.Refresh();
                if (awaitingCompilation) CompilationPipeline.RequestScriptCompilation();
                RefreshStatus();
                QueueScopeScan();
                return;
            }
            RefreshStatus();
            QueueScopeScan();
            _status.text = output.FirstOrDefault() ?? "Schema update failed.";
            _status.messageType = HelpBoxMessageType.Warning;
            _failureLog.text = string.Join("\n", output);
            _failureDetails.style.display = output.Count > 1 ? DisplayStyle.Flex : DisplayStyle.None;
        }
    }
}
