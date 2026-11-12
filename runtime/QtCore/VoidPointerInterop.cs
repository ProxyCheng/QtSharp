using System;
using QtSharp.Runtime;

// Some Qt APIs take a void* whose only contract is "store it and hand it back": a model index's
// internal pointer and createIndex are the ones a C# item model needs. They never dereference it,
// so the binding can put either a Qt object's native address or a rooted managed object there.
// A pointer this binding did not issue and no wrapper knows is left alone; TryGetPayload only
// looks it up and never dereferences a foreign address.
namespace QtSharp.QtCore
{
    public static class VoidPointerInterop
    {
        /// <summary>
        /// The opaque value to store: a bound Qt object's native <see cref="IQtHandle.Handle"/>,
        /// an existing address, or a rooted token for a managed object. Use this only where Qt
        /// stores the pointer and returns it unchanged - a managed token is not valid memory for
        /// a buffer API. The caller releases a token it created (see <see cref="ManagedPayload"/>).
        /// </summary>
        public static IntPtr ToVoidPointer(this object value)
        {
            switch (value)
            {
                case null:
                    return IntPtr.Zero;
                case IntPtr pointer:
                    return pointer;
                case IQtHandle qt:
                    // A Qt object is its native pointer, not the wrapper: that is what a Qt model
                    // (and anything else reading the value) expects. Keep the wrapper alive if it
                    // owns the object; the index does not root it.
                    return qt.Handle;
                default:
                    return ManagedPayload.Alloc(value);
            }
        }

        /// <summary>
        /// The object behind an opaque pointer. A live token resolves to the managed object, and
        /// a native pointer resolves only when the wrapper cache already knows it. There is no
        /// meta-object probe for an unknown pointer: validating one would mean dereferencing an
        /// address the binding cannot prove is Qt memory. A caller that knows the native type
        /// calls the typed <c>FromHandle</c> itself. A released token and a foreign pointer
        /// return false instead of being dereferenced.
        /// </summary>
        public static bool TryGetPayload<T>(this IntPtr pointer, out T value) where T : class
        {
            value = null;
            if (pointer == IntPtr.Zero)
                return false;
            if (ManagedPayload.TryGet(pointer, out object managed))
                return (value = managed as T) != null;
            // A token whose object was released is tagged, and must stay a miss: handing its
            // numeric value to the native wrapper lookup would treat an address that was never
            // memory as one.
            if (ManagedPayload.IsToken(pointer))
                return false;
            if (ApiRuntime.TryGetWrapper(pointer) is T existing)
            {
                value = existing;
                return true;
            }
            return false;
        }

        /// <summary>
        /// <see cref="QAbstractItemModel.CreateIndex(int,int,IntPtr)"/> with an object payload.
        /// The generated overloads still win for an int (the internal id) and an IntPtr (a raw
        /// address); only some other object reaches this method.
        /// </summary>
        public static QModelIndex CreateIndex(this QAbstractItemModel model, int row, int column, object payload)
            => model.CreateIndex(row, column, payload.ToVoidPointer());

        /// <summary>The same rule for the index a proxy creates for its source model.</summary>
        public static QModelIndex CreateSourceIndex(this QAbstractProxyModel model, int row, int column, object payload)
            => model.CreateSourceIndex(row, column, payload.ToVoidPointer());
    }
}
