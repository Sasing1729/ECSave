using System;
using ECSave.Application.Registry;
using ECSave.Model;
using ECSave.Registration;
using UnityEngine;

namespace ECSave
{
    /// <summary>World-independent declaration of the data persisted by ECSave.</summary>
    public abstract class SaveScope : ScriptableObject
    {
        protected abstract void Configure(ISaveDefinitionBuilder builder);

        internal SaveDefinition Build()
        {
            if (!GeneratedConfigurations.TryGet(GetType(), out var configure))
                throw new InvalidOperationException($"No generated configuration is registered for SaveScope '{GetType().FullName}'.");

            var builder = new SaveDefinitionBuilder();
            configure(builder);
            return builder.Build();
        }

        internal SaveDefinition BuildForTool(IMemberNameReader memberNameReader)
        {
            if (memberNameReader == null) throw new ArgumentNullException(nameof(memberNameReader));
            var builder = new SaveDefinitionBuilder(memberNameReader);
            Configure(builder);
            return builder.Build();
        }

        internal SaveDefinition BuildGeneratedForTool(IMemberNameReader memberNameReader)
        {
            if (!GeneratedConfigurations.TryGet(GetType(), out var configure))
                throw new InvalidOperationException($"No generated configuration is registered for SaveScope '{GetType().FullName}'.");
            var builder = new SaveDefinitionBuilder(memberNameReader);
            configure(builder);
            return builder.Build();
        }
    }
}
