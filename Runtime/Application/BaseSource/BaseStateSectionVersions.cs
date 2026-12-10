using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using ECSave.Application.Diagnostics;
using ECSave.Application.Pipeline;

namespace ECSave.Application.BaseSource
{
    internal readonly struct BaseStateSectionKey : IEquatable<BaseStateSectionKey>
    {
        internal readonly Bytes16 SceneGuid;
        internal readonly ulong InstanceKey;
        internal readonly int Section;

        internal BaseStateSectionKey(Bytes16 sceneGuid, int section, ulong instanceKey = 0)
        {
            SceneGuid = sceneGuid;
            InstanceKey = instanceKey;
            Section = section;
        }

        public bool Equals(BaseStateSectionKey other) =>
            SceneGuid == other.SceneGuid && InstanceKey == other.InstanceKey && Section == other.Section;
        public override bool Equals(object obj) => obj is BaseStateSectionKey other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(SceneGuid, InstanceKey, Section);
    }

    internal sealed class BaseStateSectionVersions
    {
        private readonly Dictionary<BaseStateSectionKey, (ulong Version, Func<bool> IsStillLoaded)> _ready = new();
        private ulong _lastVersion;

        internal void PublishRecorded(BaseStateSectionKey key, Func<bool> isStillLoaded = null) =>
            _ready[key] = (checked(++_lastVersion), isStillLoaded);

        internal void Invalidate(BaseStateSectionKey key) => _ready.Remove(key);

        internal bool TryObserve(IReadOnlyList<BaseStateSectionKey> sections, out IBaseStateApplyCheck applyCheck)
        {
            applyCheck = null;
            if (sections.Count == 0) return true;

            var observed = new (BaseStateSectionKey Key, ulong Version)[sections.Count];
            for (int index = 0; index < observed.Length; index++)
            {
                var key = sections[index];
                if (!_ready.TryGetValue(key, out var current) || current.IsStillLoaded?.Invoke() == false) return false;
                observed[index] = (key, current.Version);
            }
            applyCheck = new ApplyCheck(this, observed);
            return true;
        }

        internal bool IsReady(BaseStateSectionKey key) =>
            _ready.TryGetValue(key, out var current) && current.IsStillLoaded?.Invoke() != false;

        private sealed class ApplyCheck : IBaseStateApplyCheck
        {
            private readonly BaseStateSectionVersions _owner;
            private readonly (BaseStateSectionKey Key, ulong Version)[] _observed;

            internal ApplyCheck(BaseStateSectionVersions owner, (BaseStateSectionKey Key, ulong Version)[] observed)
            {
                _owner = owner;
                _observed = observed;
            }

            public bool IsCurrent(IDiagnosticsSink diagnostics)
            {
                foreach (var (key, version) in _observed)
                {
                    if (_owner._ready.TryGetValue(key, out var current) && current.Version == version &&
                        current.IsStillLoaded?.Invoke() != false) continue;
                    var guid = key.SceneGuid;
                    var name = $"{BinaryPrimitives.ReverseEndianness(guid.Low):x16}" +
                        $"{BinaryPrimitives.ReverseEndianness(guid.High):x16} / instance {key.InstanceKey} / section {key.Section}";
                    diagnostics.AddDiagnostic(new DiagnosticItem(DiagnosticCode.Other,
                        "The recorded Base State changed before Load could apply it.",
                        "Retry Load once the requested SubScene sections are ready.", DiagnosticTarget.ForSection(name)));
                    return false;
                }
                return true;
            }
        }
    }
}
