using System;
using System.Collections.Generic;

// void* has no type, so a model index's internal pointer is what the model makes of it. These
// checks pin the two supported payloads: a managed object (a rooted token) and a bound Qt object
// (its native handle). They also pin the rule that a pointer this binding did not issue is left
// alone - TryGetPayload must miss, not dereference it.
[Test("test-void-pointer")]
public static class VoidPointerApi
{
    sealed class Node
    {
        public string Name;
    }

    sealed class PayloadModel : QAbstractTableModel
    {
        readonly object[] items;
        readonly Dictionary<object, IntPtr> tokens = new(ReferenceEqualityComparer.Instance);

        public PayloadModel(params object[] items) => this.items = items;

        public override QModelIndex Index(int row, int column = 0, QModelIndex parent = default)
        {
            if (row < 0 || row >= items.Length || column != 0)
                return default;
            // One token per node, not per cell: Qt asks for the same index many times, and each
            // CreateIndex(object) call roots a fresh token.
            if (!tokens.TryGetValue(items[row], out var token))
            {
                token = items[row].ToVoidPointer();
                tokens[items[row]] = token;
            }
            return CreateIndex(row, column, token);
        }

        public override int RowCount(QModelIndex parent = default) => parent.IsValid() ? 0 : items.Length;

        public override int ColumnCount(QModelIndex parent = default) => 1;

        public override object Data(QModelIndex index, int role = default) => null;

        public void ReleaseTokens()
        {
            foreach (IntPtr token in tokens.Values)
                ManagedPayload.Release(token);
            tokens.Clear();
        }
    }

    public static int Run(TestContext context)
    {
        int baseline = ManagedPayload.Count;

        // --- a managed object survives as long as its token does, and a GC does not move it away
        var node = new Node { Name = "payload" };
        var managed = new PayloadModel(node);
        var managedIndex = managed.Index(0, 0);
        context.Check(managedIndex.IsValid(), "the model produced an index");
        context.Check(managedIndex.InternalPointer().TryGetPayload<Node>(out var back)
                      && ReferenceEquals(back, node),
            "a managed node comes back through the token");
        context.Check(ManagedPayload.IsToken(managedIndex.InternalPointer()),
            "the managed payload is a tagged token, not a native address");

        for (int round = 0; round < 3; round++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        context.Check(managedIndex.InternalPointer().TryGetPayload<Node>(out var afterGc)
                      && ReferenceEquals(afterGc, node),
            "the token roots the node across a full GC");
        context.Check(ManagedPayload.Count == baseline + 1, "the index owns exactly one token");

        ManagedPayload.Release(managedIndex.InternalPointer());
        context.Check(!managedIndex.InternalPointer().TryGetPayload<Node>(out _),
            "a released token resolves to nothing");
        context.Check(!managedIndex.InternalPointer().TryGetPayload<QObject>(out _),
            "a released token is never handed to QObject.FromHandle");
        context.Check(ManagedPayload.Count == baseline, "releasing the token drops the root");
        managed.ReleaseTokens();
        managed.Dispose();

        // --- CreateIndex(object) is the same token, allocated for a caller that does not cache one
        using (var oneShotModel = new PayloadModel())
        {
            var oneShotNode = new Node();
            var oneShot = oneShotModel.CreateIndex(0, 0, oneShotNode);
            context.Check(oneShot.InternalPointer().TryGetPayload<Node>(out var oneShotBack)
                          && ReferenceEquals(oneShotBack, oneShotNode),
                "CreateIndex(object) accepts a managed payload");
            ManagedPayload.Release(oneShot.InternalPointer());
            context.Check(ManagedPayload.Count == baseline, "the one-shot token is gone");
        }

        // --- a bound Qt object stores its native handle; the wrapper cache keeps identity
        using (var item = new QStandardItem("qt payload"))
        using (var qtModel = new PayloadModel())
        {
            var index = qtModel.CreateIndex(0, 0, item);
            context.Check(index.InternalPointer() == item.Handle,
                "a Qt object stores its native handle, not a managed token");
            context.Check(index.InternalPointer().TryGetPayload<QStandardItem>(out var same)
                          && ReferenceEquals(same, item),
                "the same wrapper comes back from a Qt handle");
            context.Check(!index.InternalPointer().TryGetPayload<QObject>(out _),
                "a non-QObject Qt pointer is not probed as a QObject");
            context.Check(ManagedPayload.Count == baseline, "a Qt handle allocates no token");
        }

        var qobject = new QObject();
        using (var qtModel = new PayloadModel())
        {
            var index = qtModel.CreateIndex(0, 0, qobject);
            context.Check(index.InternalPointer() == qobject.Handle,
                "a QObject stores its native handle");
            context.Check(index.InternalPointer().TryGetPayload<QObject>(out var same)
                          && ReferenceEquals(same, qobject),
                "a QObject payload comes back through the wrapper cache");

            // An unwrapped pointer has no provenance the helper can verify: it is a miss rather
            // than a meta-object dereference. The caller that knows the native type can wrap it.
            ApiRuntime.Forget(qobject.Handle, qobject);
            context.Check(!qobject.Handle.TryGetPayload<QObject>(out _),
                "an unwrapped pointer is not probed as a QObject");
            var rebuilt = QObject.FromHandle(qobject.Handle);
            context.Check(rebuilt != null && rebuilt.Handle == qobject.Handle,
                "the typed FromHandle still wraps a known QObject");
        }

        // --- foreign and null pointers are misses, never dereferences
        context.Check(!IntPtr.Zero.TryGetPayload<object>(out _), "a null pointer is not a payload");
        var foreign = new IntPtr(0x7FFF_0000_1234);
        context.Check(!foreign.TryGetPayload<object>(out _),
            "a foreign pointer is a miss (no GCHandle, no dereference)");
        context.Check(!foreign.TryGetPayload<QObject>(out _),
            "a foreign pointer is not probed as a QObject either");

        // --- a proxy has its own internal pointer; mapToSource reaches the source payload
        var proxyNode = new Node();
        var source = new PayloadModel(proxyNode);
        using (var proxy = new QSortFilterProxyModel())
        {
            proxy.SetSourceModel(source);
            var proxyIndex = proxy.Index(0, 0);
            var sourceIndex = proxy.MapToSource(proxyIndex);
            context.Check(sourceIndex.InternalPointer().TryGetPayload<Node>(out var fromSource)
                          && ReferenceEquals(fromSource, proxyNode),
                "mapToSource reaches the source model's payload");
            context.Check(!proxyIndex.InternalPointer().TryGetPayload<Node>(out _),
                "the proxy's own internal pointer is not the source payload");
            ManagedPayload.Release(sourceIndex.InternalPointer());
        }
        source.ReleaseTokens();
        source.Dispose();
        context.Check(ManagedPayload.Count == baseline, "the proxy path leaves no token behind");

        return context.ExitCode;
    }
}
