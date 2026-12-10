using System;

namespace ECSave
{
    /// <summary>World-independent entity query description shared by registration and restore APIs.</summary>
    public readonly struct EntityMatch
    {
        private readonly Type[] _all;
        private readonly Type[] _any;
        private readonly Type[] _none;

        public static EntityMatch Empty => default;

        internal Type[] AllTypes => _all ?? Array.Empty<Type>();
        internal Type[] AnyTypes => _any ?? Array.Empty<Type>();
        internal Type[] NoneTypes => _none ?? Array.Empty<Type>();
        internal bool IsEmpty => AllTypes.Length == 0 && AnyTypes.Length == 0 && NoneTypes.Length == 0;

        public EntityMatch WithAll<T1>() where T1 : unmanaged => Add(FilterKind.All, typeof(T1));
        public EntityMatch WithAll<T1, T2>() where T1 : unmanaged where T2 : unmanaged => Add(FilterKind.All, typeof(T1), typeof(T2));
        public EntityMatch WithAll<T1, T2, T3>() where T1 : unmanaged where T2 : unmanaged where T3 : unmanaged => Add(FilterKind.All, typeof(T1), typeof(T2), typeof(T3));
        public EntityMatch WithAll<T1, T2, T3, T4>() where T1 : unmanaged where T2 : unmanaged where T3 : unmanaged where T4 : unmanaged => Add(FilterKind.All, typeof(T1), typeof(T2), typeof(T3), typeof(T4));

        public EntityMatch WithAny<T1>() where T1 : unmanaged => Add(FilterKind.Any, typeof(T1));
        public EntityMatch WithAny<T1, T2>() where T1 : unmanaged where T2 : unmanaged => Add(FilterKind.Any, typeof(T1), typeof(T2));
        public EntityMatch WithAny<T1, T2, T3>() where T1 : unmanaged where T2 : unmanaged where T3 : unmanaged => Add(FilterKind.Any, typeof(T1), typeof(T2), typeof(T3));
        public EntityMatch WithAny<T1, T2, T3, T4>() where T1 : unmanaged where T2 : unmanaged where T3 : unmanaged where T4 : unmanaged => Add(FilterKind.Any, typeof(T1), typeof(T2), typeof(T3), typeof(T4));

        public EntityMatch WithNone<T1>() where T1 : unmanaged => Add(FilterKind.None, typeof(T1));
        public EntityMatch WithNone<T1, T2>() where T1 : unmanaged where T2 : unmanaged => Add(FilterKind.None, typeof(T1), typeof(T2));
        public EntityMatch WithNone<T1, T2, T3>() where T1 : unmanaged where T2 : unmanaged where T3 : unmanaged => Add(FilterKind.None, typeof(T1), typeof(T2), typeof(T3));
        public EntityMatch WithNone<T1, T2, T3, T4>() where T1 : unmanaged where T2 : unmanaged where T3 : unmanaged where T4 : unmanaged => Add(FilterKind.None, typeof(T1), typeof(T2), typeof(T3), typeof(T4));

        private EntityMatch Add(FilterKind kind, params Type[] types)
        {
            var all = AllTypes;
            var any = AnyTypes;
            var none = NoneTypes;
            if (kind == FilterKind.All) all = Append(all, types);
            else if (kind == FilterKind.Any) any = Append(any, types);
            else none = Append(none, types);
            return new EntityMatch(all, any, none);
        }

        private EntityMatch(Type[] all, Type[] any, Type[] none)
        { _all = all; _any = any; _none = none; }

        private static Type[] Append(Type[] source, Type[] additions)
        {
            var result = new Type[source.Length + additions.Length];
            Array.Copy(source, result, source.Length);
            Array.Copy(additions, 0, result, source.Length, additions.Length);
            return result;
        }

        private enum FilterKind : byte { All, Any, None }
    }
}
