using System;
using System.Collections.Generic;
using System.Text.Json;

// A span view is a Qt class that borrows a contiguous array for the duration of a call
// (QModelRoleDataSpan is the first one). The model spelling is the class name; the managed
// spelling is the BCL Span of the projected element (ApiTypes.SpanViews holds the projection).
// The C ABI carries a two-word POD because the native glue reconstructs Qt's span from it.
//
// The handler is driven by the registry: the pattern only narrows the candidates, CanHandle is
// the registry lookup, and the ABI/C++ spellings come from the entry. Adding another view is a
// registry row plus its element projection and native accessors - there is no per-interface
// branch here or in the emitters.
//
// The element is copied in and out at the boundary: a managed QModelRoleData has a Role and an
// object Data, while Qt's element has an int and a QVariant. The copy is deliberate - the
// alternative would expose a native pointer as a ref struct and make every element access a
// native call.
namespace QtSharp.Generator
{
public sealed partial class TypeSystem
{
    [TypeHandler(@"^Q\w+(Span|View)$", 5)]
    sealed class SpanViewHandler : TypeHandler
    {
        public override bool CanHandle(string t) => ApiTypes.IsSpanView(t);
        public override bool IsSpanView(string t) => ApiTypes.IsSpanView(t);
        public override string SpanMarshaller(string t) => ApiTypes.SpanMarshallerOf(t);
        public override string ManagedType(string t) => ApiTypes.Managed(t, ClassNames);
        public override string NativeParamType(string t)
            => "QtSharp.QtCore." + ApiTypes.SpanViewOf(t).AbiType;
        public override string NativeRetType(string t) => "IntPtr";
        public override string CppAbiType(string t) => ApiTypes.SpanViewOf(t).AbiType;
        public override string CppCtorParamType(string t) => ApiTypes.SpanViewOf(t).AbiType;
        public override string CppVirtualParamType(string t) => ApiTypes.SpanViewOf(t).CppName;
        public override string DefaultValue(string t) => "default";
        // The C++ helpers receive the POD, convert it back to Qt's own span, and call the API.
        public override string CppArg(string t, string name, string defaultCpp)
        {
            var view = ApiTypes.SpanViewOf(t);
            return $"{view.CppName}(static_cast<{view.ElementCpp}*>({name}.data), {name}.size)";
        }
        public override string RetToManaged(string t, string call)
            => throw new InvalidOperationException(
                "A span view is a borrowed parameter only; a return would outlive its storage.");
    }

    [ParamHandler(5)]
    sealed class SpanParamHandler : ParamHandler
    {
        public override bool CanHandle(JsonElement p) => S.IsSpanView(PType(p));
        public override string ManagedType(JsonElement p) => S.ManagedType(PType(p));
        public override string Signature(JsonElement p)
            => $"{ManagedType(p)} {SafeName(PName(p))}";
        public override string NativeType(JsonElement p)
            => "QtSharp.QtCore." + ApiTypes.SpanViewOf(PType(p)).AbiType;
        public override IEnumerable<string> NativeParams(JsonElement p)
            => new[] { $"{NativeType(p)} {SafeName(PName(p))}" };
        public override IEnumerable<string> CppParams(JsonElement p)
            => new[] { $"{ApiTypes.SpanViewOf(PType(p)).AbiType} {NativeName(PName(p))}" };
        public override IEnumerable<string> CppArgs(JsonElement p)
            => new[] { S.CppArg(PType(p), NativeName(PName(p))) };
        public override IEnumerable<string> AbiArgs(JsonElement p)
            => new[] { NativeName(PName(p)) };
        public override string CppParamType(JsonElement p)
            => ApiTypes.SpanViewOf(PType(p)).AbiType;
        public override string CppArg(JsonElement p)
            => S.CppArg(PType(p), NativeName(PName(p)));
        public override string CppCtorParamType(JsonElement p)
            => ApiTypes.SpanViewOf(PType(p)).AbiType;
        public override string CppCtorArg(JsonElement p) => NativeName(PName(p));
        public override string TypeKey(JsonElement p) => ManagedType(p);

        public override (List<string> Prelude, List<string> Args, List<string> Postlude, List<string> Cleanup)
            Marshal(JsonElement p, string name)
        {
            string local = "__span_" + name;
            string marshaller = SpanMarshaller(PType(p));
            return (new List<string>
                {
                    $"var {local} = {marshaller}.New({name});",
                },
                new List<string> { local },
                new List<string>
                {
                    $"{marshaller}.ReadBack({local}, {name});",
                },
                new List<string>
                {
                    $"{marshaller}.Free({local});",
                });
        }
    }
}
}
