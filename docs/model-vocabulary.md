# Model vocabulary

The binding is generated from the checked-in `model/*.json`, and a declaration only gets into a
model when the types it exposes have a spelling the model can express; an unsupported type drops the
declaration, or just the parameter when it is a defaulted trailing one. That set of spellings is the
model vocabulary. It is deliberately small: a type outside it is dropped during extraction rather
than guessed at, which is what keeps the model bounded and the output reproducible.

Four files own it:

| file | what it decides |
|---|---|
| `gen/ClangExtractor.cs` (`ModelName`, `SupportedType`, `Accept`) | whether a clang type has a model spelling, and so whether the declaration is kept at all |
| `gen/ApiModel.cs` (`ApiTypes.Managed`, `BuildVocabulary`/`SupportedTypes`, `ApiTypes.RuntimeStructs`) | what a model spelling means in C#, which spellings are supported, and which Qt classes are value structs |
| `gen/Core/BindingModel.cs` and `gen/Emitters/ContainerGlueEmitter.cs` (the container helper writers) and `gen/Types/*.cs` (the regex-registered `[TypeHandler]` classes) | the emitted managed signature and the marshalling behind it |

The code generator selects a model type's handler with the regular expressions declared by
`[TypeHandler]`; the registry is built by reflection at startup. The handler owns the managed, ABI,
C++, container-shape and marshalling decisions for its spelling, so adding a type is one small
class in `gen/Types/`, not another branch in every parallel mapping function.

## What the vocabulary covers today

