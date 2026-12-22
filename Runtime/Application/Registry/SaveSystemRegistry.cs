using System;
using System.Collections.Generic;
using ECSave.EcsGateway.Managed;
using Unity.Entities;
using UnityEngine;

namespace ECSave.Application.Registry
{
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
    internal static class SaveSystemRegistry
    {
        private static readonly Dictionary<ulong, World> Worlds = new Dictionary<ulong, World>();

        internal static void RequireAvailable(ulong worldSequence)
        {
            if (Worlds.TryGetValue(worldSequence, out var existing) && EcsWorld.IsCreated(existing))
                throw new InvalidOperationException("This World already has a save system.");
        }

        internal static void Register(ulong worldSequence, World world)
        {
            RequireAvailable(worldSequence);
            Worlds[worldSequence] = world;
        }

        internal static void Unregister(ulong worldSequence, World world)
        {
            if (Worlds.TryGetValue(worldSequence, out var registered) && ReferenceEquals(registered, world))
                Worlds.Remove(worldSequence);
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void Clear() => Worlds.Clear();
    }
}
