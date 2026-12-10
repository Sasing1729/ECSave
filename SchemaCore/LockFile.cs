using System;
using System.Collections.Generic;
using System.Linq;

namespace ECSave.Schema
{
    internal sealed class LockLegacySingletonApproval
    {
        public string Scope, WorldIdentity, FrameSha256;
        public ulong TypeKey, ConditionLow, ConditionHigh;
        public ushort GameDataVersion;
        public int? EntityIndex;
    }

    internal sealed class LockSingletonConditionApproval
    {
        public string Scope;
        public ulong SavedLow, SavedHigh, CurrentLow, CurrentHigh;
    }

    internal sealed class LockField
    {
        public string Name, Type; public int Offset;
        public LockField(string name, string type, int offset) { Name = name; Type = type; Offset = offset; }
    }

    internal sealed class LockSchema
    {
        public string SchemaHash;                       // 32 桁の 16 進（小文字）
        public List<LockField> Fields = new List<LockField>();
        public LockSchema(string schemaHash) { SchemaHash = schemaHash; }
    }

    internal sealed class LockRename { public string From, To; public LockRename(string f, string t) { From = f; To = t; } }
    internal sealed class LockDefault { public string Field, Value; public LockDefault(string f, string v) { Field = f; Value = v; } }
    internal sealed class LockTypeRename { public string From; public LockTypeRename(string f) { From = f; } }

    internal sealed class LockWidening
    {
        public readonly string FromSchemaHash, ToSchemaHash, Field;

        public LockWidening(string fromSchemaHash, string toSchemaHash, string field)
        {
            FromSchemaHash = fromSchemaHash;
            ToSchemaHash = toSchemaHash;
            Field = field;
        }
    }

    internal sealed class LockStep
    {
        public readonly string FromSchemaHash, ToSchemaHash;

        public LockStep(string fromSchemaHash, string toSchemaHash)
        {
            FromSchemaHash = fromSchemaHash;
            ToSchemaHash = toSchemaHash;
        }
    }

    internal sealed class LockType
    {
        public ulong TypeKey;
        public string FullName;
        public string Kind;                             // component / buffer / sharedComponent / chunkComponent / identity
        public string ConfirmedVersion;                 // null = 未確定
        public List<LockSchema> History = new List<LockSchema>();
        public LockSchema Current;
        public List<LockRename> Renames = new List<LockRename>();
        public List<LockDefault> Defaults = new List<LockDefault>();
        public List<LockTypeRename> TypeRenames = new List<LockTypeRename>();
        public List<LockWidening> Widenings = new List<LockWidening>();
        public List<LockStep> Steps = new List<LockStep>();
    }

    internal sealed class LockIssue
    {
        public string Code, Message;
        public LockIssue(string code, string message) { Code = code; Message = message; }
        public override string ToString() => Code + ": " + Message;
    }

    /// <summary>
    /// lock ファイル（ツール外部設計 2 章）。読み書き、TypeKey の割当（ADR-007）、確定状態（ADR-010）。
    /// 乱数源は呼び出し側から注入する（SchemaCore は暗号 API に依存しない。既定の乱数源は Editor に置く）。
    /// 出力は決定的（types / archivedTypes は TypeKey の昇順。並行ブランチでの追加がマージ衝突しにくい）。
    /// </summary>
    internal sealed class LockFile
    {
        private const int OldestLockFormatVersion = 3;
        private const int WideningLockFormatVersion = 4;
        public const int CurrentLockFormatVersion = 5;

        public List<LockType> Types = new List<LockType>();
        public List<LockType> ArchivedTypes = new List<LockType>();
        public List<LockLegacySingletonApproval> LegacySingletonApprovals = new List<LockLegacySingletonApproval>();
        public List<LockSingletonConditionApproval> SingletonConditionApprovals = new List<LockSingletonConditionApproval>();

