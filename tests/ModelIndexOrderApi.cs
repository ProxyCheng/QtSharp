using System;
using System.Collections.Generic;

// Qt 6.8 made QModelIndex strongly ordered; the binding derives all four C# operators from one
// native three-way compare, the same way != derives from ==. The order is Qt's: row, column,
// internal id, then the model pointer.
[Test("test-modelindex-order")]
public static class ModelIndexOrderApi
{
    public static int Run(TestContext context)
    {
        using var model = new QStandardItemModel(2, 2);
        var a = model.Index(0, 0);
        var b = model.Index(0, 1);
        var c = model.Index(1, 0);
        context.Check(a.IsValid() && b.IsValid() && c.IsValid(), "the model produced valid indexes");

        var same = model.Index(0, 0);
        context.Check(typeof(IComparable<QModelIndex>).IsAssignableFrom(typeof(QModelIndex)),
            "QModelIndex implements IComparable<QModelIndex>");
        context.Check(a.CompareTo(same) == 0 && a == same, "equal indexes compare equal");
        context.Check(a < b, "(0,0) < (0,1) by column");
        context.Check(b < c, "(0,1) < (1,0) by row");
        context.Check(a < c && a <= c, "ordering is transitive");
        context.Check(!(b < a) && !(c < b), "ordering is antisymmetric");

        context.Check(a <= b && b > a && b >= a, "<=, > and >= agree with <");
        context.Check(a <= same && a >= same && !(a < same) && !(a > same),
            "an index is neither below nor above an equal index");
        context.Check((a != b) == !(a == b), "!= is the negation of ==");

        var invalid = default(QModelIndex);
        context.Check(invalid < a, "the invalid index sorts before a valid one");
        context.Check(invalid.CompareTo(invalid) == 0, "two invalid indexes compare equal");

        var sorted = new List<QModelIndex> { c, b, a };
        sorted.Sort();
        context.Check(sorted[0] == a && sorted[1] == b && sorted[2] == c,
            "List.Sort uses Qt's order");

        // The last key is the model pointer, so the direction across two models is not stable.
        // What must hold is the total order itself: exactly one side is smaller, and CompareTo
        // is antisymmetric.
        using var other = new QStandardItemModel(1, 1);
        var o = other.Index(0, 0);
        context.Check(a.CompareTo(o) == -o.CompareTo(a), "cross-model CompareTo is antisymmetric");
        context.Check((a < o) != (o < a) || a == o, "cross-model < agrees with CompareTo");

        return context.ExitCode;
    }
}
