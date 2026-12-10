using System;

namespace ECSave
{
    public readonly struct RestoreRegion
    {
        public DeletePolicy DeletePolicy { get; }
        internal EntityMatch Match { get; }

        private RestoreRegion(EntityMatch match, DeletePolicy policy)
        {
            if (policy is not (DeletePolicy.FullRestore or DeletePolicy.Merge or DeletePolicy.FullReplace))
                throw new ArgumentOutOfRangeException(nameof(policy));
            Match = match;
            DeletePolicy = policy;
        }

        public static RestoreRegion All(DeletePolicy policy = DeletePolicy.FullRestore) => new RestoreRegion(EntityMatch.Empty, policy);

        public static RestoreRegion Where(Func<EntityMatch, EntityMatch> build, DeletePolicy policy = DeletePolicy.FullRestore)
        {
            if (build == null) throw new ArgumentNullException(nameof(build));
            return Where(build(EntityMatch.Empty), policy);
        }

        public static RestoreRegion Where(EntityMatch match, DeletePolicy policy = DeletePolicy.FullRestore) =>
            new RestoreRegion(match, policy);
    }
}
