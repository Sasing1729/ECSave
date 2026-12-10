using System;
using System.Collections.Generic;
using ECSave;

namespace ECSave.Application.Diagnostics
{
    /// <summary>Collects repair counts by stable type key and field path.</summary>
    internal sealed class RepairAggregator
    {
        private readonly Dictionary<RepairKey, int> _counts = new Dictionary<RepairKey, int>();

        public void Add(ulong typeKey, string path, int count = 1)
        {
            if (typeKey == 0) throw new ArgumentOutOfRangeException(nameof(typeKey));
            if (string.IsNullOrEmpty(path)) throw new ArgumentException("A field path is required.", nameof(path));
            if (count <= 0) return;

            var key = new RepairKey(typeKey, path);
            _counts.TryGetValue(key, out int current);
            _counts[key] = checked(current + count);
        }

        public int Count => _counts.Count;

        public WarningItem[] ToWarnings()
        {
            var warnings = new WarningItem[_counts.Count];
            int index = 0;
            foreach (KeyValuePair<RepairKey, int> item in _counts)
            {
                string target = item.Key.TypeKey.ToString("X16") + "." + item.Key.Path;
                warnings[index++] = new WarningItem(WarningCode.FixedStringRepaired, WarningSeverity.Info,
                    "Repaired " + item.Value + " value(s).", target, "Review the affected saved values.");
            }
            return warnings;
        }

        private readonly struct RepairKey : IEquatable<RepairKey>
        {
            public readonly ulong TypeKey;
            public readonly string Path;

            public RepairKey(ulong typeKey, string path) { TypeKey = typeKey; Path = path; }
            public bool Equals(RepairKey other) => TypeKey == other.TypeKey && string.Equals(Path, other.Path, StringComparison.Ordinal);
            public override bool Equals(object obj) => obj is RepairKey other && Equals(other);
            public override int GetHashCode() => unchecked(((int)TypeKey * 397) ^ (int)(TypeKey >> 32) ^ StringComparer.Ordinal.GetHashCode(Path));
        }
    }
}
