using System;
using System.Runtime.InteropServices;
using System.Security;

// QModelRoleData and QModelRoleDataSpan are Qt's batch-data types: a span is a borrowed array
// of (role, QVariant) entries that a model fills in for several roles at once. The binding
// projects the span to the BCL Span<QModelRoleData> and copies the elements in and out at the
// call. That is the managed-Span shape the model surface promises; the native pointer would
// only be usable as an opaque ref struct, and every access would have to call Qt anyway.
//
// The element is a value here, not a wrapper: Role is read-only because Qt forbids a model from
// changing the requested roles, while Data is writable and is written back after the call.
namespace QtSharp.QtCore
{
    /// <summary>One requested role and its data, the managed half of Qt's QModelRoleData.</summary>
    public struct QModelRoleData
    {
        public QModelRoleData(int role)
        {
            Role = role;
            Data = null;
        }

        /// <summary>The role the caller requested. A model must not change it.</summary>
        public int Role { get; }

        /// <summary>The role's value (a QVariant). Null is Qt's invalid variant.</summary>
        public object Data { get; set; }
    }

    /// <summary>
    /// The two-word C ABI mirror of Qt's QModelRoleDataSpan. The generated glue uses it as the
    /// parameter type of a span view; the native side reconstructs Qt's span from it.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct QsApiModelRoleDataSpan
    {
        public IntPtr Data;
        public long Size;
    }

    /// <summary>
    /// Copies QModelRoleData between the managed Span and the native storage. The virtual
    /// dispatch and every generated forwarder call these; no other code knows how a role data
    /// element is laid out.
    /// </summary>
    public static class QModelRoleDataSpanMarshaller
    {
        /// <summary>
        /// Builds a native QModelRoleData array from the managed entries. The returned POD owns
        /// the array; <see cref="Free"/> must run after the call. The requested roles and any
        /// existing Data are copied in, and <see cref="ReadBack"/> copies the callee's data out.
        /// The span is in/out: a view may hand the model a span whose entries already carry data,
        /// and a managed override may fill some entries before chaining to the base.
        /// </summary>
        public static QsApiModelRoleDataSpan New(ReadOnlySpan<QModelRoleData> items)
        {
            if (items.Length == 0)
                return default;
            var roles = new int[items.Length];
            for (int i = 0; i < items.Length; i++)
                roles[i] = items[i].Role;
            var span = Native.New(roles, roles.Length);
            try
            {
                for (int i = 0; i < items.Length; i++)
                {
                    if (items[i].Data == null)
                    {
                        Native.SetData(span.Data, i, IntPtr.Zero);
                        continue;
                    }
                    using var lease = VariantMarshalling.Value(items[i].Data);
                    Native.SetData(span.Data, i, lease.Handle);
                }
                return span;
            }
            catch
            {
                Native.Free(span);
                throw;
            }
        }

        /// <summary>Copies the native QVariant results into the caller's elements.</summary>
        public static void ReadBack(QsApiModelRoleDataSpan span, Span<QModelRoleData> items)
        {
            if (items.Length != span.Size)
                throw new InvalidOperationException(
                    $"The native role-data span has {span.Size} element(s), the managed span {items.Length}.");
            for (int i = 0; i < items.Length; i++)
                items[i].Data = VariantMarshalling.ToManagedTransient(Native.Data(span.Data, i));
        }

        /// <summary>Copies a native span (Qt's storage, during a virtual call) out to managed.</summary>
        public static QModelRoleData[] Read(IntPtr nativeSpan)
        {
            IntPtr data = Native.SpanData(nativeSpan);
            long size = Native.SpanSize(nativeSpan);
            if (size < 0 || size > int.MaxValue)
                throw new InvalidOperationException($"The native role-data span has an invalid size ({size}).");
            var items = new QModelRoleData[(int)size];
            for (int i = 0; i < items.Length; i++)
                items[i] = new QModelRoleData(Native.Role(data, i))
                {
                    Data = VariantMarshalling.ToManagedTransient(Native.Data(data, i)),
                };
            return items;
        }

        /// <summary>Writes the override's data back into Qt's span; roles stay as Qt requested.</summary>
        public static void Write(IntPtr nativeSpan, QModelRoleData[] items)
        {
            IntPtr data = Native.SpanData(nativeSpan);
            long size = Native.SpanSize(nativeSpan);
            if (items.Length != size)
                throw new InvalidOperationException(
                    $"The native role-data span has {size} element(s), the managed override {items.Length}.");
            for (int i = 0; i < items.Length; i++)
            {
                using var lease = VariantMarshalling.Value(items[i].Data);
                Native.SetData(data, i, lease.Handle);
            }
        }

        /// <summary>Destroys and frees the array <see cref="New"/> allocated.</summary>
        public static void Free(QsApiModelRoleDataSpan span) => Native.Free(span);

        static class Native
        {
            [SuppressUnmanagedCodeSecurity, DllImport(ApiNative.Library, EntryPoint = "qs_api_QModelRoleDataSpan_new", CallingConvention = CallingConvention.Cdecl)]
            internal static extern QsApiModelRoleDataSpan New([In] int[] roles, int count);

            [SuppressUnmanagedCodeSecurity, DllImport(ApiNative.Library, EntryPoint = "qs_api_QModelRoleDataSpan_free", CallingConvention = CallingConvention.Cdecl)]
            internal static extern void Free(QsApiModelRoleDataSpan span);

            [SuppressUnmanagedCodeSecurity, DllImport(ApiNative.Library, EntryPoint = "qs_api_QModelRoleDataSpan_data", CallingConvention = CallingConvention.Cdecl)]
            internal static extern IntPtr SpanData(IntPtr span);

            [SuppressUnmanagedCodeSecurity, DllImport(ApiNative.Library, EntryPoint = "qs_api_QModelRoleDataSpan_size", CallingConvention = CallingConvention.Cdecl)]
            internal static extern long SpanSize(IntPtr span);

            [SuppressUnmanagedCodeSecurity, DllImport(ApiNative.Library, EntryPoint = "qs_api_QModelRoleData_index_role", CallingConvention = CallingConvention.Cdecl)]
            internal static extern int Role(IntPtr items, int index);

            [SuppressUnmanagedCodeSecurity, DllImport(ApiNative.Library, EntryPoint = "qs_api_QModelRoleData_index_data", CallingConvention = CallingConvention.Cdecl)]
            internal static extern IntPtr Data(IntPtr items, int index);

            [SuppressUnmanagedCodeSecurity, DllImport(ApiNative.Library, EntryPoint = "qs_api_QModelRoleData_index_setData", CallingConvention = CallingConvention.Cdecl)]
            internal static extern void SetData(IntPtr items, int index, IntPtr value);
        }
    }
}