| model spelling | managed spelling | how it crosses |
|---|---|---|
| `bool`, `int`, `float`, `double`, the integer typedefs (`short`, `unsigned short`, `long`, `unsigned long`, `long long`, `unsigned long long`, `char`, `unsigned char`) | the matching C# primitive (`long long` is `long`, `unsigned char` is `byte`, `char` is `sbyte`) | by value; `long`/`unsigned long` are pinned to 32 bits, the MSVC width the model is extracted with |
| `QString`, `QStringView`, `QAnyStringView`, `QLatin1StringView`, a const `char*` | `string` | UTF-16 across the ABI |
| `QStringList`, and any `QList<QString>` | `List<string>`; a parameter is `IReadOnlyList<string>` | `QStringList` keeps its own name in the model; the runtime builds a native `QStringList` per call (`runtime/ApiRuntime.cs`, `native/QtSharpApiRuntime.cpp`) |
| `QList<E>` | `List<E>`; a parameter is `IReadOnlyList<E>` | generated per-element helpers (`qs_api_list_<stem>_*`); an `IReadOnlyList` parameter accepts both `List<T>` and `T[]` |
| `QSet<E>` | `HashSet<E>`; a parameter is `IReadOnlySet<E>` | generated per-element helpers (`qs_api_set_<stem>_*`); the read side walks the iterator because a set has no index |
| `QMap<K, V>`, `QHash<K, V>` | `Dictionary<K, V>`; a parameter is `IReadOnlyDictionary<K, V>` | generated per-key/value helpers |
| `QPair<A, B>` (`std::pair`) | `ValueTuple<A, B>` | generated two-field helpers (`qs_api_pair_<stem>_*`); ValueTuple gives the same structural equality and hashing |
| `std::optional<T>` | `T?` for a C# value type, a nullable reference otherwise | generated optional helpers (`qs_api_optional_<stem>_*`); only a leaf `T` is accepted |
| `QUuid` | `Guid` | erased; the Qt-only operations are extensions on `Guid` (`runtime/QtCore/Uuid.cs`) |
| `QChar` | `char`; a `QChar*` buffer is `string` | erased; the Qt-only operations are extensions on `char` (`runtime/QtCore/Char.cs`) |
| `QByteArrayView`, `uchar*` | `byte[]` | a buffer with its length (passed separately for `uchar*`); `QByteArray` itself is a bound class, not `byte[]` |
| `QVariant` | `object` | the value is unwrapped to its BCL shape, and boxed back on the way in |
| `T*` where T is a bound class | the wrapper class, or `IntPtr` when the pointee is deliberately opaque | a handle; ownership follows the wrapper rule described with the smart pointers |
| `T*` where T is a scalar or a runtime struct | `T[]` | an input array, or an out buffer, when Qt passes the length separately |
| a runtime struct (`ApiTypes.RuntimeStructs`: `QPoint`, `QRect`, `QColor`, `QDate`, `QModelIndex`, …) | a C# struct | by value; equality and hashing stay Qt's |
| an enum or a `QFlags` | a C# enum or flags enum | as its integer |
| a `std::chrono` duration | `TimeSpan` | nanoseconds on the ABI, converted at the call |
| `void*` | `IntPtr` | a raw handle with nothing to dereference; an opaque user-data slot may carry a Qt object or a managed token instead (see [opaque pointer payloads](api-guide.md#opaque-pointer-payloads)) |
| a span view (`QModelRoleDataSpan`) | `Span<E>` (writable) or `ReadOnlySpan<E>` | Qt supplies the requested roles, the callee fills the data, and the data is copied back; parameter-only, because a returned span would borrow the call's storage |
| a C function type, `ret(*)(T1,T2)` | `Action<...>`/`Func<...,R>` in both positions | a rooted managed thunk, or a wrap of the returned address; see [Function types](#function-types) |
| `QFunctionPointer` | the `QtSharp.QtCore.QFunctionPointer` struct in both positions | an address carrier: explicit `IntPtr` casts and `As<TDelegate>()` supply the meaning at the call site |

Containers are converted element by element. Each distinct container spelling that actually occurs
in the model produces its own set of native entry points — `qs_api_list_<stem>_new`, `_append`,
`_count`, `_at`, `_free`, the set equivalents that `_insert` and walk the iterator, and the
map/hash equivalents that walk the keys and values by index. There is no generic container
marshaller. That is what "element glue" means here: a container spelling is a mapping plus a
helper set per element type in use, plus the tests that exercise them. The model records only the
spellings that occur, so the helper set stays bounded by the model.

`QList` and `QSet` share the element codec and differ in two places only: the native operation
that adds an element (`append` versus `insert`) and the managed collection an element sequence
surfaces as (`List<E>` versus `HashSet<E>`). `QSet` is unordered, so its `_at` walks the iterator
to reach the element at an index rather than calling `at(i)`.

A container in **parameter** position is the read-only interface for its kind
(`IReadOnlyList<E>`, `IReadOnlySet<E>`, `IReadOnlyDictionary<K, V>`), so a `List<T>`, a `T[]`, a
`HashSet<T>` or a `Dictionary<K, V>` can be passed without an overload. A container in **return**
position is the concrete BCL type, so the caller owns a mutable snapshot. `std::optional<T>` is
`T?` for a C# value type and a nullable reference otherwise (the empty optional is the null value);
its payload is a leaf, and it is not supported in signals or virtual slots because the meta-object
and the dispatch slot have no has-value state.

Nesting follows the position, because the managed type decides what can be nested safely:

* a **list element** and a **map value** may be another container or a pair
  (`QList<QList<int>>` is `List<List<int>>`, `QHash<int, QHash<T, QVariant>>` is
  `Dictionary<int, Dictionary<T, object>>`, `QList<QPair<double, QPointF>>` is
  `List<ValueTuple<double, QPointF>>`);
* a **set element** or a **map key** may be a pair but not a container: `ValueTuple` has structural
  equality and hashing, while a `List`/`HashSet`/`Dictionary` has reference equality, so
  `QSet<QList<int>>` and `QHash<QList<int>, V>` stay unbound;
* a **pair's halves** are leaves (scalars, strings, enums, value structs, boxed values, class
  pointers, `QVariant`), not another container or pair.

`QMultiMap`/`QMultiHash` remain unbound: they are different classes with a different key/value
shape, and no bound API needs them.

## Span views

`QModelRoleDataSpan` is neither a container nor a template specialization: it is a non-owning
two-word view (`data()` and `size()`) over `QModelRoleData`, which itself is an `int` role and a
`QVariant`. The extractor used to reject the parameter type and silently drop every declaration
that took one, which is how `multiData` disappeared from the model. Span views are now a category
of their own:

- `ApiTypes.SpanViews` names the C++ class, its element and the managed marshaller. The first
  entry is `QModelRoleDataSpan`, projected to `Span<QModelRoleData>`; `ReadOnlySpan` is the
  spelling for a future read-only view.
- `gen/Types/SpanViews.cs` holds the generic type handler and parameter handler. The parameter
  handler builds a native element array from the requested roles, passes the two-word POD, copies
  the data the callee filled back after the call and frees the array in a `finally`. Nothing in it
  is specific to `multiData`.
- The element projection lives in `runtime/QtCore/QModelRoleData.cs`: a managed
  `QModelRoleData` (`Role` read-only, `Data` an `object`) plus the native role/data/setData
  accessors. The native half of the projection is in `native/QtSharpApiRuntime.cpp`.
- Virtual dispatch is generic too: a span parameter is copied into a managed array before the
  override runs, and the array is copied back into Qt's span afterwards. This is the same
  copy-in/copy-out contract as a direct call, and it is why a C# model can override `multiData`
  with `Span<QModelRoleData>`.
- A span view is a **parameter-only** spelling. A returned span would borrow storage whose
  lifetime the binding cannot extend, so the extractor rejects it.

Adding another span view is one registry row plus its element projection; there is no new branch
in the emitters and no interface-specific code. The same change also fixed a general gap in the
struct emitter: a runtime struct's method now honors the parameter postlude and cleanup phases
(the copy-back and the native free), which previously only class wrappers did.

## Function types

A function type is part of the vocabulary in both directions. The model spelling is Qt's own
without the parameter names: `ret(*)(T1,T2)`, and `void(*)()` when there are no arguments. A typedef
resolves to that spelling too, so `QEasingCurve::EasingFunction`, `QtMessageHandler` and
`QImageCleanupFunction` do not appear in the model under their typedef names; the typedef's spelling
is kept in the parameter object's `cpp` field instead, for the native glue's `reinterpret_cast`.

`QFunctionPointer` is the deliberate exception. Qt documents it as "a pointer to a function" without
promising a signature, and the APIs that use it - `QLibrary::resolve`,
`QGuiApplication::platformFunction`, `QOpenGLContext::getProcAddress` - hand back an address the
binding cannot call on its own. It keeps its own name in the model, the way a named `QFlags` typedef
does, and it maps to the hand-written `QtSharp.QtCore.QFunctionPointer` struct
(`runtime/QtCore/QFunctionPointer.cs`): a one-field carrier for the address, in both positions. That
is the C++ situation restated - the typedef carries no signature, so the signature lives at the call
site. The struct offers an explicit conversion from and to `IntPtr`, equality by address, and
`As<TDelegate>()`/`TryAs<TDelegate>()` for the opt-in call. `As` goes through the same
registry-aware wrap as the typed returns, so an address this binding installed resolves to the
original delegate instance; a foreign address is marshalled with the platform's default calling
convention and its wrapper is memoized per address and delegate type. A constructed generic delegate
(`Func<double, double>`) cannot go through
`Marshal.GetDelegateForFunctionPointer` - the marshaller rejects generic delegate types - so the
struct bridges those with a `calli` over the same signature; that path accepts the blittable C ABI
shapes (scalars other than `bool`/`char`, enums, pointers). The generated extern still crosses the
ABI as `IntPtr`: the carrier is one field, and the wrapper unwraps it at the call.

A concrete function type, by contrast, is the delegate Qt declared:

* **Parameter.** The managed side is an `Action` (void return) or `Func<..., R>`, so
  `QEasingCurve.SetCustomType` takes a `Func<double, double>` and the call site stays ordinary
  C#. The generated code passes a thunk to Qt, and the runtime registry keeps that thunk and the
  caller's delegate reachable.
* **Return.** The managed side is the same delegate type. `QEasingCurve.CustomType()` returns the
  `Func<double, double>` that `SetCustomType` installed - the registry's reverse lookup returns the
  very instance, which a test can check with `ReferenceEquals` - and `qInstallMessageHandler`
  returns the previous handler as an `Action<...>` (`null` when Qt had none). A null address is
  `null`. An address that was installed by native code has no managed instance to look up; the
  generated thunk marshals it with the signature Qt declared, and that contract is all the binding
  has: a stale or dangling pointer is a process crash, not an exception. This is the same trust
  PySide6 and PyQt6 place in the declaration when they turn an address into a callable.
  Identity is a property of this binding's registry: a native-installed pointer returns a wrapper
  over the same address, so the behaviour is the same, but it is not the same object as any
  delegate the caller holds.

The callback's own signature has a small vocabulary, because the thunk has to convert every value
without a native helper:

* arguments: scalars, enums and `QFlags`, `QString`, and any pointer (`T*` crosses as `IntPtr`).
  A pointer or reference to a class the model does not bind is the one argument that loses its
  declared spelling: it crosses as `void*`, i.e. `IntPtr` too. `qInstallMessageHandler`'s
  `const QMessageLogContext&` is the case that forced this: the class is not published, but Qt
  passes it to every message handler.
* return: `void`, a scalar, an enum/`QFlags`, or a pointer. A `QString`, a container or a class by
  value cannot be returned: the thunk would need Qt's copy/move machinery in a frame it does not
  own.
* a variadic prototype and a callback nested inside another callback are refused.

A `QString` argument is Qt's `const QString&`; the ABI carries the address of the object and the
thunk reads it with `ApiRuntime.ToManagedTransient`, the borrowed counterpart of `ToManaged`, so the
managed string is a copy and Qt's object is not freed. Pointer arguments stay pointers: they point
at memory Qt owns for the duration of the call, and the binding has no way to know its length or
lifetime.

`QMessageLogContext` is worth calling out because it is a visible difference from the other
bindings: PySide6 and PyQt6 publish it as a real type, while here it arrives as the raw `IntPtr` of
its `const&`. The context is deliberately not a root class; a handler that needs the context can
read it through its own interop, but the ordinary use - the message text - is already a `string`.

A callback parameter on a virtual or a signal is not published. A virtual override is dispatched
from a C++ stub with no calling convention of its own, and a signal argument is marshalled through
the meta-object's argument storage; neither path has been taught function types, so those
declarations stay dropped rather than emitting a signature that cannot be called.

Qt's template functor overloads (`QTimer::singleShot(msec, functor)`,
`QMetaObject::invokeMethod(context, functor, type)`) are not declarations the model can hold at all:
they have no exported symbol. The two common ones are bound by hand in
`runtime/QtCore/FunctorInterop.cs` through the native helpers in `native/QtSharpApiRuntime.cpp`.
The functor-based `QObject::connect` overloads stay out because a signal connection is already a
C# event.

### Lifetime

Qt stores only the address, so the delegate cannot be collected while Qt might call it. The
generated thunk and the caller's delegate are rooted in `QtSharp.Runtime.QtCallbackRegistry` for the
lifetime of the process, and the registry is keyed by delegate instance: the same instance always
gives the same address, and two equal lambdas are two different routines. That identity is required
by `qAddPostRoutine`/`qRemovePostRoutine`, which hand Qt the same routine twice and expect Qt to
match it.

Rooting forever is the safe direction (a delegate released late, never early), but it has the same
caveat every binding has: a native object can outlive its managed wrapper. A `QEasingCurve` kept by
Qt after the C# wrapper is collected still holds the address, and the callback it points at stays
alive with it. PySide6 solves the same problem with a fixed pool of ten static trampolines and frees
a slot on wrapper finalization; the .NET registry has no pool limit, at the cost of not releasing
anything on finalization.

`null` is Qt's `nullptr`: `Qt.QInstallMessageHandler(null)` restores the default handler, and a null
callback parameter is never registered.

## The gap is invisible in the model and in the generated API

When `ModelName` returns null, `SupportedType` rejects the declaration and `Accept` drops it, adding
its type spelling to the `Skipped2` counter. The model never records the declaration, so the
checked-in JSON contains zero occurrences of the spelling and the generated API simply has no such
member. Nothing in either artifact says a method is missing, and a consumer cannot tell "Qt does not
have this" from "the binding does not express this".

The gap is visible only on an extraction run: `ReportCoverage2` prints the twenty most frequent
`blocked by <type> xN` tallies, and `QTSHARP_MODEL_DEBUG=1` prints each skipped declaration with the
type that blocked it. Those logs are not checked in.

A current example bears this out, verified against the Qt 6.12 headers the model is extracted from:

* `QAspectEngine::setRootEntity(QEntityPtr)` / `rootEntity()` (Qt3D) use
  `QSharedPointer<QEntity>`, so those declarations are absent from the Qt3D models.

`QOpenGLContext::extensions()`, `QXYSeries::bestFitLineEquation()` and
`QScreenCapture::maximumFrameRate()` used to be the examples; `QSet`, `QPair` and `std::optional`
entered the vocabulary and those methods are bound now, which is what the rule below is for.

## The rule for adding a spelling

A new spelling is added only when a concrete API that the binding should expose needs it: a root
class's method in a header the model parses, or a call a port in `examples/` (or a downstream consumer)
actually makes. It is never added because the type exists in Qt, because another binding exposes it,
or in anticipation of a module that might need it later.

That means the whole entry, not just the type-name branch:

1. **Find the dropped declaration.** Run extraction (`qtgen extract2`, or `tools/regen-api.ps1`) and
   read the `blocked by` summary, or set `QTSHARP_MODEL_DEBUG=1` for the per-declaration line. Know
   which class and method the spelling costs before adding anything.
2. **Add the model spelling** in `ModelName`, and allow it in `SupportedType` in the positions that
   make sense (parameter, return, both). Whether a type may be returned is a separate question from
   whether it may be passed.
3. **Add the managed spelling and marshalling** in `Classify`/`ManagedType`, plus the native glue
   when the ABI needs one. A container or pointer-shaped type needs element glue; a scalar does not.
4. **Add a test** that exercises the API and checks the value in both directions where both apply.
   The existing container tests are the model to copy: `QList<int>` in `tests/CoreApi.cs`,
   `QList<QGraphicsItem*>` in `tests/GraphicsApi.cs`, `QList<QTableWidgetSelectionRange>` in
   `tests/ValueTypesApi.cs`, a `string[]` return in `tests/CustomModelApi.cs`, the
   `HashSet<QByteArray>` return in `tests/OpenGLFunctionsTests.cs`, the pair/nesting cases in
   `tests/PairContainerApi.cs`, and the nullable return in `tests/OptionalApi.cs`.
5. **Regenerate the checked-in models.** The gate (`tools/regen-api.ps1`) re-extracts and checks the
   split models are byte-identical, so a vocabulary change without regenerated models fails there.

If all five cannot be done, leave the declaration dropped. A spelling half-way into the vocabulary is
worse than an absent method: extraction succeeds, and the failure moves to code generation or to the
first call at runtime, where it is harder to attribute.

## The spellings this policy leaves out

None of these is in the vocabulary today; for `QStringList`, the type is, but none of its methods
are. The sections record what the target would be and what the entry would cost, so the next
concrete need does not have to re-derive it.

### `QSharedPointer<T>`, `QPointer<T>`, `QScopedPointer<T>`

All three are class templates, so they are dropped the same way the other unbound class templates
are. Ownership has to be
decided before any of them gets a managed spelling, because the current rule has no room for a
reference-counted pointer: a wrapper that C# created deletes its object unless Qt took it over (a
parent, a layout, a scene, a view), the generated destructor asks `QObject::parent()` first, and the
`Owned` flag on a root is false for the classes the binding must never delete (events, graphics items,
objects Qt owns). None of that answers who owns such a pointer in a parameter or a return, whether a
managed wrapper may release the last reference, how a `QPointer` that goes null when its object dies
relates to the wrapper's liveness check, or how a `QScopedPointer` transfer would work. Until those
answers exist, a spelling would be a leak or a double free waiting to happen.

