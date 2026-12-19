using System.Collections.Generic;
using ECSave.Application.BaseSource;
using Unity.Entities;

namespace ECSave.Application.Apply
{
    internal sealed class RebindPrefabStep : IApplyStep
    {
        private readonly BaseStateRecorder _recorder;
        private readonly List<(StoredPersistentId Id, Entity Template, Bytes16 Source, ulong InstanceKey, ulong MemberKey)> _bindings;
        private readonly (Entity Template, Bytes16 Source, ulong InstanceKey, ulong MemberKey)[] _undo;
        private int _written;

        internal RebindPrefabStep(BaseStateRecorder recorder,
            List<(StoredPersistentId Id, Entity Template, Bytes16 Source, ulong InstanceKey, ulong MemberKey)> bindings)
        {
            _recorder = recorder;
            _bindings = bindings;
            _undo = new (Entity, Bytes16, ulong, ulong)[bindings.Count];
            recorder.ReservePrefabBindings(bindings.Count);
        }

        public StepResult Apply(ApplyContext context)
        {
            foreach (var binding in _bindings)
            {
                _undo[_written++] = _recorder.ReadPrefabBinding(binding.Id);
                _recorder.WritePrefabBinding(binding.Id, (binding.Template, binding.Source, binding.InstanceKey, binding.MemberKey));
            }
            return StepResult.Success;
        }

        public void Undo(ApplyContext context)
        {
            while (_written > 0)
            {
                int index = --_written;
                _recorder.WritePrefabBinding(_bindings[index].Id, _undo[index]);
            }
        }
    }
}
