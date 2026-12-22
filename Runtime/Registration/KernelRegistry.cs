using System;
using System.Collections.Generic;

namespace ECSave.Registration
{
    /// <summary>Stores generated type schedulers for the lifetime of the player domain.</summary>
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
    public static class KernelRegistry
    {
        private static readonly KernelSchedulerRegistry Registry = new KernelSchedulerRegistry();

        /// <summary>Registers or reuses the generated scheduler for one persisted ECS type.</summary>
        public static void Register<T>(IKernelScheduler scheduler) where T : unmanaged =>
            Registry.Register<T>(scheduler);

        /// <summary>Resolves the generated scheduler for one persisted ECS type.</summary>
        public static IKernelScheduler Resolve<T>() where T : unmanaged => Resolve(typeof(T));

        internal static IKernelScheduler Resolve(Type type) => Registry.Resolve(type);

        internal static IKernelScheduler Find(Type type) => Registry.Find(type);

        /// <summary>Prevents new scheduler registrations after the first successful SaveSystem creation.</summary>
        internal static void Freeze() => Registry.Freeze();
    }

    internal sealed class KernelSchedulerRegistry
    {
        private readonly object _gate = new object();
        private readonly Dictionary<Type, IKernelScheduler> _schedulers =
            new Dictionary<Type, IKernelScheduler>();
        private bool _frozen;

        internal void Register<T>(IKernelScheduler scheduler) where T : unmanaged
        {
            if (scheduler == null) throw new ArgumentNullException(nameof(scheduler));
            var layout = scheduler.Layout;
            if (layout == null || layout.Fields == null)
                throw new ArgumentException("A generated scheduler must provide a TypeLayout.", nameof(scheduler));

            var type = typeof(T);
            if ((layout.Kind == TypeKind.SharedComponent || layout.Kind == TypeKind.ChunkComponent) &&
                !(scheduler is IGroupedValueWriter))
                throw new ArgumentException(
                    $"The generated scheduler for '{type.FullName}' must implement {nameof(IGroupedValueWriter)}.",
                    nameof(scheduler));
            if (layout.Kind == TypeKind.ChunkComponent && !(scheduler is IChunkValueReader))
                throw new ArgumentException(
                    $"The generated scheduler for '{type.FullName}' must implement {nameof(IChunkValueReader)}.",
                    nameof(scheduler));
            if (layout.Kind == TypeKind.SharedComponent && !(scheduler is ISharedSnapshotValueResolver))
                throw new ArgumentException(
                    $"The generated scheduler for '{type.FullName}' must implement {nameof(ISharedSnapshotValueResolver)}.",
                    nameof(scheduler));
            if (layout.Kind == TypeKind.ChunkComponent && !(scheduler is IChunkSnapshotCaptureScheduler))
                throw new ArgumentException(
                    $"The generated scheduler for '{type.FullName}' must implement {nameof(IChunkSnapshotCaptureScheduler)}.",
                    nameof(scheduler));

            lock (_gate)
            {
                if (_schedulers.TryGetValue(type, out var existing))
                {
                    if (ReferenceEquals(existing, scheduler)) return;
                    string difference = FindLayoutDifference(existing.Layout, layout);
                    if (difference == null) return;

                    throw new InvalidOperationException(
                        $"Generated schedulers for '{type.FullName}' in '{existing.GetType().Assembly.GetName().Name}' " +
                        $"and '{scheduler.GetType().Assembly.GetName().Name}' disagree on {difference}.");
                }

                if (_frozen)
                    throw new InvalidOperationException(
                        $"KernelRegistry is frozen; scheduler for '{type.FullName}' was registered too late.");

                _schedulers.Add(type, scheduler);
            }
        }

        private static string FindLayoutDifference(TypeLayout registered, TypeLayout incoming)
        {
            if (registered.Kind != incoming.Kind)
                return $"Kind ({registered.Kind} versus {incoming.Kind})";
            if (registered.RuntimeSize != incoming.RuntimeSize)
                return $"RuntimeSize ({registered.RuntimeSize} versus {incoming.RuntimeSize})";
            if (registered.ElementSize != incoming.ElementSize)
                return $"ElementSize ({registered.ElementSize} versus {incoming.ElementSize})";
            if (registered.Flags != incoming.Flags)
                return $"Flags ({registered.Flags} versus {incoming.Flags})";
            if (registered.FullNameHash != incoming.FullNameHash)
                return nameof(TypeLayout.FullNameHash);
            if (registered.Fields.Length != incoming.Fields.Length)
                return $"field count ({registered.Fields.Length} versus {incoming.Fields.Length})";

            for (int i = 0; i < registered.Fields.Length; i++)
            {
                var left = registered.Fields[i];
                var right = incoming.Fields[i];
                string member;
                if (!string.Equals(left.Path, right.Path, StringComparison.Ordinal)) member = nameof(FieldLayout.Path);
                else if (left.RuntimeOffset != right.RuntimeOffset) member = nameof(FieldLayout.RuntimeOffset);
                else if (left.CanonicalOffset != right.CanonicalOffset) member = nameof(FieldLayout.CanonicalOffset);
                else if (left.Size != right.Size) member = nameof(FieldLayout.Size);
                else if (left.Code != right.Code) member = nameof(FieldLayout.Code);
                else if (left.Flags != right.Flags) member = nameof(FieldLayout.Flags);
                else continue;

                return $"field {i} ('{left.Path}' versus '{right.Path}').{member}";
            }

            return registered.SchemaHash != incoming.SchemaHash ? nameof(TypeLayout.SchemaHash) : null;
        }

        internal IKernelScheduler Resolve(Type type)
        {
            return Find(type) ?? throw new InvalidOperationException(
                $"No generated scheduler is registered for '{type.FullName}'. Ensure ECSave generated registration code is included in this assembly.");
        }

        internal IKernelScheduler Find(Type type)
        {
            if (type == null) throw new ArgumentNullException(nameof(type));
            lock (_gate)
            {
                return _schedulers.TryGetValue(type, out var scheduler) ? scheduler : null;
            }
        }

        internal void Freeze()
        {
            lock (_gate) _frozen = true;
        }
    }
}