        public static readonly string[] Kinds = { "component", "buffer", "sharedComponent", "chunkComponent", "identity" };

        // ---------- 読み込み ----------

        public static LockFile Parse(string json)
        {
            var root = JsonParser.Parse(json) as JsonObject;
            if (root == null) throw new FormatException("lock: root must be an object");
            var f = new Fields(root, "lock");
            long version = f.Long("lockFormatVersion");
            if (version < OldestLockFormatVersion || version > CurrentLockFormatVersion)
                throw new NotSupportedException("lock: unsupported lockFormatVersion " + version);
            var lf = new LockFile();
            foreach (var o in f.Objects("types")) lf.Types.Add(ReadType(o, version));
            foreach (var o in f.Objects("archivedTypes")) lf.ArchivedTypes.Add(ReadType(o, version));
            foreach (var o in f.OptionalObjects("legacySingletonApprovals"))
                lf.LegacySingletonApprovals.Add(ReadLegacySingletonApproval(o));
            foreach (var o in f.OptionalObjects("singletonConditionApprovals"))
            {
                var fields = new Fields(o, "singletonConditionApproval");
                var approval = new LockSingletonConditionApproval { Scope = fields.String("scope") };
                if (approval.Scope.Length == 0 ||
                    !TypeKeyFormatter.TryParse(fields.String("savedLow"), out approval.SavedLow) ||
                    !TypeKeyFormatter.TryParse(fields.String("savedHigh"), out approval.SavedHigh) ||
                    !TypeKeyFormatter.TryParse(fields.String("currentLow"), out approval.CurrentLow) ||
                    !TypeKeyFormatter.TryParse(fields.String("currentHigh"), out approval.CurrentHigh) ||
                    (approval.SavedLow == approval.CurrentLow && approval.SavedHigh == approval.CurrentHigh))
                    throw new FormatException("lock: invalid singleton condition approval");
                fields.Done();
                lf.SingletonConditionApprovals.Add(approval);
            }
            f.Done();
            return lf;
        }

        private static LockLegacySingletonApproval ReadLegacySingletonApproval(JsonObject value)
        {
            var fields = new Fields(value, "legacySingletonApproval");
            var approval = new LockLegacySingletonApproval
            {
                Scope = fields.String("scope"), GameDataVersion = checked((ushort)fields.Long("gameDataVersion")),
                WorldIdentity = fields.NullableString("worldIdentity"), FrameSha256 = fields.NullableString("frameSha256"),
            };
            long row = fields.Long("entityIndex");
            if (row < -1 || row > int.MaxValue || approval.Scope.Length == 0 ||
                !TypeKeyFormatter.TryParse(fields.String("typeKey"), out approval.TypeKey) || approval.TypeKey == 0 ||
                !TypeKeyFormatter.TryParse(fields.String("conditionLow"), out approval.ConditionLow) ||
                !TypeKeyFormatter.TryParse(fields.String("conditionHigh"), out approval.ConditionHigh) ||
                (row >= 0 && approval.FrameSha256 == null) ||
                (approval.FrameSha256 != null && (approval.FrameSha256.Length != 64 || !approval.FrameSha256.All(Uri.IsHexDigit))))
                throw new FormatException("lock: invalid legacy singleton approval");
            approval.EntityIndex = row >= 0 ? (int?)row : null;
            approval.FrameSha256 = approval.FrameSha256?.ToUpperInvariant();
            fields.Done();
            return approval;
        }

