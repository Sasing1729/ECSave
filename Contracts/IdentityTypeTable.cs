using System;
using System.Collections.Generic;

namespace ECSave
{
    /// <summary>明示 PI の型 → TypeKey の表（D-6）。生成コードが起動時に 1 回登録する（冪等）。D7 の例外。</summary>
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
    public static class IdentityTypeTable
    {
        private static readonly Dictionary<Type, ulong> Table = new Dictionary<Type, ulong>();
        private static readonly object Gate = new object();

        public static void Register<T>(ulong typeKey) where T : unmanaged
        {
            if (typeKey == 0) throw new ArgumentException("TypeKey 0 is invalid", nameof(typeKey));
            lock (Gate)
            {
                if (Table.TryGetValue(typeof(T), out var existing))
                {
                    if (existing != typeKey) throw new InvalidOperationException("conflicting TypeKey for " + typeof(T));
                    return;
                }
                Table.Add(typeof(T), typeKey);
            }
        }

        internal static bool TryGet<T>(out ulong typeKey) where T : unmanaged
            => TryGet(typeof(T), out typeKey);

        internal static bool TryGet(Type type, out ulong typeKey)
        {
            lock (Gate) return Table.TryGetValue(type, out typeKey);
        }

        /// <summary>テスト用。ドメインリロード無効時の持ち越し対策にも使う（SubsystemRegistration）。</summary>
        internal static void Clear() { lock (Gate) Table.Clear(); }
    }
}
