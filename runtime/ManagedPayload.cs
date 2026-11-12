using System;
using System.Collections.Concurrent;
using System.Threading;

namespace QtSharp.Runtime
{
    /// <summary>
    /// The strong roots behind a managed object that travels through an opaque <c>void*</c>. Qt
    /// only stores and returns such a pointer - a model index's internal pointer is the case this
    /// exists for - so the binding can use a token instead of an address: the object stays
    /// reachable while the token is alive, and a released token is never mistaken for a native
    /// pointer (it carries a tag bit no user-mode address has).
    ///
    /// A token is not dereferenceable. It is only valid where Qt stores the pointer and hands it
    /// back unchanged; never pass one to an API that treats the pointer as memory (OpenGL buffers,
    /// QMetaType storage). The caller owns the token and must <see cref="Release"/> it when the
    /// node it belongs to goes away.
    /// </summary>
    public static class ManagedPayload
    {
        // Tokens are tagged above every user-mode address, so IsToken can tell a released token
        // from a real pointer without a lookup. The counter is monotonic: a stale token never
        // resolves to a later object, which a reused GCHandle address would.
        const long TokenTag = 1L << 62;

        static long next;
        static readonly ConcurrentDictionary<long, object> roots = new();

        /// <summary>Roots <paramref name="target"/> and returns its opaque token.</summary>
        public static IntPtr Alloc(object target)
        {
            ArgumentNullException.ThrowIfNull(target);
            long token = TokenTag | Interlocked.Increment(ref next);
            roots[token] = target;
            return (IntPtr)token;
        }

        /// <summary>
        /// The object behind a live token. A foreign pointer or a released token returns false;
        /// this never dereferences the pointer.
        /// </summary>
        public static bool TryGet(IntPtr pointer, out object target)
        {
            target = null;
            return pointer != IntPtr.Zero && roots.TryGetValue((long)pointer, out target);
        }

        /// <summary>Drops the root behind a token. The token must not be used afterwards.</summary>
        public static bool Release(IntPtr pointer)
            => pointer != IntPtr.Zero && roots.TryRemove((long)pointer, out _);

        /// <summary>
        /// Whether a value was ever issued as a token. A released token still answers true, which
        /// is what keeps <see cref="TryGet"/>'s caller from treating it as a native address.
        /// </summary>
        public static bool IsToken(IntPtr pointer)
            => (long)pointer > 0 && ((long)pointer & TokenTag) != 0;

        /// <summary>Live tokens. Used by the lifetime tests.</summary>
        public static int Count => roots.Count;
    }
}