        private static LockType ReadType(JsonObject o, long version)
        {
            var f = new Fields(o, "type");
            var t = new LockType();
            string key = f.String("typeKey");
            if (!TypeKeyFormatter.TryParse(key, out t.TypeKey)) throw new FormatException("lock: bad typeKey '" + key + "'");
            t.FullName = f.String("fullName");
            t.Kind = f.String("kind");
            t.ConfirmedVersion = f.NullableString("confirmedVersion");
            foreach (var h in f.Objects("history")) t.History.Add(ReadSchema(h));
            t.Current = ReadSchema(f.Object("current"));
            foreach (var r in f.OptionalObjects("renames"))
            { var rf = new Fields(r, "rename"); t.Renames.Add(new LockRename(rf.String("from"), rf.String("to"))); rf.Done(); }
            foreach (var d in f.OptionalObjects("defaults"))
            { var df = new Fields(d, "default"); t.Defaults.Add(new LockDefault(df.String("field"), df.String("value"))); df.Done(); }
            foreach (var r in f.OptionalObjects("typeRenames"))
            { var rf = new Fields(r, "typeRename"); t.TypeRenames.Add(new LockTypeRename(rf.String("from"))); rf.Done(); }
            if (version >= WideningLockFormatVersion)
            {
                foreach (var widening in f.Objects("widenings"))
                {
                    var fields = new Fields(widening, "widening");
                    t.Widenings.Add(new LockWidening(fields.String("fromSchemaHash"), fields.String("toSchemaHash"), fields.String("field")));
                    fields.Done();
                }
            }
            if (version == CurrentLockFormatVersion)
            {
                foreach (var step in f.Objects("steps"))
                {
                    var fields = new Fields(step, "step");
                    t.Steps.Add(new LockStep(fields.String("fromSchemaHash"), fields.String("toSchemaHash")));
                    fields.Done();
                }
            }
            f.Done();
            return t;
        }

        private static LockSchema ReadSchema(JsonObject o)
        {
            var f = new Fields(o, "schema");
            var s = new LockSchema(f.String("schemaHash"));
            foreach (var fo in f.Objects("fields"))
            {
                var ff = new Fields(fo, "field");
                s.Fields.Add(new LockField(ff.String("name"), ff.String("type"), checked((int)ff.Long("offset"))));
                ff.Done();
            }
            f.Done();
            return s;
        }

        // ---------- 書き出し ----------

        public string ToJson()
        {
            var root = new JsonObject();
            root.Add("lockFormatVersion", (long)CurrentLockFormatVersion);
            root.Add("types", Sorted(Types).Select(WriteType).Cast<object>().ToList());
            root.Add("archivedTypes", Sorted(ArchivedTypes).Select(WriteType).Cast<object>().ToList());
            if (LegacySingletonApprovals.Count != 0)
                root.Add("legacySingletonApprovals", OrderedLegacySingletonApprovals().Select(a => (object)new JsonObject()
                    .Add("scope", a.Scope).Add("typeKey", TypeKeyFormatter.Format(a.TypeKey))
                    .Add("gameDataVersion", (long)a.GameDataVersion).Add("worldIdentity", a.WorldIdentity)
                    .Add("frameSha256", a.FrameSha256).Add("entityIndex", (long)(a.EntityIndex ?? -1))
                    .Add("conditionLow", TypeKeyFormatter.Format(a.ConditionLow))
                    .Add("conditionHigh", TypeKeyFormatter.Format(a.ConditionHigh))).ToList());
            if (SingletonConditionApprovals.Count != 0)
                root.Add("singletonConditionApprovals", OrderedSingletonConditionApprovals().Select(a => (object)new JsonObject()
                    .Add("scope", a.Scope).Add("savedLow", TypeKeyFormatter.Format(a.SavedLow))
                    .Add("savedHigh", TypeKeyFormatter.Format(a.SavedHigh)).Add("currentLow", TypeKeyFormatter.Format(a.CurrentLow))
                    .Add("currentHigh", TypeKeyFormatter.Format(a.CurrentHigh))).ToList());
            return JsonWriter.Write(root);
        }

        internal IEnumerable<LockSingletonConditionApproval> OrderedSingletonConditionApprovals() =>
            SingletonConditionApprovals.OrderBy(a => a.Scope, StringComparer.Ordinal).ThenBy(a => a.SavedLow)
                .ThenBy(a => a.SavedHigh).ThenBy(a => a.CurrentLow).ThenBy(a => a.CurrentHigh);

