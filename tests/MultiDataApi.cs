using System;

// QAbstractItemModel::multiData is the batch form of data(): a view asks for several roles at
// once and the model fills a borrowed span. The binding projects that span to the managed
// Span<QModelRoleData>; these checks exercise the native default, a managed override, the
// QStandardItemModel override, the index conveniences and the copy-back.
[Test("test-multidata")]
public static class ApiMultiDataDemo
{
    sealed class RoleTableModel : QAbstractTableModel
    {
        readonly string[] rows = { "alpha", "beta" };
        public int MultiDataCalls;

        public override int RowCount(QModelIndex parent = default) => rows.Length;

        public override int ColumnCount(QModelIndex parent = default) => 1;

        public override object Data(QModelIndex index, int role = default)
            => role == 0 && index.IsValid() ? rows[index.Row()] : null;

        public override void MultiData(QModelIndex index, Span<QModelRoleData> roleDataSpan)
        {
            MultiDataCalls++;
            for (int i = 0; i < roleDataSpan.Length; i++)
                roleDataSpan[i].Data = Data(index, roleDataSpan[i].Role);
        }
    }

    sealed class DefaultTableModel : QAbstractTableModel
    {
        public override int RowCount(QModelIndex parent = default) => 1;

        public override int ColumnCount(QModelIndex parent = default) => 1;

        public override object Data(QModelIndex index, int role = default)
            => role == 0 ? "default" : null;
    }

    sealed class BaseCallingModel : QAbstractTableModel
    {
        public bool BaseCalled;

        public override int RowCount(QModelIndex parent = default) => 1;

        public override int ColumnCount(QModelIndex parent = default) => 1;

        public override object Data(QModelIndex index, int role = default)
            => role == 0 ? "base" : null;

        public override void MultiData(QModelIndex index, Span<QModelRoleData> roleDataSpan)
        {
            BaseCalled = true;
            base.MultiData(index, roleDataSpan);
        }
    }

    sealed class IncomingDataModel : QAbstractTableModel
    {
        public object Seen;

        public override int RowCount(QModelIndex parent = default) => 1;

        public override int ColumnCount(QModelIndex parent = default) => 1;

        public override object Data(QModelIndex index, int role = default) => null;

        public override void MultiData(QModelIndex index, Span<QModelRoleData> roleDataSpan)
        {
            Seen = roleDataSpan[0].Data;
            roleDataSpan[0].Data = "after";
        }
    }

    public static int Run(TestContext context)
    {
        // A managed override: the span arrives as a managed Span over a copy, and the values it
        // sets are copied back to Qt before the native call returns.
        using (var model = new RoleTableModel())
        {
            QModelIndex index = model.Index(0, 0);
            var roles = new[] { new QModelRoleData(0), new QModelRoleData(1) };
            index.MultiData(roles);

            context.Check(model.MultiDataCalls == 1,
                $"Qt called the managed multiData override ({model.MultiDataCalls} call(s))");
            context.Check((string)roles[0].Data == "alpha",
                $"the override filled the display role (got '{roles[0].Data}')");
            context.Check(roles[1].Data == null,
                $"a role with no data stayed invalid (got '{roles[1].Data}')");
            context.Check(roles[0].Role == 0 && roles[1].Role == 1,
                "the requested roles are unchanged");

            // A second call must not see the previous result: the span is rebuilt from the
            // native request, and the override writes the current value again.
            var second = new[] { new QModelRoleData(0) };
            index.MultiData(second);
            context.Check((string)second[0].Data == "alpha",
                $"a repeated call returns the current value (got '{second[0].Data}')");
        }

        // The default implementation calls data() for every role in the span.
        using (var model = new DefaultTableModel())
        {
            var roles = new[] { new QModelRoleData(0), new QModelRoleData(7) };
            model.Index(0, 0).MultiData(roles);
            context.Check((string)roles[0].Data == "default",
                $"the native default fills the data role (got '{roles[0].Data}')");
            context.Check(roles[1].Data == null,
                $"the native default leaves an unknown role invalid (got '{roles[1].Data}')");
        }

        // An override can chain to Qt's implementation; the binding marshals the same span for
        // the base call and copies the base's answer back into the managed span.
        using (var model = new BaseCallingModel())
        {
            var roles = new[] { new QModelRoleData(0) };
            model.Index(0, 0).MultiData(roles);
            context.Check(model.BaseCalled && (string)roles[0].Data == "base",
                $"base.multiData filled the span (got '{roles[0].Data}')");
        }

        // QStandardItemModel has a native multiData override; no managed code is involved.
        using (var model = new QStandardItemModel(1, 1))
        {
            model.SetItem(0, 0, new QStandardItem("item"));
            var roles = new[] { new QModelRoleData(0) };
            model.Index(0, 0).MultiData(roles);
            context.Check((string)roles[0].Data == "item",
                $"QStandardItemModel's native multiData supplied the item (got '{roles[0].Data}')");
        }

        // The QPersistentModelIndex convenience forwards through the same virtual.
        using (var model = new RoleTableModel())
        {
            var persistent = new QPersistentModelIndex(model.Index(1, 0));
            var roles = new[] { new QModelRoleData(0) };
            persistent.MultiData(roles);
            context.Check((string)roles[0].Data == "beta",
                $"QPersistentModelIndex.multiData reached the model (got '{roles[0].Data}')");
        }

        // The span is in/out: a caller's existing Data reaches the callee, and the value the
        // callee writes comes back. This is the same direction pair a view's reused span uses.
        using (var model = new IncomingDataModel())
        {
            var roles = new[] { new QModelRoleData(5) { Data = "before" } };
            model.Index(0, 0).MultiData(roles);
            context.Check((string)model.Seen == "before",
                $"the callee sees the caller's data (got '{model.Seen}')");
            context.Check((string)roles[0].Data == "after",
                $"the callee's data is copied back (got '{roles[0].Data}')");
        }

        // An empty span is the boundary case: the native side must get a null pointer and zero
        // count, and no element conversion runs in either direction.
        using (var model = new RoleTableModel())
        {
            var roles = Array.Empty<QModelRoleData>();
            model.Index(0, 0).MultiData(roles);
            context.Check(model.MultiDataCalls == 1 && roles.Length == 0,
                "an empty span crosses both directions without an element");
        }

        return context.ExitCode;
    }
}