Upstream gives no ready-made rule either: PyQt6 does not bind `QSharedPointer`, and PySide6 binds
only part of the pointer family.

The concrete candidates are in Qt3D. `QAspectEngine::setRootEntity(QEntityPtr)` and `rootEntity()`
use the public typedef `QEntityPtr = QSharedPointer<QEntity>`, and `QTextureData::imageData()`
returns `QList<QTextureImageDataPtr>`; the typedefs resolve to the smart-pointer specialization, so
those declarations and that method are dropped. No port calls them today — the Qt3D examples go through
`Qt3DWindow::setRootEntity`, which takes a raw `QEntity *` — so the ownership question can wait for a
port that actually needs one. Add a spelling only together with the ownership rule and a test.

### `QStringList` methods (`join`, `filter`, `replaceInStrings`, …)

`QStringList` is erased to `string[]` by `ApiTypes.Managed`, and the binding has no `QStringList`
class: the model uses the spelling in signatures, but does not publish a class for it. Its methods
therefore do not exist. A returned list is copied into a fresh array and the native list is freed, so
changing that array does not change anything on the Qt side.

The policy is a static extension class over `string[]`, added one method at a time, only when a port
needs that method. `string.Join` covers `join`, and LINQ covers the common `filter`/`replaceInStrings`
uses. `runtime/QtCore/Char.cs` and `runtime/QtCore/Uuid.cs` are the precedent for Qt-only extensions
on BCL types. There is no such extension class in `runtime/` today.

## `QBindable` is not a vocabulary target

The generator used to carry a return-only `QBindable<T>` handle for the `bindableFoo()` accessors.
It was removed from the public API (issue #25): it exposed only `Value` (get/set) and `Dispose`,
while the parts that make a bindable distinct (`setBinding`, `onValueChanged`, `hasBinding`, …) were
not bound.

The supported way to read and write a property is the normal accessor (and the generated property,
where there is one), with the property's NOTIFY signal for change notification where it declares
one. Do not add vocabulary on top of the `QBindable` handle.