        internal IEnumerable<LockLegacySingletonApproval> OrderedLegacySingletonApprovals() =>
            LegacySingletonApprovals.OrderBy(a => a.Scope, StringComparer.Ordinal).ThenBy(a => a.TypeKey)
                .ThenBy(a => a.GameDataVersion).ThenBy(a => a.WorldIdentity, StringComparer.Ordinal)
                .ThenBy(a => a.FrameSha256, StringComparer.Ordinal).ThenBy(a => a.EntityIndex)
                .ThenBy(a => a.ConditionLow).ThenBy(a => a.ConditionHigh);

        private static IEnumerable<LockType> Sorted(List<LockType> l) => l.OrderBy(t => t.TypeKey);

        private static JsonObject WriteType(LockType t)
        {
            var o = new JsonObject();
            o.Add("typeKey", TypeKeyFormatter.Format(t.TypeKey));
            o.Add("fullName", t.FullName);
            o.Add("kind", t.Kind);
            o.Add("confirmedVersion", t.ConfirmedVersion);
            o.Add("history", t.History.Select(WriteSchema).Cast<object>().ToList());
            o.Add("current", WriteSchema(t.Current));
            o.Add("renames", t.Renames.Select(r => (object)new JsonObject().Add("from", r.From).Add("to", r.To)).ToList());
            o.Add("defaults", t.Defaults.Select(d => (object)new JsonObject().Add("field", d.Field).Add("value", d.Value)).ToList());
            o.Add("typeRenames", t.TypeRenames.Select(r => (object)new JsonObject().Add("from", r.From)).ToList());
            o.Add("widenings", t.Widenings.OrderBy(w => w.FromSchemaHash, StringComparer.Ordinal)
                .ThenBy(w => w.ToSchemaHash, StringComparer.Ordinal).ThenBy(w => w.Field, StringComparer.Ordinal)
                .Select(w => (object)new JsonObject().Add("fromSchemaHash", w.FromSchemaHash)
                    .Add("toSchemaHash", w.ToSchemaHash).Add("field", w.Field)).ToList());
            o.Add("steps", t.Steps.OrderBy(step => step.FromSchemaHash, StringComparer.Ordinal)
                .ThenBy(step => step.ToSchemaHash, StringComparer.Ordinal)
                .Select(step => (object)new JsonObject().Add("fromSchemaHash", step.FromSchemaHash)
                    .Add("toSchemaHash", step.ToSchemaHash)).ToList());
            return o;
        }

        private static JsonObject WriteSchema(LockSchema s)
        {
            var o = new JsonObject();
            o.Add("schemaHash", s.SchemaHash);
            o.Add("fields", s.Fields.Select(f => (object)new JsonObject()
                .Add("name", f.Name).Add("type", f.Type).Add("offset", (long)f.Offset)).ToList());
            return o;
        }

        // ---------- 検査 ----------

        /// <summary>lock 単体で判定できる不整合を列挙する（履歴との比較が要るもの＝confirmedVersion の変更などは対象外）。</summary>
        public List<LockIssue> Validate()
        {
            var issues = new List<LockIssue>();
            var seenKeys = new Dictionary<ulong, string>();
            var activeNames = new HashSet<string>();
            Action<LockType, bool> each = (t, archived) =>
            {
                string who = (archived ? "archived " : "") + t.FullName;
                if (t.TypeKey == 0) issues.Add(new LockIssue("TypeKeyZero", "TypeKey 0 is invalid: " + who));
                string other;
                if (seenKeys.TryGetValue(t.TypeKey, out other))
                    issues.Add(new LockIssue("TypeKeyConflict", TypeKeyFormatter.Format(t.TypeKey) + " is used by both '" + other + "' and '" + who + "'"));
                else seenKeys[t.TypeKey] = who;
                if (string.IsNullOrEmpty(t.FullName)) issues.Add(new LockIssue("FullNameEmpty", "empty fullName for " + TypeKeyFormatter.Format(t.TypeKey)));
                if (!archived && t.FullName != null && !activeNames.Add(t.FullName))
                    issues.Add(new LockIssue("FullNameDuplicate", "duplicate fullName: " + t.FullName));
                if (Array.IndexOf(Kinds, t.Kind) < 0) issues.Add(new LockIssue("KindInvalid", "unknown kind '" + t.Kind + "': " + who));
                if (t.ConfirmedVersion != null && !ReleaseIdentifier.IsValid(t.ConfirmedVersion))
                    issues.Add(new LockIssue("ConfirmedVersionInvalid", "bad confirmedVersion '" + t.ConfirmedVersion + "': " + who));
                CheckSchema(t.Current, who + " current", issues);
                foreach (var h in t.History) CheckSchema(h, who + " history", issues);
                CheckSteps(t, who, issues);
            };
            foreach (var t in Types) each(t, false);
            foreach (var t in ArchivedTypes) each(t, true);
            return issues;
        }

        private static void CheckSteps(LockType type, string where, List<LockIssue> issues)
        {
            if (type.Steps.Count == 0) return;
            var transitions = new HashSet<(string, string)>();
            LockSchema previous = null;
            foreach (var schema in type.History.Append(type.Current))
            {
                if (previous != null && schema != null && previous.SchemaHash != schema.SchemaHash)
                    transitions.Add((previous.SchemaHash, schema.SchemaHash));
                previous = schema;
            }

            foreach (var step in type.Steps)
                if (type.Kind == "identity" || !transitions.Remove((step.FromSchemaHash, step.ToSchemaHash)))
                    issues.Add(new LockIssue("StepInvalid", $"Invalid or duplicate AddMigration transition {step.FromSchemaHash} -> {step.ToSchemaHash}: {where}"));
        }

        private static void CheckSchema(LockSchema s, string where, List<LockIssue> issues)
        {
            if (s == null) { issues.Add(new LockIssue("SchemaMissing", "missing schema: " + where)); return; }
            if (!IsHash(s.SchemaHash)) issues.Add(new LockIssue("SchemaHashInvalid", "schemaHash must be 32 lowercase hex digits: " + where));
            foreach (var f in s.Fields)
                if (f.Offset < 0) issues.Add(new LockIssue("OffsetInvalid", "negative offset for " + f.Name + ": " + where));
        }

        public static bool IsHash(string h)
        {
            if (h == null || h.Length != 32) return false;
            foreach (char c in h) if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))) return false;
            return true;
        }

        // ---------- 操作 ----------

        public ulong[] AllTypeKeys() => Types.Concat(ArchivedTypes).Select(t => t.TypeKey).ToArray();

        /// <summary>新規 TypeKey：0 と既存の全 TypeKey（Archived を含む）を除いて再抽選する（E-T18 2.9）。</summary>
        public ulong AllocateTypeKey(Func<ulong> randomSource, int maxAttempts = 1000)
        {
            if (randomSource == null) throw new ArgumentNullException(nameof(randomSource));
            var used = new HashSet<ulong>(AllTypeKeys());
            for (int i = 0; i < maxAttempts; i++)
            {
                ulong k = randomSource();
                if (k != 0 && !used.Contains(k)) return k;
            }
            throw new InvalidOperationException("could not allocate a TypeKey");
        }

        /// <summary>新しい論理型を未確定（confirmedVersion = null）として追加する。</summary>
        public LockType AddType(string fullName, string kind, LockSchema current, Func<ulong> randomSource)
        {
            if (string.IsNullOrEmpty(fullName)) throw new ArgumentException("fullName");
            if (Array.IndexOf(Kinds, kind) < 0) throw new ArgumentException("unknown kind: " + kind);
            if (current == null) throw new ArgumentNullException(nameof(current));
            if (Types.Any(t => t.FullName == fullName)) throw new InvalidOperationException("type already exists: " + fullName);
            var t = new LockType { TypeKey = AllocateTypeKey(randomSource), FullName = fullName, Kind = kind, Current = current };
            Types.Add(t);
            return t;
        }

        /// <summary>
        /// 指定した TypeKey のうち未確定のものにだけ version を記録する（既存の confirmedVersion は変えない。不変）。
        /// 新たに確定した TypeKey を返す。lock にない TypeKey は ArgumentException。
        /// </summary>
        public List<ulong> Confirm(string version, IEnumerable<ulong> typeKeys)
        {
            if (!ReleaseIdentifier.IsValid(version)) throw new ArgumentException("invalid release identifier: " + version, nameof(version));
            var confirmed = new List<ulong>();
            foreach (ulong key in typeKeys)
            {
                var t = Types.FirstOrDefault(x => x.TypeKey == key);
                if (t == null) throw new ArgumentException("unknown TypeKey " + TypeKeyFormatter.Format(key));
                if (t.ConfirmedVersion != null) continue;
                t.ConfirmedVersion = version;
                confirmed.Add(key);
            }
            return confirmed;
        }

        /// <summary>論理型を Archived に移す。TypeKey・履歴・confirmedVersion は保持し、TypeKey は再利用されない。</summary>
        public void Archive(ulong typeKey)
        {
            var t = Types.FirstOrDefault(x => x.TypeKey == typeKey);
            if (t == null) throw new ArgumentException("unknown TypeKey " + TypeKeyFormatter.Format(typeKey));
            Types.Remove(t);
            ArchivedTypes.Add(t);
        }

        // ---------- 読み取り補助（未知のキー・型の違いを検出する） ----------

        private sealed class Fields
        {
            private readonly JsonObject _o; private readonly string _what; private readonly HashSet<string> _used = new HashSet<string>();
            public Fields(JsonObject o, string what) { _o = o; _what = what; }

            private object Get(string key, bool required)
            {
                _used.Add(key);
                object v;
                if (!_o.TryGetValue(key, out v))
                {
                    if (required) throw new FormatException(_what + ": missing '" + key + "'");
                    return null;
                }
                return v;
            }
            public long Long(string key)
            {
                object v = Get(key, true);
                if (!(v is long)) throw new FormatException(_what + ": '" + key + "' must be an integer");
                return (long)v;
            }
            public string String(string key)
            {
                string s = Get(key, true) as string;
                if (s == null) throw new FormatException(_what + ": '" + key + "' must be a string");
                return s;
            }
            public string NullableString(string key)
            {
                object v = Get(key, true);
                if (v != null && !(v is string)) throw new FormatException(_what + ": '" + key + "' must be a string or null");
                return (string)v;
            }
            public JsonObject Object(string key)
            {
                var o = Get(key, true) as JsonObject;
                if (o == null) throw new FormatException(_what + ": '" + key + "' must be an object");
                return o;
            }
            public List<JsonObject> Objects(string key) => ToObjects(Get(key, true), key);
            public List<JsonObject> OptionalObjects(string key) => ToObjects(Get(key, false), key);
            private List<JsonObject> ToObjects(object v, string key)
            {
                var r = new List<JsonObject>();
                if (v == null) return r;
                var a = v as List<object>;
                if (a == null) throw new FormatException(_what + ": '" + key + "' must be an array");
                foreach (var e in a)
                {
                    var o = e as JsonObject;
                    if (o == null) throw new FormatException(_what + ": '" + key + "' must contain objects");
                    r.Add(o);
                }
                return r;
            }
            public void Done()
            {
                foreach (var kv in _o.Items)
                    if (!_used.Contains(kv.Key)) throw new FormatException(_what + ": unknown key '" + kv.Key + "'");
            }
        }
    }
}
