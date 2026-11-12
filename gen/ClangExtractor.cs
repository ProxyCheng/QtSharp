using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using ClangSharp.Interop;

// The ClangSharp front end: the same model, read out of libclang instead of CppSharp's AST
// projection.
//
// Everything downstream of "the AST has been read" is shared with ApiModel.cs - the model shape,
// the ordering rules, the serializer, the signal scanner - so the two extractors can be diffed
// byte for byte while the CppSharp one is retired. What is *not* shared is exactly the layer that
// kept breaking: no Driver, no Module, no pass chain, no Type.Desugar(), no cross-TU declaration
// identity. A libclang cursor is a plain value and one parse of one translation unit is
// reproducible by construction.
public static partial class ApiModel
{
    // ------------------------------------------------------------------ extract2 entry
    public static int RunExtract2(string modelPath, ExtensionModule module = null)
    {
        // Extraction is the one host-dependent part of the generator: the clang invocation uses
        // MSVC compatibility flags, and the checked-in model is the Windows one. The platforms
        // answer through HostPlatform.<platform>.cs.
        if (!HostPlatform.CanExtract)
        {
            HostPlatform.ReportExtractionUnsupported();
            return 1;
        }

        var clock = Stopwatch.StartNew();
        CurrentModule = module;
        if (module != null)
            Console.WriteLine($"[model2] extracting the '{module.Name}' extension module ({module.Roots.Length} class(es))");
        DropStaleIncludeEntries();

        foreach (var root in ActiveRoots)
        {
            var header = Path.Combine(QtLibrary.QtIncludeRoot, root.Module, root.Header);
            if (!File.Exists(header))
            {
                Console.WriteLine($"[model2] FAILED: {root.Class} is declared in {root.Module}/{root.Header}, which does not exist");
                return 1;
            }
        }

        // All roots in one translation unit: the first header is the source file, the rest are
        // pre-included. This is the configuration CppSharp could not parse reproducibly; here the
        // parse is a straight function of its inputs.
        var headers = ActiveRoots.Select(HeaderOf).ToList();
        if (CurrentModule != null)
        {
            foreach (var extra in CurrentModule.ExtraHeaders)
            {
                headers.Add(Path.Combine(QtLibrary.QtIncludeRoot,
                    CurrentModule.QtModules[0], extra));
            }
        }
        headers = headers.Distinct().ToList();
        Console.WriteLine($"[model2] parsing {headers.Count} header(s), {ActiveRoots.Length} class(es), one translation unit");

        using var index = CXIndex.Create(false, false);
        var parseClock = Stopwatch.StartNew();
        var error = CXTranslationUnit.TryParse(index, headers[0], ClangArgs(headers), default,
            CXTranslationUnit_Flags.CXTranslationUnit_SkipFunctionBodies |
            CXTranslationUnit_Flags.CXTranslationUnit_KeepGoing,
            out var tu);
        if (error != CXErrorCode.CXError_Success)
        {
            Console.WriteLine($"[model2] FAILED: {error}");
            ReportDiagnostics(tu);
            return 1;
        }
        using var unit = tu;
        CurrentUnit = tu;
        Console.WriteLine($"[model2] parsed in {parseClock.Elapsed.TotalSeconds:F1}s");
        ReportDiagnostics(tu);

        var index2 = BuildIndex(tu);
        Console.WriteLine($"[model2] indexed {index2.Classes.Count} class(es), {index2.Enums.Count} enum(s)");

        // Copyability is only needed for classes that cross a virtual by value, and that depends
        // on the whole parse: collect it before any class is rendered.
        CollectVirtualValueClasses(index2);

        var part = new ModelPart();
        Skipped2.Clear();
        ClassBases.Clear();
        extensionTree.Clear();

        // Signals are *identified* by the header scan: moc's Q_SIGNALS leaves no trace clang can
        // see, and QT_ANNOTATE_ACCESS_SPECIFIER expands to nothing in a normal build. Their
        // parameters, however, are read out of the AST like every other member's (see
        // SignalFactsOf) - that is what makes a QModelIndex, a QWidget*, an enum or a container
        // expressible in a signal instead of the scalar-only vocabulary the text scan could guess.
        var rootSignals = ActiveRoots
            .Select(r => (r.Module, r.Header))
            .Distinct()
            .SelectMany(h => Program.ScanSignals(h.Module, h.Header))
            .Where(s => RootClasses.Contains(s.ClassName))
            .ToList();

        // Every signal name (published or not) so the *signal* is never also published as a plain
        // callable method: a signal is emit-only API, even when its parameters are beyond the
        // vocabulary.
        var allSignalNames = new HashSet<string>(rootSignals.Select(s => s.ClassName + "::" + s.SignalName));

        // Q_PROPERTY declarations come from the same header scan; which of them can be published
        // is decided per class, once the accessors they name are known.
        var rootProperties = ActiveRoots
            .Select(r => (r.Module, r.Header))
            .Distinct()
            .SelectMany(h => Program.ScanProperties(h.Module, h.Header))
            .Where(p => RootClasses.Contains(p.ClassName))
            .ToList();
        Console.WriteLine($"[model2] scanned {rootProperties.Count} Q_PROPERTY declaration(s)");

        // The methods moc registers in the meta-object. The marker (a Q_SLOTS/slots section,
        // Q_SLOT or Q_INVOKABLE) is invisible to clang, so the header text says which declarations
        // are slots/invokables; the AST supplies their parameters, matched by name and arity.
        var rootSlots = ActiveRoots
            .Select(r => (r.Module, r.Header))
            .Distinct()
            .SelectMany(h => Program.ScanSlots(h.Module, h.Header))
            .Where(s => RootClasses.Contains(s.ClassName))
            .ToList();
        Console.WriteLine($"[model2] scanned {rootSlots.Count} slot/Q_INVOKABLE declaration(s)");

        // One group per header. The grouping only makes the log readable now (the "owned" rule
        // that used to depend on it is gone); the class *order* in the model is sorted anyway.
        foreach (var chunk in ActiveRoots.GroupBy(r => (r.Module, r.Header)))
        {
            // The whole chunk's base lists have to be known before any class is rendered: a chain
            // may be walked in either direction.
            foreach (var root in chunk)
                ClassBases[root.ManagedClass] = TryGetClass(index2, root.Class, out var record)
                    ? BaseNames(record)
                    : new List<string>();

            foreach (var root in chunk)
            {
                if (!TryGetClass(index2, root.Class, out var classRecord))
                {
                    Console.WriteLine($"[model2] WARNING: root class {root.Class} was not found in the parsed headers");
                    continue;
                }
                part.Classes[root.ManagedClass] = ClassJson(classRecord, root, index2, rootSignals, allSignalNames, rootProperties, rootSlots, part.Enums);
            }
            Console.WriteLine($"[model2]   {chunk.Key.Module}/{chunk.Key.Header}: {chunk.Count()} class(es)");
        }

        ReportCoverage2();

        // Every public enum the module declares, not only the ones a published signature happens
        // to mention. Another module that builds on this one may use any of them (Qt3DExtras
        // uses Qt3DRender::QClearBuffers::BufferType, which no Qt3DRender signature references).
        CollectDeclaredEnums(index2, part.Enums);

        // Enums that are part of the published vocabulary but never appear in a signature.
        CollectExtraEnums(index2, part.Enums);

        // The module functions that live outside any class (qCompress, qRegisterResourceData, ...).
        CollectFreeFunctions(index2, part);

        // An extension module contributes only what it declares itself. The core's enums
        // (Qt::Alignment, ...) and its free functions (qVersion, qCompress, ...) are published by the
        // core package already: repeating them here would duplicate the types, and the generated
        // file would carry its own `Qt` class, which would then shadow the core's for every
        // signature that mentions a core enum.
        if (CurrentModule != null)
        {
            // Keep this module's enums and those of the modules it builds on; drop the core's
            // (Qt::Alignment and friends are published by the core assembly already). A
            // dependency enum is not emitted by this package, only used to type its signatures.
            var allowed = new HashSet<string>(
                ModuleClosure(CurrentModule).Select(m => m.Name), StringComparer.Ordinal);
            foreach (var key in part.Enums.Keys
                         .Where(k => part.Enums[k].Module == null
                                     || !allowed.Contains(part.Enums[k].Module))
                         .ToList())
                part.Enums.Remove(key);
            part.Functions.Clear();
        }

        var text = part.Serialize();
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(modelPath)));
        File.WriteAllText(modelPath, text);
        Console.WriteLine($"[model2] wrote {modelPath} ({part.Classes.Count} class(es), {part.Enums.Count} enum(s)) in {clock.Elapsed.TotalSeconds:F1}s");
        return 0;
    }

    static string HeaderOf(Root r) => Path.Combine(QtLibrary.QtIncludeRoot, r.Module, r.Header);

    // libClangSharp ships no builtin headers of its own (they are what <stddef.h> and friends come
    // from), so gen.csproj copies a clang resource folder next to the executable - the glob under
    // lib\lib\clang - and clang is pointed at it; the MSVC STL and the Windows SDK it finds by
    // itself. Any clang version works, the highest one wins if several are present, and
    // QTSHARP_CLANG_RESOURCE_DIR overrides the search for a tree kept somewhere else.
    static string ResourceDir()
    {
        var configured = Environment.GetEnvironmentVariable("QTSHARP_CLANG_RESOURCE_DIR");
        if (!string.IsNullOrEmpty(configured))
            return configured;

        foreach (var root in new[] { AppContext.BaseDirectory, QtLibrary.RepoRoot })
        {
            if (string.IsNullOrEmpty(root))
                continue;
            var libClang = Path.Combine(root, "lib", "clang");
            if (!Directory.Exists(libClang))
                continue;
            foreach (var version in Directory.GetDirectories(libClang).OrderByDescending(d => d, StringComparer.Ordinal))
                if (File.Exists(Path.Combine(version, "include", "stddef.h")))
                    return version;
        }

        throw new InvalidOperationException(
            "clang's builtin headers are missing: put a clang resource folder at "
            + Path.Combine("lib", "lib", "clang", "<version>", "include") + " (gen.csproj copies it "
            + "next to the generator), or set QTSHARP_CLANG_RESOURCE_DIR. See README.md.");
    }


    // A stale INCLUDE - the usual leftover of a Visual Studio that was uninstalled or moved - is
    // taken by clang *instead of* the toolchain it would otherwise detect, and then every
    // <cstddef>/<type_traits> the Qt headers include goes missing. The damage is silent: with
    // delayed template parsing and MSVC compatibility, unknown types recover as int, so
    // std::size_t stops being 8 bytes and qsizetype comes out as int - a model that differs from
    // the checked-in one in hundreds of places with no error to explain it. Drop the entries that
    // do not exist, and let clang detect the toolchain when none survive.
    static void DropStaleIncludeEntries()
    {
        var include = Environment.GetEnvironmentVariable("INCLUDE");
        if (string.IsNullOrEmpty(include))
            return;

        var entries = include.Split(';').Where(e => e.Length > 0).ToArray();
        var live = entries.Where(Directory.Exists).ToArray();
        if (live.Length == entries.Length)
            return;

        Console.WriteLine($"[model2] INCLUDE: dropped {entries.Length - live.Length} path(s) that do not exist"
            + (live.Length == 0 ? " - clang will detect the MSVC toolchain itself" : ""));
        Environment.SetEnvironmentVariable("INCLUDE", live.Length == 0 ? null : string.Join(";", live));
    }

    static string[] ClangArgs(List<string> headers)
    {
        var args = new List<string>
        {
            "-xc++",
            "-std=c++17",
            "-fno-rtti",
            // Exactly what ParserOptions.SetupMSVC adds on Windows.
            "-fms-extensions",
            "-fms-compatibility",
            "-fms-compatibility-version=19.30",
            "-fdelayed-template-parsing",
            "-D_ALLOW_COMPILER_AND_STL_VERSION_MISMATCH",
            // What ModelLibrary.Setup adds for the Qt modules.
            "-DQT_NO_DEBUG",
            "-DQT_CORE_LIB",
            "-DQT_GUI_LIB",
            "-DQT_WIDGETS_LIB",
            "-DQT_NETWORK_LIB",
            "-DQT_SVG_LIB",
            "-DQT_SVGWIDGETS_LIB",
            "-DQT_PRINTSUPPORT_LIB",
            "-DQT_XML_LIB",
            "-DQT_OPENGLWIDGETS_LIB",
            "-DQT_OPENGL_LIB",
            "-Wno-everything",
            "-I" + QtLibrary.QtIncludeRoot,
            "-I" + Path.Combine(QtLibrary.QtIncludeRoot, "QtCore"),
            "-I" + Path.Combine(QtLibrary.QtIncludeRoot, "QtGui"),
            "-I" + Path.Combine(QtLibrary.QtIncludeRoot, "QtWidgets"),
            "-I" + Path.Combine(QtLibrary.QtIncludeRoot, "QtNetwork"),
            "-I" + Path.Combine(QtLibrary.QtIncludeRoot, "QtSvg"),
            "-I" + Path.Combine(QtLibrary.QtIncludeRoot, "QtSvgWidgets"),
            "-I" + Path.Combine(QtLibrary.QtIncludeRoot, "QtPrintSupport"),
            "-I" + Path.Combine(QtLibrary.QtIncludeRoot, "QtXml"),
            "-I" + Path.Combine(QtLibrary.QtIncludeRoot, "QtOpenGLWidgets"),
            "-I" + Path.Combine(QtLibrary.QtIncludeRoot, "QtOpenGL"),
            "-resource-dir", ResourceDir(),
        };
        if (CurrentModule != null)
        {
            // The module's own defines/header directories and those of the extension modules it
            // builds on. Everything above stays: its headers include QtWidgets/QtGui/QtCore, and
            // the classes it derives from are bound there.
            foreach (var dependency in ModuleClosure(CurrentModule))
            {
                foreach (var define in dependency.QtDefines)
                    args.Add("-D" + define);
                foreach (var module in dependency.QtModules)
                    args.Add("-I" + Path.Combine(QtLibrary.QtIncludeRoot, module));
            }
        }
        foreach (var header in headers.Skip(1))
        {
            args.Add("-include");
            args.Add(header);
        }
        return args.ToArray();
    }

    static void ReportDiagnostics(CXTranslationUnit tu)
    {
        for (uint i = 0; i < tu.NumDiagnostics; i++)
        {
            using var d = tu.GetDiagnostic(i);
            using var text = d.Format(CXDiagnosticDisplayOptions.CXDiagnostic_DisplaySourceLocation |
                                      CXDiagnosticDisplayOptions.CXDiagnostic_DisplayColumn);
            Console.WriteLine($"[model2]   {d.Severity}: {text}");
        }
    }

    // ------------------------------------------------------------------ cursor plumbing
    class ClangIndex
    {
        // Keyed by simple spelling. The core binding uses it, and it stays the fallback for a
        // name that is not namespace-qualified.
        public Dictionary<string, CXCursor> Classes = new(StringComparer.Ordinal);
        // Keyed by the C++ qualified name (Qt3DCore::QEntity, QLineEdit::Tag). Qt3D's QBuffer,
        // QTransform, QAction, QKeyEvent, QMouseEvent and QWheelEvent share their simple names
        // with core classes that the extension's translation unit also sees; only the qualified
        // name says which of the two a root means.
        public Dictionary<string, CXCursor> QualifiedClasses = new(StringComparer.Ordinal);
        // Enum declarations by qualified name (Qt::AlignmentFlag, QLineEdit::EchoMode, ...).
        public Dictionary<string, CXCursor> Enums = new(StringComparer.Ordinal);
        // The same declarations keyed by their full C++ name (Qt3DRender::QMemoryBarrier::Operation).
        // A QFlags typedef's underlying type is spelled fully qualified by clang, while Enums uses
        // the model's immediate-scope name (QMemoryBarrier::Operation).
        public Dictionary<string, CXCursor> FullEnums = new(StringComparer.Ordinal);
        // Namespace-scope functions (qCompress, qRegisterResourceData, qDrawShadePanel, ...). The
        // sources are filtered later: most are templates/inline helpers that have no symbol.
        public List<CXCursor> Functions = new();
    }

    // A root's Class is the qualified C++ name for a module that lives in a namespace, and the
    // simple name for the core binding.
    static bool TryGetClass(ClangIndex index, string name, out CXCursor cursor)
        => name.Contains("::", StringComparison.Ordinal)
            ? index.QualifiedClasses.TryGetValue(name, out cursor)
            : index.Classes.TryGetValue(name, out cursor);

    // The translation unit currently being walked; one extraction at a time.
    static CXTranslationUnit CurrentUnit;

    // Depth-first walk over the translation unit using the raw visitor. (A lambda cannot live in
    // an unsafe context and the visitor delegate mentions a pointer type, hence the class.)
    sealed class Walker
    {
        public Action<CXCursor> OnCursor;

        public unsafe CXChildVisitResult Visit(CXCursor cursor, CXCursor parent, void* data)
        {
            OnCursor(cursor);
            cursor.VisitChildren(Visit, default);
            return CXChildVisitResult.CXChildVisit_Continue;
        }

        public unsafe void Walk(CXCursor root) => root.VisitChildren(Visit, default);
    }

    sealed class Collector
    {
        public List<CXCursor> List;

        public unsafe CXChildVisitResult Visit(CXCursor cursor, CXCursor parent, void* data)
        {
            List.Add(cursor);
            return CXChildVisitResult.CXChildVisit_Continue;
        }
    }

    sealed class Counter
    {
        public int Count;

        public unsafe CXChildVisitResult Visit(CXCursor cursor, CXCursor parent, void* data)
        {
            Count++;
            return CXChildVisitResult.CXChildVisit_Continue;
        }
    }

    // CursorChildren is a lazily built view, and walking a child's children while walking the
    // parent's invalidates it - always materialize first.
    static unsafe List<CXCursor> Children(CXCursor cursor)
    {
        var list = new List<CXCursor>();
        cursor.VisitChildren(new Collector { List = list }.Visit, default);
        return list;
    }

    static int ChildCount(CXCursor cursor) => Children(cursor).Count;

    // The index of the translation unit being extracted. Default-literal translation needs it:
    // `QNativeIpcKey::DefaultTypeForOs` looks exactly like an enumerator but is a static constexpr
    // member of the class, and only the enum's own declaration can tell the two apart.
    static ClangIndex CurrentIndex;

    static ClangIndex BuildIndex(CXTranslationUnit tu)
    {
        var index = new ClangIndex();
        var walker = new Walker
        {
            OnCursor = cursor =>
            {
                switch (clang.getCursorKind(cursor))
                {
                    case CXCursorKind.CXCursor_ClassDecl:
                    case CXCursorKind.CXCursor_StructDecl:
                    {
                        var name = clang.getCursorSpelling(cursor).ToString();
                        if (name.Length == 0)
                            break;
                        // The parse sees forward declarations of classes defined elsewhere; the
                        // definition is the one with members.
                        if (!index.Classes.TryGetValue(name, out var previous) ||
                            ChildCount(cursor) > ChildCount(previous))
                            index.Classes[name] = cursor;
                        var qualified = FullQualifiedName(cursor);
                        if (!index.QualifiedClasses.TryGetValue(qualified, out var qualifiedPrevious) ||
                            ChildCount(cursor) > ChildCount(qualifiedPrevious))
                            index.QualifiedClasses[qualified] = cursor;
                        break;
                    }
                    case CXCursorKind.CXCursor_EnumDecl:
                    {
                        var spelling = clang.getCursorSpelling(cursor).ToString();
                        // Anonymous ("enum { Type = 14 }") is not addressable from managed code,
                        // and clang may spell it "(unnamed enum at <file>:<line>:<col>)" rather
                        // than leaving it empty - either way there is no identifier to emit.
                        if (spelling.Length == 0
                            || spelling.StartsWith("(unnamed", StringComparison.Ordinal)
                            || spelling.StartsWith("(anonymous", StringComparison.Ordinal))
                            break;
                        index.Enums[EnumTypeName(cursor)] = cursor;
                        index.FullEnums[FullQualifiedName(cursor)] = cursor;
                        break;
                    }
                    case CXCursorKind.CXCursor_FunctionDecl:
                    {
                        // Namespace scope only: a class member comes back as CXXMethod/Constructor
                        // and is reached through the class. `extern "C"` functions (qVersion) sit
                        // inside a link-specification cursor rather than directly under the TU, so
                        // that counts as namespace scope too. Templates are not FunctionDecls.
                        var parent = clang.getCursorKind(clang.getCursorSemanticParent(cursor));
                        if (parent == CXCursorKind.CXCursor_TranslationUnit ||
                            parent == CXCursorKind.CXCursor_LinkageSpec)
                            index.Functions.Add(cursor);
                        break;
                    }
                }
            },
        };
        walker.Walk(tu.Cursor);
        CurrentIndex = index;
        return index;
    }

    // --------------------------------------------------------- clang type -> model type
    // The model's vocabulary, applied to a clang type. Like the CppSharp one it desugars
    // typedefs (qreal -> double) but keeps a *named* QFlags typedef, because that name is what
    // the managed surface publishes as a [Flags] enum.
    // The std::chrono durations Qt uses for its "as a duration" overloads (QTimer::setInterval,
    // QThread::sleep, QDeadlineTimer, QElapsedTimer): they all cross as a managed TimeSpan. The
    // unit stays in the clang spelling, which the code generator uses for the conversion.
    static readonly HashSet<string> ChronoDurations = new(StringComparer.Ordinal)
    {
        "std::chrono::nanoseconds", "std::chrono::microseconds", "std::chrono::milliseconds",
        "std::chrono::seconds", "std::chrono::minutes", "std::chrono::hours",
    };

    static bool IsChronoDuration(CXType type)
        => ChronoDurations.Contains(clang.getTypeSpelling(type).ToString())
           || ChronoDurations.Contains(clang.getTypeSpelling(type.CanonicalType).ToString());

    static string ModelName(CXType type)
    {
        type = Unwrap(type);

        // Checked before the typedef/class branches: the canonical spelling of
        // std::chrono::milliseconds is a duration<...> specialization, which would lose the unit.
        if (IsChronoDuration(type))
            return "TimeSpan";

        if (type.kind == CXTypeKind.CXType_LValueReference ||
            type.kind == CXTypeKind.CXType_RValueReference)
            return ModelName(type.PointeeType);

        // A function pointer is a type of its own in the vocabulary, including the typedefs Qt
        // writes for one (EasingFunction, QtMessageHandler). QFunctionPointer is the exception:
        // Qt documents it as "a pointer to a function" with no signature, and the APIs that use
        // it (QLibrary::resolve, QGuiApplication::platformFunction) hand back an address the
        // binding cannot call. It therefore keeps its own name, the way a named QFlags typedef
        // does, and the model says "opaque address" instead of inventing void(*)().
        if (IsQFunctionPointerTypedef(type))
            return "QFunctionPointer";
        if (IsFunctionPointer(type))
            return CallbackModelName(type);

        // A named QFlags typedef is the one typedef whose own name is published.
        var flags = FlagsName(type);
        if (flags != null)
            return flags;

        // QStringList is QList<QString> and keeps its own name (the signals already use it, and
        // the runtime has had a bridge for it all along). Any other QList<E> whose element type
        // the vocabulary can express becomes "QList<E>"; the rest stay unbound rather than
        // guessed.
        if (IsQStringList(type))
            return "QStringList";
        if (IsQList(type, out var element))
            return "QList<" + element + ">";
        // QSet<E> is the unordered one-template-argument container next to QList; both surface
        // element by element through a generated helper.
        if (IsQSet(type, out var setElement))
            return "QSet<" + setElement + ">";
        // QPair is std::pair in Qt 6; both spellings are this one model entry, and the managed
        // side is a ValueTuple.
        if (IsPair(type, out var first, out var second))
            return "QPair<" + first + "," + second + ">";
        // std::optional<T> is the value that may not be set; the managed side is T?/a nullable
        // reference (see ManagedType in ApiCodeGen).
        if (TryUnwrapOptional(type, out var optionalValue))
        {
            var inner = ModelName(optionalValue);
            return inner == null ? null : "std::optional<" + inner + ">";
        }
        // QMap<K, V> and QHash<K, V> keep both halves of the template; QMultiMap/QMultiHash are
        // different classes and stay unbound.
        if (IsAssoc(type, "QMap", out var mapKey, out var mapValue))
            return "QMap<" + mapKey + "," + mapValue + ">";
        if (IsAssoc(type, "QHash", out var hashKey, out var hashValue))
            return "QHash<" + hashKey + "," + hashValue + ">";
        // QBindable<T> (the bindableFoo() accessors) stays unbound. Its read/write Value is the
        // property accessor again, and the members that make it distinct - setBinding,
        // onValueChanged, hasBinding - are not bound, so publishing the handle would add a second
        // path to the same value and no capability. Named null here, which is how a whole method
        // returning one drops out of the model. See the BINDABLE note in the README.

        if (type.kind == CXTypeKind.CXType_Pointer)
        {
            var pointee = Unwrap(type.PointeeType);
            var canonical = pointee.CanonicalType;
            // Qt's other string convention: a NUL-terminated UTF-8 buffer, always const (a
            // writable char buffer is an out parameter and stays unbound).
            if (IsChar(canonical))
                return pointee.IsConstQualified ? "char*" : null;
            var builtin = BuiltinName(canonical);
            // A byte buffer with the length passed separately (QImage's pixel data and the other
            // raw-data entry points) surfaces as a managed byte[]; Qt only reads it.
            if (builtin == "unsigned char")
                return "uchar*";
            if (builtin == "void")
                // An untyped pointer crosses as a raw handle; there is nothing to dereference.
                return "void*";
            if (builtin != null)
                // A pointer to any other scalar. A const one is an input array; a non-const one
                // is an out parameter (QColor::getRgb(int *r, ...)), which the code generator
                // surfaces as a C# `out`.
                return builtin == "char16_t" || !IsScalarName(builtin) ? null : builtin + "*";
            var inner = ModelName(pointee);
            return inner == null ? null : inner + "*";
        }

        // Every other typedef resolves to what it names (qreal -> double, and a container's
        // const_iterator -> QRect*), which is what the CppSharp side sees through Desugar().
        if (type.kind == CXTypeKind.CXType_Typedef)
            return ModelName(type.CanonicalType);

        // An alias template is the same shape: std::conditional_t<6 < 7, int, qint64> reaches
        // here as CXType_Unexposed (Unwrap already stripped the Elaborated layer) and would fall
        // through to the declaration, which is a TypeAliasTemplateDecl and not a type in the
        // vocabulary. Its canonical type is the chosen branch - int for Qt 6 - so resolve it the
        // way a typedef is resolved. A dependent alias (inside a template) stays Unexposed after
        // canonicalisation and still falls through to null.
        if (type.kind == CXTypeKind.CXType_Unexposed)
        {
            var canonical = type.CanonicalType;
            if (canonical.kind != CXTypeKind.CXType_Unexposed
                && canonical.kind != CXTypeKind.CXType_Invalid)
                return ModelName(canonical);
        }

        var primitive = BuiltinName(type);
        if (primitive != null)
            return primitive;

        var declaration = type.Declaration;
        var kind = clang.getCursorKind(declaration);
        if (kind == CXCursorKind.CXCursor_EnumDecl)
        {
            if (clang.getCursorSpelling(declaration).ToString().Length == 0)
                return null;
            // An enum with no enumerators is a strong integer - `enum class QCborTag : quint64 {}`
            // exists so that a CBOR tag is a type of its own. It is deliberately left out of the
            // vocabulary: mapped to the integer it is built on, every entry point taking one needs
            // an explicit static_cast the code generator cannot know about (QCborValue::tag came
            // back ambiguous), and published as an enum it would be a type with no members that no
            // caller can name a value of. Skipping it costs the four QCbor value facts and keeps
            // the rest of the class.
            if (!Children(declaration).Any(c => clang.getCursorKind(c) == CXCursorKind.CXCursor_EnumConstantDecl))
                return null;
            return EnumTypeName(declaration);
        }
        if (kind == CXCursorKind.CXCursor_ClassDecl || kind == CXCursorKind.CXCursor_StructDecl)
        {
            // A template specialization has no place in the vocabulary: QList<int> is not a
            // bound type, so every method taking one is skipped rather than guessed.
            if (clang.getTypeSpelling(type).ToString().Contains("<"))
                return null;
            // Global classes keep their simple name (QObject); a class inside namespaces or
            // classes keeps the whole path (Qt3DCore::QEntity, Outer::Inner), because a simple
            // name would collide with a core class of the same name.
            return FullQualifiedName(declaration);
        }
        return null;
    }

    // A C function pointer, including the typedefs Qt uses for one: clang reports a typedef as
    // CXType_Typedef here and only its canonical type is the pointer to the function prototype.
    static bool IsQFunctionPointerTypedef(CXType type)
        => type.kind == CXTypeKind.CXType_Typedef
           && clang.getCursorSpelling(type.Declaration).ToString() == "QFunctionPointer";

    static bool IsFunctionPointer(CXType type)
    {
        type = Unwrap(type);
        while (type.kind == CXTypeKind.CXType_LValueReference ||
               type.kind == CXTypeKind.CXType_RValueReference)
            type = Unwrap(type.PointeeType);
        var canonical = type.CanonicalType;
        if (canonical.kind != CXTypeKind.CXType_Pointer)
            return false;
        var pointee = Unwrap(canonical.PointeeType).CanonicalType;
        return pointee.kind == CXTypeKind.CXType_FunctionProto;
    }

    // The model spelling of a function type: ret(*)(T1,T2), "void(*)()" for the no-argument
    // form. Everything is spelled the way the rest of the vocabulary is, with one deliberate
    // exception: an argument that is a pointer/reference to a class the binding does not publish
    // (const QMessageLogContext&) crosses as void*. It has no managed type of its own, and inside
    // a callback it is only an opaque pass-through value.
    static string CallbackModelName(CXType type)
    {
        var canonical = Unwrap(type).CanonicalType;
        if (canonical.kind != CXTypeKind.CXType_Pointer)
            return null;
        var prototype = Unwrap(canonical.PointeeType).CanonicalType;
        // A variadic callback cannot be called from managed code (there is no fixed managed
        // signature to marshal), and an unprototyped one has no argument types to read.
        if (prototype.kind != CXTypeKind.CXType_FunctionProto || prototype.IsFunctionTypeVariadic)
            return null;
        var result = CallbackReturnModelName(prototype.ResultType);
        if (result == null)
            return null;
        var arguments = new List<string>();
        for (uint i = 0; i < (uint)prototype.NumArgTypes; i++)
        {
            var argument = CallbackArgumentModelName(prototype.GetArgType(i));
            if (argument == null)
                return null;
            arguments.Add(argument);
        }
        return result + "(*)" + "(" + string.Join(",", arguments) + ")";
    }

    // A callback may hand back only what the managed thunk can turn into a C ABI return value:
    // nothing, a scalar, an enum/flags value, or a pointer. A QString/QList/class-by-value return
    // would have to allocate into a caller that does not know how to release it.
    static string CallbackReturnModelName(CXType type)
    {
        type = Unwrap(type);
        if (type.kind == CXTypeKind.CXType_LValueReference ||
            type.kind == CXTypeKind.CXType_RValueReference)
            return null;
        var name = ModelName(type);
        if (name == null)
            return null;
        if (name == "void" || ScalarNames.Contains(name))
            return name;
        if (name.EndsWith("*", StringComparison.Ordinal))
            return name;
        return CallbackEnumName(type);
    }

    static string CallbackArgumentModelName(CXType type)
    {
        var bare = Unwrap(type);
        // The one type that is accepted only here: a pointer/reference to a class the model does
        // not bind has no spelling anywhere else, but in a callback it is an opaque address.
        if (bare.kind == CXTypeKind.CXType_Pointer ||
            bare.kind == CXTypeKind.CXType_LValueReference ||
            bare.kind == CXTypeKind.CXType_RValueReference)
        {
            var pointee = Unwrap(bare.PointeeType);
            var declaration = pointee.CanonicalType.Declaration;
            var kind = clang.getCursorKind(declaration);
            // SupportedTypes covers both the root classes and the special vocabulary entries
            // (QString is a class declaration but has no generated wrapper), so a class it knows
            // keeps its normal spelling and only the genuinely unbound one becomes void*.
            var pointeeName = ModelName(pointee);
            if ((kind == CXCursorKind.CXCursor_ClassDecl || kind == CXCursorKind.CXCursor_StructDecl)
                && (pointeeName == null || !SupportedTypes.Contains(pointeeName)))
                return "void*";
        }

        var name = ModelName(type);
        if (name == null)
            return null;
        // A pointer is an address on both sides of the thunk; a bound class pointer is not
        // wrapped because the callback does not own the object and its lifetime is the call.
        if (name.EndsWith("*", StringComparison.Ordinal))
            return name;
        // QString is the only by-reference class the thunks read, through ToManagedTransient:
        // Qt lends the callback the string for the duration of the call.
        if (name == "QString")
            return name;
        if (ScalarNames.Contains(name))
            return name;
        return CallbackEnumName(type);
    }

    // An enum or flag set a callback may carry. Its C# type has to exist, which is exactly the
    // scope rule the rest of the vocabulary uses.
    static string CallbackEnumName(CXType type)
    {
        var flags = FlagsName(type);
        if (flags != null)
            return ScopeIsPublishable(ScopeOfQualified(flags)) ? flags : null;
        var declaration = NoRef(type).CanonicalType.Declaration;
        if (clang.getCursorKind(declaration) != CXCursorKind.CXCursor_EnumDecl)
            return null;
        var name = EnumTypeName(declaration);
        return ScopeIsPublishable(ScopeOfQualified(name)) ? name : null;
    }

    // The C++ spelling the native glue has to name when it casts the ABI void* back to the
    // function type. The typedef's own name is only valid where it is visible, and the glue is
    // at global scope, so a typedef inside a class carries the class
    // (QEasingCurve::EasingFunction); a raw pointer-to-function has no name and uses the
    // canonical prototype.
    static string ParamCppSpelling(CXType type)
    {
        if (!IsFunctionPointer(type))
            return Spelling(type);
        var bare = Unwrap(type);
        if (bare.kind == CXTypeKind.CXType_Typedef)
        {
            var qualified = FullQualifiedName(bare.Declaration);
            if (!string.IsNullOrEmpty(qualified))
                return qualified;
        }
        return Spelling(Unwrap(type).CanonicalType);
    }

    static CXType Unwrap(CXType type)
    {
        while (type.kind == CXTypeKind.CXType_Elaborated)
        {
            var named = type.NamedType;
            if (named.kind == CXTypeKind.CXType_Invalid)
                break;
            type = named;
        }
        return type;
    }

    static bool IsChar(CXType type)
        => type.kind == CXTypeKind.CXType_Char_S || type.kind == CXTypeKind.CXType_Char_U;

    // The type as clang spells it, with runs of whitespace collapsed: the model has to stay
    // byte-reproducible and the spelling carries the declaration's own spacing.
    static string Spelling(CXType type)
        => string.Join(" ", clang.getTypeSpelling(type).ToString()
            .Split((char[])null, StringSplitOptions.RemoveEmptyEntries));

    static bool IsQStringList(CXType type)
    {
        var spelling = clang.getTypeSpelling(type.CanonicalType).ToString();
        return spelling.Replace(" ", "") == "QList<QString>";
    }

    // The element type of a single-argument container model spelling ("QList<E>"/"QSet<E>"), or
    // null when the spelling is not one. The longer "QStringList" never reaches here: it is
    // separated before this check.
    static string SequenceElement(string modelType)
    {
        foreach (var container in new[] { "QList", "QSet" })
            if (modelType != null
                && modelType.StartsWith(container + "<", StringComparison.Ordinal)
                && modelType.EndsWith(">"))
                return modelType.Substring(container.Length + 1, modelType.Length - container.Length - 2);
        return null;
    }

    // A QList<E>/QSet<E> whose element type the vocabulary can express. The element comes from
    // the template argument of the specialization rather than from parsing the spelling.
    static bool IsQList(CXType type, out string element) => IsSequenceContainer(type, "QList", out element);
    static bool IsQSet(CXType type, out string element) => IsSequenceContainer(type, "QSet", out element);

    static bool IsSequenceContainer(CXType type, string container, out string element)
    {
        element = null;
        if (!TryUnwrapSequence(type, container, out var elementType))
            return false;
        element = ModelName(elementType);
        return element != null;
    }

    // A QList/QSet specialization's single template argument. The argument comes from the
    // specialization rather than from parsing the spelling.
    static bool TryUnwrapSequence(CXType type, string container, out CXType element)
    {
        element = default;
        type = Unwrap(type);
        while (type.kind == CXTypeKind.CXType_LValueReference || type.kind == CXTypeKind.CXType_RValueReference)
            type = Unwrap(type.PointeeType);
        var canonical = type.CanonicalType;
        var declaration = canonical.Declaration;
        if (clang.getCursorKind(declaration) != CXCursorKind.CXCursor_ClassDecl)
            return false;
        if (clang.getCursorSpelling(declaration).ToString() != container)
            return false;
        if (clang.Cursor_getNumTemplateArguments(declaration) != 1)
            return false;
        element = clang.Cursor_getTemplateArgumentType(declaration, 0);
        return true;
    }

    // QPair<T1, T2> is std::pair<T1, T2> in Qt 6 (a using alias), so the canonical spelling is
    // the one reliable test: no other std::pair specialization belongs in the model.
    static bool TryUnwrapPair(CXType type, out CXType first, out CXType second)
    {
        first = second = default;
        type = Unwrap(type);
        while (type.kind == CXTypeKind.CXType_LValueReference || type.kind == CXTypeKind.CXType_RValueReference)
            type = Unwrap(type.PointeeType);
        var canonical = type.CanonicalType;
        if (!clang.getTypeSpelling(canonical).ToString()
                 .Replace(" ", string.Empty).StartsWith("std::pair<", StringComparison.Ordinal))
            return false;
        var declaration = canonical.Declaration;
        // libclang reports the std::pair specialization as a struct, unlike QList/QMap/QHash
        // (class templates).
        var kind = clang.getCursorKind(declaration);
        if (kind != CXCursorKind.CXCursor_ClassDecl && kind != CXCursorKind.CXCursor_StructDecl)
            return false;
        if (clang.getCursorSpelling(declaration).ToString() != "pair")
            return false;
        if (clang.Cursor_getNumTemplateArguments(declaration) != 2)
            return false;
        first = clang.Cursor_getTemplateArgumentType(declaration, 0);
        second = clang.Cursor_getTemplateArgumentType(declaration, 1);
        return true;
    }

    // A QPair/std::pair whose two halves the vocabulary can express.
    static bool IsPair(CXType type, out string first, out string second)
    {
        first = second = null;
        if (!TryUnwrapPair(type, out var firstType, out var secondType))
            return false;
        first = ModelName(firstType);
        second = ModelName(secondType);
        return first != null && second != null;
    }

    // std::optional's single template argument. The canonical spelling is unambiguous; the
    // declaration is a class template like QList's.
    static bool TryUnwrapOptional(CXType type, out CXType value)
    {
        value = default;
        type = Unwrap(type);
        while (type.kind == CXTypeKind.CXType_LValueReference || type.kind == CXTypeKind.CXType_RValueReference)
            type = Unwrap(type.PointeeType);
        var canonical = type.CanonicalType;
        var spelling = clang.getTypeSpelling(canonical).ToString();
        if (!spelling.Replace(" ", string.Empty).StartsWith("std::optional<", StringComparison.Ordinal))
            return false;
        var declaration = canonical.Declaration;
        var kind = clang.getCursorKind(declaration);
        if (kind != CXCursorKind.CXCursor_ClassDecl && kind != CXCursorKind.CXCursor_StructDecl)
            return false;
        if (clang.getCursorSpelling(declaration).ToString() != "optional")
            return false;
        if (clang.Cursor_getNumTemplateArguments(declaration) != 1)
            return false;
        value = clang.Cursor_getTemplateArgumentType(declaration, 0);
        return true;
    }

    static bool IsOptionalSpelling(string name)
        => name != null && name.StartsWith("std::optional<", StringComparison.Ordinal);

    // A QMap/QHash specialization's two template arguments, references unwrapped. The arguments
    // come from the specialization rather than from parsing the spelling, exactly as they do for
    // QList.
    static bool TryUnwrapAssoc(CXType type, string container, out CXType key, out CXType value)
    {
        key = value = default;
        type = Unwrap(type);
        while (type.kind == CXTypeKind.CXType_LValueReference || type.kind == CXTypeKind.CXType_RValueReference)
            type = Unwrap(type.PointeeType);
        var canonical = type.CanonicalType;
        var declaration = canonical.Declaration;
        if (clang.getCursorKind(declaration) != CXCursorKind.CXCursor_ClassDecl)
            return false;
        if (clang.getCursorSpelling(declaration).ToString() != container)
            return false;
        if (clang.Cursor_getNumTemplateArguments(declaration) != 2)
            return false;
        key = clang.Cursor_getTemplateArgumentType(declaration, 0);
        value = clang.Cursor_getTemplateArgumentType(declaration, 1);
        return true;
    }

    // A QMap/KHash whose key and value types the vocabulary can express.
    static bool IsAssoc(CXType type, string container, out string key, out string value)
    {
        key = value = null;
        if (!TryUnwrapAssoc(type, container, out var keyType, out var valueType))
            return false;
        key = ModelName(keyType);
        value = ModelName(valueType);
        return key != null && value != null;
    }

    static string BuiltinName(CXType type) => type.kind switch
    {
        CXTypeKind.CXType_Void => "void",
        CXTypeKind.CXType_Bool => "bool",
        CXTypeKind.CXType_Int => "int",
        CXTypeKind.CXType_Float => "float",
        CXTypeKind.CXType_Double => "double",
        // Qt spells its 64-bit and unsigned integers as typedefs (qsizetype, qint64, uint,
        // QRgb); the canonical type is the builtin, and these are the ones the model can carry.
        CXTypeKind.CXType_LongLong => "long long",
        CXTypeKind.CXType_ULongLong => "unsigned long long",
        CXTypeKind.CXType_UInt => "unsigned int",
        // The remaining small scalars Qt uses for byte/character work. A UTF-32 code unit is a
        // 32-bit unsigned value, which is how managed code sees it.
        CXTypeKind.CXType_Short => "short",
        CXTypeKind.CXType_UShort => "unsigned short",
        CXTypeKind.CXType_Long => "long",
        CXTypeKind.CXType_ULong => "unsigned long",
        CXTypeKind.CXType_Char_S => "char",
        CXTypeKind.CXType_UChar => "unsigned char",
        CXTypeKind.CXType_Char16 => "char16_t",
        CXTypeKind.CXType_Char32 => "unsigned int",
        _ => null,
    };

    // Drops the reference, so a caller may hand in `const Qt::Alignment &` as readily as
    // `Qt::Alignment`. ModelName does this itself, but the vocabulary checks in SupportedType see
    // the raw parameter type, and a reference type has no Declaration to resolve to.
    static CXType NoRef(CXType type)
    {
        type = Unwrap(type);
        return type.kind == CXTypeKind.CXType_LValueReference || type.kind == CXTypeKind.CXType_RValueReference
            ? type.PointeeType
            : type;
    }

    // A QFlags<E> typedef publishes its own name (Qt::Alignment), not the template.
    static string FlagsName(CXType type)
    {
        type = NoRef(type);
        var enumName = FlagsEnumName(type);
        return enumName == null ? null : ModelScopeName(type.Declaration);
    }

    // Whether a declaration belongs to the extension module being extracted, by the header it
    // lives in. An extension's translation unit also parses QtCore/QtGui (for the base classes),
    // so "declared in this parse" is not the same as "declared by this module".
    // The extension module that declares a cursor, by the include directory its file lives in;
    // null for a core declaration (QtCore, QtGui, ...). A dependency module's enum is retained in
    // the model for type resolution but is emitted by that module's own package.
    // The registry row whose include directory holds a declaration. It works for the combined
    // (base) extraction too: that is how the splitter knows that Qt::BrushStyle is QtGui's even
    // though its C++ scope is just Qt, while Qt::Alignment is QtCore's.
    static unsafe ExtensionModule ModuleOfDeclaration(CXCursor declaration)
    {
        var location = clang.getCursorLocation(declaration);
        location.GetSpellingLocation(out var file, out _, out _, out _);
        if (file.Handle == IntPtr.Zero)
            return null;
        var path = Path.GetFullPath(clang.getFileName(file).ToString());
        foreach (var module in ExtensionModules)
        {
            foreach (var qtModule in module.QtModules)
            {
                var dir = Path.Combine(QtLibrary.QtIncludeRoot, qtModule) + Path.DirectorySeparatorChar;
                if (path.StartsWith(dir, StringComparison.OrdinalIgnoreCase))
                    return module;
            }
        }
        return null;
    }

    // The name a declaration is published under. An extension module publishes into one C#
    // namespace, so a declaration at C++ *namespace* scope drops the namespace: ChangeFlag, not
    // Qt3DCore::ChangeFlag. A class-scoped declaration keeps its class (QEntity::Aspect), which
    // becomes a nested C# type. The core keeps Qt::Alignment because the core publishes a C# `Qt`
    // class. This is structural - it does not depend on what the namespace is called.
    static string ModelScopeName(CXCursor declaration)
    {
        var owner = ModuleOfDeclaration(declaration);
        // A dependency module's type keeps its full C++ name: it is published by that module's
        // package, and this model only needs it to resolve the type.
        if (CurrentModule != null && owner != null && owner != CurrentModule)
            return FullQualifiedName(declaration);
        var name = clang.getCursorSpelling(declaration).ToString();
        var parent = clang.getCursorSemanticParent(declaration);
        if (CurrentModule != null
            && clang.getCursorKind(parent) == CXCursorKind.CXCursor_Namespace
            && owner == CurrentModule)
            return name;
        var scope = ScopeOf(declaration);
        return scope.Length == 0 ? name : scope + "::" + name;
    }

    // The underlying enum of a QFlags<E> typedef, by qualified name.
    static string FlagsEnumName(CXType type)
    {
        type = Unwrap(type);
        if (type.kind != CXTypeKind.CXType_Typedef)
            return null;
        var spelling = clang.getTypeSpelling(type.CanonicalType).ToString();
        if (!spelling.StartsWith("QFlags<", StringComparison.Ordinal) || !spelling.EndsWith(">"))
            return null;
        return spelling.Substring("QFlags<".Length, spelling.Length - "QFlags<".Length - 1);
    }

    // The fully qualified name of an enum, as the model publishes it: QLineEdit::EchoMode,
    // Qt::AlignmentFlag, or just the name for a global enum.
    static string EnumTypeName(CXCursor enumCursor)
    {
        var owner = ModuleOfDeclaration(enumCursor);
        if (CurrentModule != null && owner != null && owner != CurrentModule)
            return FullQualifiedName(enumCursor);
        var name = clang.getCursorSpelling(enumCursor).ToString();
        var parent = clang.getCursorSemanticParent(enumCursor);
        if (CurrentModule != null
            && clang.getCursorKind(parent) == CXCursorKind.CXCursor_Namespace
            && owner == CurrentModule)
            return name;
        var scope = ScopeOf(enumCursor);
        return scope.Length == 0 ? name : scope + "::" + name;
    }

    static string ScopeOf(CXCursor declaration)
    {
        var parent = clang.getCursorSemanticParent(declaration);
        return clang.getCursorKind(parent) switch
        {
            CXCursorKind.CXCursor_Namespace => clang.getCursorSpelling(parent).ToString(),
            CXCursorKind.CXCursor_ClassDecl => clang.getCursorSpelling(parent).ToString(),
            CXCursorKind.CXCursor_StructDecl => clang.getCursorSpelling(parent).ToString(),
            CXCursorKind.CXCursor_ClassTemplate => clang.getCursorSpelling(parent).ToString(),
            _ => string.Empty,
        };
    }

    // The full C++ name, walking every enclosing namespace and class. The model needs the whole
    // path for a root's lookup and the native glue needs it to spell the type
    // (Qt3DRender::QCamera::CameraTranslationOption).
    static string FullQualifiedName(CXCursor declaration)
    {
        var parts = new List<string>();
        var parent = clang.getCursorSemanticParent(declaration);
        while (true)
        {
            var kind = clang.getCursorKind(parent);
            if (kind == CXCursorKind.CXCursor_TranslationUnit)
                break;
            var name = clang.getCursorSpelling(parent).ToString();
            if (name.Length == 0)
                break;
            if (kind == CXCursorKind.CXCursor_Namespace ||
                kind == CXCursorKind.CXCursor_ClassDecl ||
                kind == CXCursorKind.CXCursor_StructDecl ||
                kind == CXCursorKind.CXCursor_ClassTemplate)
                parts.Insert(0, name);
            parent = clang.getCursorSemanticParent(parent);
        }
        parts.Add(clang.getCursorSpelling(declaration).ToString());
        return string.Join("::", parts);
    }

    // The scalar vocabulary, spelled the way the model spells it.
    static readonly HashSet<string> ScalarNames = new(StringComparer.Ordinal)
    {
        "bool", "int", "float", "double",
        "long long", "unsigned long long", "unsigned int",
        "short", "unsigned short", "long", "unsigned long",
    };

    static bool IsScalarName(string t) => ScalarNames.Contains(t);

    // A pointer to a scalar: `int*`'s base is a scalar, `QWidget*`'s is not.
    static bool IsScalarPointer(string t)
        => t.EndsWith("*") && IsScalarName(t.Substring(0, t.Length - 1));

    // A public data member the model publishes as a C# property. Qt's option/style structs are
    // plain aggregates (QStyleOption::rect, QJsonParseError::error), and without their fields a
    // managed QStyledItemDelegate has no way to know where to paint.
    class FieldFact
    {
        public string Name;
        public string Type;
        public CXType ClangType;
    }

    // The public, non-static, non-bitfield data members whose type the vocabulary can express.
    static List<FieldFact> FieldsOf(CXCursor record)
    {
        var fields = new List<FieldFact>();
        foreach (var child in Children(record))
        {
            if (clang.getCursorKind(child) != CXCursorKind.CXCursor_FieldDecl)
                continue;
            if (Access(child) != CX_CXXAccessSpecifier.CX_CXXPublic)
                continue;
            // A bit field has no address to take, and an anonymous member has no name to publish.
            if (clang.Cursor_isBitField(child) != 0)
                continue;
            var name = clang.getCursorSpelling(child).ToString();
            if (name.Length == 0)
                continue;
            var type = clang.getCursorType(child);
            var modelType = ModelName(type);
            if (modelType == null || !SupportedType(type))
                continue;
            fields.Add(new FieldFact { Name = name, Type = modelType, ClangType = type });
        }
        return fields.OrderBy(f => f.Name, StringComparer.Ordinal).ToList();
    }

    // Whether a managed subclass of this (abstract) class can exist. The generated native
    // subclass is concrete only if every pure virtual it inherits is published as an override
    // point - otherwise `new QsApi_X` does not compile. A pure virtual is mandatory for any
    // concrete subclass, so it is published whenever it is expressible; what can still disqualify
    // the class is a pure virtual the binding cannot express (an unbound type, a reference
    // return, a private hook, a deleted member).
    // Whether a derived C++ class can construct this one with no arguments: no declared
    // constructor (the implicit default one), or a non-private constructor whose parameters all
    // have defaults. A deleted default constructor does not count.
    static bool HasAccessibleDefaultCtor(CXCursor record)
    {
        bool sawConstructor = false;
        foreach (var child in Children(record))
        {
            if (clang.getCursorKind(child) != CXCursorKind.CXCursor_Constructor)
                continue;
            sawConstructor = true;
            if (clang.CXXMethod_isDeleted(child) != 0)
                continue;
            if (Access(child) == CX_CXXAccessSpecifier.CX_CXXPrivate)
                continue;
            var fn = Member(child);
            if (fn == null)
                continue;
            if (fn.Params.All(p => p.Optional))
                return true;
        }
        return !sawConstructor;
    }

    // The single decision on whether a virtual is published as an override point. Three places
    // must agree or the model loses a member: the virtuals list picks the published ones, the
    // methods list keeps the rest as plain callables, and CanSubclassFromManaged requires every
    // inherited pure virtual to be published.
    //
    // There is no name list: every virtual whose signature the glue can reproduce exactly and
    // dispatch is an override point, the way PyQt/SIP wraps every virtual it parses. What is left
    // is expressibility - an operator has no C# operator to install, a reference return cannot be
    // spelled by the by-value model, an unsupported parameter type has no marshalling, an out
    // buffer has no length, and a private virtual gets no hook (Qt's QAbstractListModel hides
    // columnCount that way). A by-reference parameter is expressible: the dispatch stub reads the
    // initial value and writes the override's result back into the caller's slot.
    static bool PublishesAsVirtual(FnFact fn, string className)
    {
        if (!fn.IsVirtual || fn.IsCtor)
            return false;
        // There is no C# operator to install, and the native glue cannot name one.
        if (fn.Name.StartsWith("operator", StringComparison.Ordinal))
            return false;
        // The Q_OBJECT scaffolding is not an API: moc generates metaObject, qt_metacall and
        // qt_metacast in every QObject subclass, and they must not become overridable members.
        if (fn.Name == "metaObject" || fn.Name.StartsWith("qt_", StringComparison.Ordinal))
            return false;
        // An override has to repeat the return type exactly. The model carries only the value
        // type, so a reference return (QFutureInterfaceBase &futureInterface()) would be emitted
        // as a by-value override and silently not override anything.
        if (Unwrap(fn.ReturnClangType).kind == CXTypeKind.CXType_LValueReference
            || Unwrap(fn.ReturnClangType).kind == CXTypeKind.CXType_RValueReference)
            return false;
        // The override dispatcher marshals values in and out of the managed virtual; a function
        // pointer has no dispatch slot there (nothing in the bound set declares such a virtual).
        if (IsFunctionPointer(fn.ReturnClangType))
            return false;
        // std::optional has no meta-type spelling and the dispatch slot has no has-value bit.
        if (IsOptionalSpelling(fn.ReturnType))
            return false;
        if (!fn.ReturnDropped && !SupportedType(fn.ReturnClangType, isReturn: true))
            return false;
        // A pointer written as a *buffer* has no length in the signature, so the ABI cannot carry
        // it (QMatrix4x4::copyDataTo). Nothing in the bound set declares such a virtual, but the
        // rule is the same one the method path uses.
        if (fn.Params.Any(p => p.Mode == ParamMode.Out) && IsOutBufferMethod(fn.Name))
            return false;
        for (int i = 0; i < fn.Params.Count; i++)
        {
            var p = fn.Params[i];
            // A QIODevice byte buffer is an IntPtr by construction (QioDeviceBridge.cs).
            if (p.Buffer)
                continue;
            if (p.Type == null || IsOptionalSpelling(p.Type) || !SupportedType(p.ClangType, isParameter: true))
                return false;
            // The dispatch stub has no calling convention for a function pointer argument: a
            // managed override cannot be handed one, and Qt has no virtual like that in scope.
            if (ApiTypes.IsCallback(p.Type))
                return false;
            // A pointer to a runtime value type is an array on the managed side. Qt spells the
            // length as the parameter after it (`const QPoint *points, int count`); without one
            // (QPaintDevice::redirected's `QPoint *offset`, a single value written through) the
            // model has no faithful spelling, and a non-const array would be an output buffer the
            // dispatch cannot write back.
            if (IsStructPointer(p) && !IsConstArrayWithCount(fn.Params, i))
                return false;
        }
        return true;
    }

    static bool IsStructPointer(ParamFact p)
        => p.Type != null && p.Type.EndsWith("*", StringComparison.Ordinal)
           && ApiTypes.IsStruct(p.Type.Substring(0, p.Type.Length - 1));

    // A `const T *items, int count` pair: an input array an override can read.
    static bool IsConstArrayWithCount(List<ParamFact> ps, int index)
    {
        var p = ps[index];
        bool isConst = p.CppType != null
                       && p.CppType.Replace(" ", string.Empty)
                           .StartsWith("const", StringComparison.Ordinal);
        return isConst
               && index + 1 < ps.Count
               && (ps[index + 1].Type == "int" || ps[index + 1].Type == "unsigned int");
    }

    // libclang exposes no "is final" query, so the keyword is read from the declaration's own
    // text (`virtual int axisCount() const final;`). A final virtual can be called but never
    // overridden; the generated native subclass would not compile (C3248). It stays in the
    // virtuals list as a blocked slot (so it shadows the same signature declared further up) and
    // is published as a plain callable method.
    static readonly System.Text.RegularExpressions.Regex FinalKeyword =
        new(@"\bfinal\b", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    static bool IsFinalVirtual(CXCursor cursor)
    {
        // A declaration that came out of a macro has an extent spanning files, and SourceText
        // answers null for it; such a declaration is not `final`.
        var text = SourceText(clang.getCursorExtent(cursor));
        return text != null && FinalKeyword.IsMatch(text);
    }

    // The pure virtuals are mandatory for a concrete subclass, so they are recorded even when a
    // *private* redeclaration hides them: the chain needs the slot to shadow the public base
    // declaration further up, and the code generator marks it `noBase` (Blocked) instead of
    // installing a hook. See ChainOf in ApiCodeGen.

    // The classes that cross a virtual by value. Those are the only ones whose copyability the
    // model has to record: a virtual's by-value argument is cloned for the managed override, and
    // a class the binding cannot copy (Q_DISABLE_COPY: QDataStream) has to cross as a transient
    // handle instead. Collected before any class is rendered so the flag does not depend on the
    // order the roots are walked in.
    static readonly HashSet<string> VirtualValueClasses = new(StringComparer.Ordinal);

    static void CollectVirtualValueClasses(ClangIndex index)
    {
        VirtualValueClasses.Clear();
        foreach (var record in index.Classes.Values)
        {
            foreach (var child in Children(record))
            {
                if (clang.getCursorKind(child) != CXCursorKind.CXCursor_CXXMethod)
                    continue;
                if (clang.CXXMethod_isVirtual(child) == 0)
                    continue;
                // Operators are never override points (there is no C# operator to install), so
                // their parameters do not need the flag.
                if (clang.getCursorSpelling(child).ToString()
                    .StartsWith("operator", StringComparison.Ordinal))
                    continue;
                AddVirtualValueClass(clang.getCursorResultType(child), index);
                int count = clang.Cursor_getNumArguments(child);
                for (int i = 0; i < count; i++)
                    AddVirtualValueClass(
                        clang.getCursorType(clang.Cursor_getArgument(child, (uint)i)), index);
            }
        }
    }

    static void AddVirtualValueClass(CXType type, ClangIndex index)
    {
        var name = ModelName(type);
        if (name == null || name.EndsWith("*", StringComparison.Ordinal))
            return;
        // ModelName spells a global class by its simple name and a namespaced one by the full
        // path, which are the two keys the index keeps.
        if (index.Classes.ContainsKey(name) || index.QualifiedClasses.ContainsKey(name))
            VirtualValueClasses.Add(name);
    }

    static bool CanSubclassFromManaged(string className, ClangIndex index, HashSet<string> seen)
    {
        if (!seen.Add(className))
            return true;                        // already visited on this path
        if (!index.Classes.TryGetValue(className, out var record))
            return true;                        // an unbound base: nothing we can check
        // The generated native subclass has to construct its base. A class whose only
        // constructors take a private implementation reference (QAbstractAxis, QAbstractSeries,
        // QLegendMarker) cannot be default-constructed, and the generator's synthesized subclass
        // constructor has no way to supply one.
        if (!HasAccessibleDefaultCtor(record))
            return false;
        foreach (var child in Children(record))
        {
            if (clang.getCursorKind(child) != CXCursorKind.CXCursor_CXXMethod)
                continue;
            if (clang.CXXMethod_isPureVirtual(child) == 0)
                continue;
            var fn = Member(child);
            if (fn == null)
                return false;
            // The native subclass has to override every pure virtual it inherits - otherwise it
            // stays abstract and its constructor cannot be generated. That is possible exactly
            // when the virtual is published as an override point; a *private* one is recorded in
            // the chain but gets no hook (Qt's QAbstractListModel hides columnCount that way), so
            // it cannot count either.
            if (!PublishesAsVirtual(fn, className) || fn.Private)
                return false;
        }
        if (ClassBases.TryGetValue(className, out var bases))
            foreach (var b in bases)
            {
                // A bridge that keeps its slots on the bridged class itself (QIODevice) cannot
                // be passed down: a subclass would inherit pure virtuals whose overrides the
                // generated C# class does not publish, so the native subclass stays abstract.
                if (!VirtualBridges.PropagatesToSubclasses(b))
                    return false;
                if (!CanSubclassFromManaged(b, index, seen))
                    return false;
            }
        return true;
    }

    // Whether the class is one of the extension classes or inherits from one. The protected
    // *methods* of that subtree are published (createIndex, beginInsertRows - a model has to call
    // them on itself), and so is a protected virtual's conversion helper; outside the subtree a
    // protected member is of no use to a managed subclass.
    static readonly Dictionary<string, bool> extensionTree = new(StringComparer.Ordinal);

    static bool IsInExtensionTree(string className)
    {
        if (extensionTree.TryGetValue(className, out bool known))
            return known;
        extensionTree[className] = false;       // a cycle would otherwise not terminate
        bool result = false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>();
        queue.Enqueue(className);
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (!seen.Add(current))
                continue;
            if (Array.IndexOf(VirtualExtensionClasses, current) >= 0)
            {
                result = true;
                break;
            }
            if (ClassBases.TryGetValue(current, out var bases))
                foreach (var b in bases)
                    queue.Enqueue(b);
        }
        extensionTree[className] = result;
        return result;
    }

    // The classes whose protected *methods* a managed subclass has to call on itself: the item
    // model and the item delegate are the two extension points every real Qt application uses.
    static readonly string[] VirtualExtensionClasses =
    {
        "QAbstractItemModel", "QAbstractListModel", "QAbstractTableModel",
        "QAbstractItemDelegate", "QStyledItemDelegate", "QItemDelegate",
        // Work handed to a thread: a managed QRunnable implements run(), and a managed QThread
        // subclass overrides the same name (both are the standard Qt extension points).
        "QRunnable", "QThread",
        // A document object drawn by the application: QTextDocument asks the layout handler for
        // its intrinsic size and to paint itself, which is the textobject example.
        "QTextObjectInterface",
        // Custom filtering and sorting: QSortFilterProxyModel is how a real application narrows a
        // model down, and filterAcceptsRow/filterAcceptsColumn/lessThan are the hooks it overrides.
        "QSortFilterProxyModel",
    };

    // How one parameter crosses the boundary.
    internal enum ParamMode
    {
        In,         // a plain input
        Out,        // a non-const scalar pointer: Qt writes one value back (QColor::getRgb)
        Ref,        // a non-const scalar reference: in and out (QValidator::validate's int &pos)
        Invalid,    // we cannot express it; the declaration is rejected
    }

    // Qt's convention for "one extra output" is a non-const pointer, and for "in and out" a
    // non-const reference. A non-const reference to a *bound class* is neither: the managed
    // object *is* the native object, which is why Qt's own swap(QBrush &other) keeps working.
    // Anything else (a container, an enum, a string, a pointer to a pointer) is not expressible
    // and poisons the declaration.
    static ParamMode ParamModeOf(CXType type)
    {
        type = Unwrap(type);
        if (type.kind == CXTypeKind.CXType_Pointer)
        {
            if (type.PointeeType.IsConstQualified)
                return ParamMode.In;
            var name = ModelName(type);
            if (name == null)
                return ParamMode.Invalid;
            // uchar* is a byte buffer Qt *reads* (QImage's pixel data), not an output.
            if (name == "uchar*")
                return ParamMode.In;
            return IsScalarPointer(name) ? ParamMode.Out : ParamMode.In;
        }
        if (type.kind == CXTypeKind.CXType_LValueReference && !type.PointeeType.IsConstQualified)
        {
            var pointee = ModelName(type.PointeeType);
            if (pointee == null)
                return ParamMode.Invalid;
            if (RootClasses.Contains(pointee))
                // A runtime struct is a value on the managed side, so a non-const reference to one
                // has to surface as ref/out: there is no handle whose object the callee could
                // mutate. A boxed class keeps the older in-shape because the wrapper owns the
                // object the reference points at (QDeadlineTimer::swap used to rely on this too,
                // which is how a by-value copy silently lost the result).
                return ApiTypes.IsStruct(pointee) ? ParamMode.Ref : ParamMode.In;
            // QString is the one non-scalar Qt rewrites in place (QValidator::validate/fixup
            // rewrite the text, QClipboard::text fills in the subtype): the native side gets a
            // local QString and hands the updated copy back. The views are left out - a
            // QStringView local cannot bind to a QString&.
            if (pointee == "QString")
                return ParamMode.Ref;
            return IsScalarName(pointee) ? ParamMode.Ref : ParamMode.Invalid;
        }
        return ParamMode.In;
    }

    // A non-const scalar pointer is a single value *except* where Qt means "a buffer of N":
    // QMatrix4x4::copyDataTo(float *values) writes 16 floats and QMetaMethod::getParameterTypes
    // writes one int per parameter, neither of which an `out int`/`out float` can hold. The
    // pointer carries no length, so the only safe thing is to leave the declaration unbound.
    static bool IsOutBufferMethod(string name)
        => name is "copyDataTo" or "getParameterTypes";

    // The class/enum vocabulary the model is allowed to express.
    static bool IsContainerSpelling(string name)
        => name != null
           && (name.StartsWith("QList<", StringComparison.Ordinal)
               || name.StartsWith("QMap<", StringComparison.Ordinal)
               || name.StartsWith("QHash<", StringComparison.Ordinal)
               || name.StartsWith("QSet<", StringComparison.Ordinal)
               || name.StartsWith("QPair<", StringComparison.Ordinal));

    // Where a type sits decides which nesting it may express. A container is a value, so a list
    // element or a map value may be another container; a set element or a map key has to be
    // hashable, and a ValueTuple pair is, while an array/dictionary is not. A pair's own halves
    // are leaves: a pair of containers would make the managed tuple's equality disagree with
    // Qt's value equality.
    enum TypePosition
    {
        Value,
        Hashable,
        PairComponent,
    }

    static bool SupportedType(CXType type, bool isParameter = false, bool isReturn = false)
    {
        if (isParameter && ParamModeOf(type) == ParamMode.Invalid)
            return false;
        var name = ModelName(type);
        if (name == null)
            return false;
        // A function type is part of the vocabulary in both directions: a callback parameter is
        // a managed Action/Func, and a concrete callback return is the same delegate again.
        // QFunctionPointer, the signature-less typedef, is supported in both positions too; it
        // maps to the hand-written carrier struct.
        if (ApiTypes.IsCallback(name))
            return true;
        if (name.EndsWith("*"))
        {
            // A raw scalar pointer in return position has no length and no owner, so managed
            // code could neither bound nor free the buffer (QImage::bits(), QMatrix4x4::data()).
            // The parameter position is fine: it is an input array or an out value.
            if (isReturn && IsScalarPointer(name))
                return false;
            return SupportedTypes.Contains(name);
        }
        // std::optional is a top-level value only: its payload is a leaf, not a container/pair,
        // and it is never a container element or a pair half.
        if (TryUnwrapOptional(type, out var optionalValue))
            return SupportedLeaf(optionalValue);
        // Containers and pairs are recursive: the element codec now hands one container through
        // another, and a pair is a ValueTuple of two leaf values.
        if (IsContainerSpelling(name))
            return SupportedElementType(type, TypePosition.Value);

        var flags = FlagsName(type);
        if (flags != null)
            return ScopeIsPublishable(ScopeOfQualified(flags));

        if (SupportedTypes.Contains(name))
            // A span view borrows its storage from the call. A return would hand the managed
            // caller a view over a native temporary whose lifetime the binding cannot extend,
            // so only the parameter position is part of the vocabulary.
            return !(isReturn && ApiTypes.IsSpanView(name));

        var declaration = NoRef(type).CanonicalType.Declaration;
        if (clang.getCursorKind(declaration) != CXCursorKind.CXCursor_EnumDecl)
            return false;
        return ScopeIsPublishable(ScopeOfQualified(EnumTypeName(declaration)));
    }

    // A type in a container/pair position. Containers recurse through value positions; hash
    // positions accept leaves and pairs but not containers, because the managed array/HashSet/
    // Dictionary does not have Qt's value equality. A pair's halves are leaves only.
    static bool SupportedElementType(CXType type, TypePosition position)
    {
        if (TryUnwrapSequence(type, "QList", out var listElement))
            return position == TypePosition.Value && SupportedElementType(listElement, TypePosition.Value);
        if (TryUnwrapSequence(type, "QSet", out var setElement))
            return position == TypePosition.Value && SupportedElementType(setElement, TypePosition.Hashable);
        if (TryUnwrapAssoc(type, "QMap", out var mapKey, out var mapValue)
            || TryUnwrapAssoc(type, "QHash", out mapKey, out mapValue))
            return position == TypePosition.Value
                   && SupportedElementType(mapKey, TypePosition.Hashable)
                   && SupportedElementType(mapValue, TypePosition.Value);
        if (TryUnwrapPair(type, out var first, out var second))
            return position != TypePosition.PairComponent
                   && SupportedElementType(first, TypePosition.PairComponent)
                   && SupportedElementType(second, TypePosition.PairComponent);
        return SupportedLeaf(type);
    }

    // The leaf vocabulary of a container/pair element: the kinds the element codec knows. A
    // buffer, a view, a callback or another erased spelling has no per-element conversion.
    static bool SupportedLeaf(CXType type)
    {
        var name = ModelName(type);
        if (name == null)
            return false;
        if (name.EndsWith("*", StringComparison.Ordinal))
        {
            if (IsScalarPointer(name))
                return false;
            // A handle to a bound class is an element (QList<QWidget*>); a deliberately opaque
            // pointer has no wrapper to build.
            string pointee = name.Substring(0, name.Length - 1);
            return SupportedTypes.Contains(name) && RootClasses.Contains(pointee);
        }
        // The string views are not elements: the element codec hands QString across as UTF-16,
        // and a QStringView/QAnyStringView local cannot bind to the QString a container wants.
        if (name is "QString" or "QUuid" or "QChar" or "QVariant")
            return true;
        if (ApiTypes.IsStruct(name))
            return true;
        if (ScalarNames.Contains(name))
            return true;
        var flags = FlagsName(type);
        if (flags != null)
            return ScopeIsPublishable(ScopeOfQualified(flags));
        var declaration = NoRef(type).CanonicalType.Declaration;
        if (clang.getCursorKind(declaration) == CXCursorKind.CXCursor_EnumDecl)
            return ScopeIsPublishable(ScopeOfQualified(EnumTypeName(declaration)));
        // A bound class crossing by value (QByteArray, QHostAddress, QTextCharFormat).
        return RootClasses.Contains(name);
    }

    static string DescribeBlocked(CXType type)
    {
        var name = ModelName(type);
        if (name != null)
            return name;
        var spelling = clang.getTypeSpelling(type).ToString();
        if (spelling.Length == 0)
            return clang.getTypeKindSpelling(type.kind).ToString();
        // The coverage report groups by the container name; the debug log keeps the full
        // spelling, which is what says which element types are still missing.
        if (Environment.GetEnvironmentVariable("QTSHARP_MODEL_DEBUG") == "1")
            Console.WriteLine($"[model2-debug] blocked: {spelling}");
        var open = spelling.IndexOf('<');
        return open < 0 ? spelling : spelling.Substring(0, open) + "<...>";
    }

    // --------------------------------------------------------------- facts and rendering

    // The traits a class declaration carries, in one flag list.
    [Flags]
    internal enum ClassFlags
    {
        None = 0,
        Abstract = 1,
        // C++ lets the generated native subclass derive from it (no private/deleted destructor).
        Subclassable = 2,
        // An abstract class with no constructor of its own: the generator synthesizes the one a
        // managed subclass uses.
        SubclassCtor = 4,
        // The binding may delete instances it creates (the runtime wrapper owns the object).
        Owned = 8,
        // A by-value virtual parameter of this class cannot be cloned (QDataStream); the override
        // receives a transient wrapper instead. Only read from the type's own class entry.
        NonCopyable = 16,
        // The class declares `operator QVariant() const`, so a value of it can cross into a
        // QVariant as a real Qt value (QColor, QBrush, QIcon...). The extractor drops conversion
        // operators from the callable list; this flag is what keeps the conversion reachable.
        ToVariant = 32,
    }

    // The traits a method declaration carries.
    [Flags]
    internal enum MethodFlags
    {
        None = 0,
        Static = 1,
        Protected = 2,
        // The C++ return is the container's iterator; the published value is what it points at
        // (QJsonObject::insert) and the native call appends `.value()`.
        Iterator = 4,
        // `int foo() const`: the method does not mutate the receiver (the struct emitters pass
        // `this` by value rather than by reference).
        Const = 8,
        // The method hands a newly allocated object to the caller: the generated wrapper takes
        // ownership (FromOwnedHandle), and Dispose deletes the object. Conditional ownership is
        // not this flag - it is the `ownedWhenNull` field, which names the parameter that decides.
        OwnedReturn = 16,
        // Qt declares the method in a Q_SLOTS/Q_SLOT section, so moc registered it as a slot
        // (QMetaMethod::Slot). The generated method carries [QtNativeSlot], the read-side marker.
        Slot = 32,
        // The declaration is prefixed Q_INVOKABLE: Qt registers it as a method (QMetaMethod::Method),
        // not a slot. Kept apart from Slot because the attribute reports which one Qt made.
        Invokable = 64,
    }

    // The independent traits a parameter carries. How it crosses (in/out/ref) is a separate mode:
    // the two can be combined with each other but a parameter has exactly one mode, so that one is
    // an enum rather than a third bit that out|ref could set illegally.
    [Flags]
    internal enum ParamFlags
    {
        None = 0,
        // A QIODevice byte buffer: the model type is void*, the C++ type stays char*.
        Buffer = 1,
        // The declaration has a default argument.
        Optional = 2,
    }

    // The traits a virtual declaration carries. The model stores them as one flag list and the
    // code generator tests bits, instead of accumulating an independent boolean per trait.
    [Flags]
    internal enum VirtualFlags
    {
        None = 0,
        // Declared `= 0`: mandatory for a concrete subclass, and there is no base implementation
        // to chain to.
        Pure = 1,
        // A const member (`int foo() const`); the native override must repeat the qualifier.
        Const = 2,
        // A private virtual: Qt has an implementation but the generated subclass cannot reach it
        // (QAbstractListModel::columnCount), so no hook is installed.
        NoBase = 4,
        // `final`: callable but a further subclass may not override it (C3248).
        Final = 8,
    }

    internal class ParamFact
    {
        public string Name;
        public string Type;         // model type, null when the vocabulary cannot express it
        public CXType ClangType;
        // The spelling clang printed for the declaration. Only virtuals publish it: an override
        // has to repeat the base declaration exactly, and the model type has already dropped the
        // pointee const and the reference (const QMimeData * -> QMimeData*).
        public string CppType;
        public ParamMode Mode;      // input, out (non-const scalar pointer) or ref
        // A raw byte buffer handed to a QIODevice implementation (readData/writeData). Managed
        // code sees an IntPtr; the parameter is deliberately accepted though its C++ type is not
        // part of the vocabulary. See QioDeviceBridge.cs.
        public bool Buffer;
        public bool Optional;       // the C++ declaration has a default here
        public string Default;      // a literal the code generator can emit, or null
        // The C++ default expression verbatim, when it is not expressible as a C# default (a
        // boxed value: QColor(Qt::white), QHostAddress(QHostAddress::Any)). The managed parameter
        // then defaults to null and the native glue substitutes this expression.
        public string DefaultCpp;
    }

    internal class FnFact
    {
        public CXCursor Cursor;
        public string Name;
        public bool IsStatic;
        public bool IsVirtual;
        public bool IsPure;
        public bool IsConst;
        public bool Private;
        public bool IsCtor;
        // A protected member. Qt declares the ones a model must call on itself
        // (QAbstractItemModel::createIndex, beginInsertRows, ...) protected, so they are only
        // reachable through the generated subclass - the code generator emits them as such.
        public bool IsProtected;
        public string ReturnType;
        public CXType ReturnClangType;
        // A return value dropped on purpose: the method's result is not a managed type, but the
        // call is still useful. When the result is the container's iterator (insert) the value it
        // points at is what the caller wants, so the managed return is that element type; any
        // other unsupported return is published as void.
        public bool ReturnDropped;
        public bool ReturnFromIterator;
        // moc registered the declaration in the meta-object: a Q_SLOTS/Q_SLOT slot or a
        // Q_INVOKABLE method. The header scan sets these (the AST cannot see the markers), and
        // both stay off for a method nobody marked - a plain callable member.
        public bool IsSlot;
        public bool IsInvokable;
        public List<ParamFact> Params = new();
        // The longest marshalable prefix of the declaration: what the model emits.
        public List<ParamFact> Visible = new();
    }

    // A value type's implicit conversion into QVariant: QColor, QBrush, QIcon and the rest of the
    // GUI value types declare `operator QVariant() const`. libclang reports it as a conversion
    // function, which Member() deliberately skips (C# has no member to forward it to); the class
    // flag is the part the QVariant bridge needs.
    static bool HasVariantConversion(CXCursor record)
    {
        foreach (var child in Children(record))
        {
            if (clang.getCursorKind(child) != CXCursorKind.CXCursor_ConversionFunction)
                continue;
            if (clang.getCursorSpelling(child).ToString() == "operator QVariant")
                return true;
        }
        return false;
    }

    static string ClassJson(CXCursor record, Root root, ClangIndex index,
                            List<Program.SignalInfo> signals, HashSet<string> allSignalNames,
                            List<Program.PropertyInfo> properties,
                            List<Program.SlotInfo> slots,
                            Dictionary<string, EnumEntry> enums)
    {
        // The model (and the C# binding) uses the simple class name; the C++ qualified name is
        // carried alongside when they differ, so the native glue can spell Qt3DCore::QEntity.
        var className = root.ManagedClass;
        var isAbstract = clang.CXXRecord_isAbstract(record) != 0;
        var bases = ClassBases[className];
        // A class whose destructor is private cannot be derived from in C++ at all (QClipboard,
        // QStyleHints): there is no way to declare the native subclass that installs the vtable
        // hooks, so the class is published without one.
        var subclassable = IsSubclassable(record);

        var callable = Children(record).Select(Member).Where(m => m != null).ToList();

        // A class with a *secondary* bound base is that base as well: a QGraphicsObject is a
        // QGraphicsItem, a QWidget is a QPaintDevice, a QIODevice is a QIODeviceBase. C++ says so and
        // PyQt exposes it that way, but the binding models the first base as the C# base and the rest
        // as views - which left a QLegend with no setVisible() at all, since QLegend derives from
        // QGraphicsWidget and only QGraphicsItem declares it. The secondary base's public members are
        // added here, so they arrive by inheritance; they then go through exactly the same pipeline as
        // the class's own members, which is what keeps the virtual and vocabulary rules in charge.
        if (bases.Count > 1)
        {
            var declared = new HashSet<string>(callable.Select(SignatureKey), StringComparer.Ordinal);
            foreach (var secondaryName in bases.Skip(1))
            {
                if (!RootClasses.Contains(secondaryName)
                    || !index.Classes.TryGetValue(secondaryName, out var secondaryCursor))
                    continue;
                foreach (var fact in Children(secondaryCursor).Select(Member))
                {
                    if (fact == null || fact.IsCtor
                        || fact.Name.StartsWith("qt_", StringComparison.Ordinal))
                        continue;
                    if (Access(fact.Cursor) != CX_CXXAccessSpecifier.CX_CXXPublic)
                        continue;
                    if (!declared.Add(SignatureKey(fact)))
                        continue;
                    callable.Add(fact);
                }
            }
        }

        // The application object is a singleton, and PyQt spells its run loop and its exits on the
        // instance (`app.exec()`), which is what a C# user reaches for too - but C# refuses to call
        // a *static* member through an instance reference (CS0176), so a static exec/quit/exit is
        // unusable in the one spelling that reads naturally. They are published as instance
        // members instead; the native side still calls the real static (self->exec() resolves to
        // the same function - a static member function ignores the object expression).
        foreach (var m in callable)
        {
            if (IsApplicationSingletonMember(className, m.Name))
                m.IsStatic = false;
        }

        // Qt also re-declares exec() in QGuiApplication and QApplication. Those declarations are
        // dropped: keeping them would only hide the QCoreApplication one (CS0108 in the generated
        // binding) and bind a second, identical forwarder.
        callable.RemoveAll(m => IsRedundantApplicationExec(className, m.Name));


        // An abstract class a managed subclass can still derive from gets its constructors
        // published (as protected in C#): the native subclass is concrete because every pure
        // virtual it inherits is published as an override point (QAbstractButton, QLayout,
        // QAbstractItemModel). Only when the class declares no constructor at all does the
        // generator synthesize one.
        bool managedSubclass = isAbstract
                               && CanSubclassFromManaged(className, index, new HashSet<string>(StringComparer.Ordinal));
        var ctors = BindsCtors(className) && (!isAbstract || managedSubclass)
            ? callable.Where(m => m.IsCtor)
                .Where(m => Access(m.Cursor) == CX_CXXAccessSpecifier.CX_CXXPublic)
                // CppSharp only marks copy constructors after its own passes, so they have to be
                // recognised by shape here (QColor(const QColor&)).
                .Where(m => m.Visible.Count != 1 || m.Visible[0].Type != className)
                .Where(m => Accept(m, className))
                .GroupBy(CtorDedupeKey)
                .Select(g => g.First())
                .OrderBy(m => m.Params.Count)
                .ThenBy(SignatureKey, StringComparer.Ordinal)
                .ToList()
            : new List<FnFact>();

        var methods = callable
            // A virtual the model does not offer as an override point is still part of the API:
            // it belongs here as a plain callable member (QAbstractItemView::setModel,
            // QDialog::accept, QWidget::sizeHint). The one predicate decides that, so a virtual
            // that the virtuals list cannot express (QValidator::validate) comes back here with
            // its by-reference parameters intact. A *final* virtual is recorded in the chain (as
            // a blocked slot, so it shadows the same signature further up) but it is callable
            // only - no subclass may override it.
            .Where(m => !m.IsCtor && (!PublishesAsVirtual(m, className) || IsFinalVirtual(m.Cursor)))
            // Qt's "qt_" members are macro scaffolding (Q_OBJECT), not API, and have no exported
            // symbol either.
            .Where(m => !m.Name.StartsWith("qt_", StringComparison.Ordinal))
            .Where(m => !m.Name.StartsWith("operator", StringComparison.Ordinal))
            // Public members, plus the protected ones a *managed subclass* has to call on itself.
            // A model is the case: QAbstractItemModel declares createIndex/beginInsertRows/... as
            // protected, so without them a C# model can never produce a valid index or announce a
            // structural change. The generated native subclass exposes them (they stay protected
            // in C++, where nobody else can reach them); outside the extension tree protected
            // members are of no use and stay unpublished.
            //
            // Two shapes are left out: a protected *static* (there is no object to hang it on, and
            // QThread::setTerminationEnabled is not worth a shim) and one with a by-reference
            // parameter (the subclass helper takes the flat C ABI parameters, and an out parameter
            // is a statement rather than an expression there).
            .Where(m => Access(m.Cursor) == CX_CXXAccessSpecifier.CX_CXXPublic
                        || (m.IsProtected && subclassable && IsInExtensionTree(className)
                            && !m.IsStatic && m.Visible.All(p => p.Mode == ParamMode.In)))
            .Where(m => !allSignalNames.Contains(className + "::" + m.Name))
            .Where(m => Accept(m, className))
            .GroupBy(DedupeKey)
            .Select(g => g.First())
            .OrderBy(m => m.Name, StringComparer.Ordinal)
            .ThenBy(m => m.Params.Count)
            .ThenBy(SignatureKey, StringComparer.Ordinal)
            .ToList();

        // The methods moc registered in this class's meta-object. The header scan says *which*
        // declarations those are (a slots block, Q_SLOT, Q_INVOKABLE); the AST method of the same
        // name and parameter count is the one Qt generated the entry from. Nothing is forced into
        // the list: a declaration with no published counterpart - a slot that is also a virtual
        // (published as a virtual instead), a private one, or a signature the vocabulary drops -
        // is skipped. A name with several scanned overloads marks every AST overload with that
        // name and arity, which is the same rule SignalFactsOf uses.
        foreach (var info in slots.Where(s => s.ClassName == className))
        {
            foreach (var m in methods)
            {
                if (m.Name != info.Name || m.Params.Count != info.Arity)
                    continue;
                if (info.Invokable)
                    m.IsInvokable = true;
                else
                    m.IsSlot = true;
            }
        }

        // Only the virtuals this class declares, and only the names a managed override may
        // install. The dispatch chain is merged from the model by the code generator.
        //
        // A *private* virtual is recorded (with `noBase`) but the code generator must not override
        // it: Qt declares the three hooks QAbstractListModel hides (columnCount, hasChildren,
        // parent) as private precisely so that subclasses do not replace them, and a subclass
        // cannot chain to them either, since the generated native wrapper is not a friend.
        // Overriding one with `return default` made QAbstractListModel::columnCount answer 0
        // instead of 1 - and since QAbstractItemModel::index() goes through hasIndex() ->
        // columnCount(), every QModelIndex of a QStringListModel came back invalid (found by the
        // completer example: `model.index(0, 0).isValid()` was false and data() was empty).
        // It has to stay in the list, though, or the chain merge would walk past it and pick up
        // the public pure QAbstractItemModel::columnCount instead.
        var virtuals = callable
            // PublishesAsVirtual is the one decision shared with the methods list and with
            // CanSubclassFromManaged: every expressible virtual is a candidate (there is no name
            // list), including a private or final one - those are recorded as blocked slots so
            // they shadow a base declaration without getting a hook.
            .Where(m => PublishesAsVirtual(m, className))
            // An override has to repeat the base declaration exactly, so a virtual keeps its
            // whole parameter list - the marshalable-prefix rule is for callable members only.
            .Select(m => { m.Visible = m.Params; return m; })
            .GroupBy(DedupeKey)
            .Select(g => g.First())
            .OrderBy(m => m.Name, StringComparer.Ordinal)
            .ThenBy(m => m.Params.Count)
            .ToList();

        // A Q_PROPERTY is sugar over the accessors: both the READ getter and the (optional)
        // WRITE setter have to be published methods already, and the setter has to take exactly
        // the type the getter returns. Anything else - a QIcon-typed property whose accessors the
        // vocabulary rejects, an echoMode whose accessor returns an enum the class also nests -
        // is skipped, and the methods stay.
        var published = methods.Concat(virtuals).ToList();
        var classProperties = properties
            .Where(p => p.ClassName == className && p.Getter != null)
            .GroupBy(p => p.Name, StringComparer.Ordinal)
            .Select(g => g.First())
            .Select(p => (
                Property: p,
                Getter: published.FirstOrDefault(m => m.Name == p.Getter && m.Visible.Count == 0)))
            .Where(x => x.Getter != null && x.Getter.ReturnType != null && x.Getter.ReturnType != "void")
            .Select(x => (
                x.Property,
                x.Getter,
                // The setter is matched by *type*, not by name: Qt has several overloads
                // (QTimer::setInterval(int) and setInterval(std::chrono::milliseconds)) and only
                // the one that takes what the getter returns can be the property's setter.
                Setter: published.FirstOrDefault(m => m.Name == x.Property.Setter && m.Visible.Count == 1
                    && ApiTypes.Managed(m.Visible[0].Type ?? "?", RootClasses.ToArray())
                       == ApiTypes.Managed(x.Getter.ReturnType, RootClasses.ToArray()))))
            .Where(x => x.Property.Setter == null || x.Setter != null)
            .OrderBy(x => x.Property.Name, StringComparer.Ordinal)
            .ToList();

        // The signals this class declares: the header scan says *which* declarations are signals,
        // the AST says what their parameters are. A signal is published only when every parameter
        // is one the vocabulary can marshal; otherwise it is dropped (and stays out of `methods`
        // through allSignalNames - a signal is not a callable member).
        var signalFacts = SignalFactsOf(className, signals, callable);
        // A signal is exposed as a property named after it, so two of the same name cannot
        // coexist.
        var classSignals = signalFacts
            // A signal is emitted through the meta-object, whose argument marshalling has no
            // function-pointer slot; no signal in the bound set has one, so the type is kept out
            // of the signal surface rather than half-supported.
            .Where(f => f.Params.All(p => p.Type == null
                                          || (!ApiTypes.IsCallback(p.Type) && !IsOptionalSpelling(p.Type))))
            .GroupBy(f => f.Name + "(" + string.Join(",", f.Params.Select(p => p.Type)) + ")")
            .Select(g => g.First())
            .OrderBy(f => f.Name, StringComparer.Ordinal)
            .Select(f => new Program.SignalInfo
            {
                ClassName = className,
                SignalName = f.Name,
                // The model type is also the *normalized* spelling Qt stores in the meta-object
                // (QString, QWidget*, Qt::Orientation), which indexOfSignal matches literally -
                // clang's "const QString &" is not.
                Params = f.Params.Select(p => new Program.SignalParamInfo
                {
                    Name = p.Name,
                    CppType = p.Type,
                    ModelType = p.Type,
                }).ToList(),
            })
            .ToList();

        foreach (var fn in ctors.Concat(methods).Concat(virtuals))
            CollectEnums2(fn.ReturnClangType, fn.Visible, index, enums);
        // A signal's parameter types have to reach the enum table too: QAbstractItemDelegate's
        // commitData(QWidget*) and the signals carrying an enum are the only place that enum
        // appears.
        foreach (var f in signalFacts)
            CollectEnums2(f.Fn.ReturnClangType, f.Params, index, enums);
        // A published data member can be the only place an enum appears (QStyleOption::state is
        // QStyle::State), so its type has to contribute enums too.
        foreach (var field in FieldsOf(record))
            CollectEnums2(field.ClangType, new List<ParamFact>(), index, enums);

        var body = new StringBuilder();
        body.Append("    {\n");
        body.Append($"      \"name\": \"{className}\",\n");
        if (!string.Equals(root.Class, className, StringComparison.Ordinal))
            body.Append($"      \"cppName\": \"{root.Class}\",\n");
        body.Append($"      \"header\": \"{root.Module}/{root.Header}\",\n");
        body.Append($"      \"bases\": [{string.Join(", ", bases.Select(Json))}],\n");
        // An abstract class a managed subclass can still derive from: the native subclass is
        // concrete because every pure virtual it inherits is published as an override point, so
        // the code generator can give it a constructor (QAbstractItemModel/QAbstractTableModel).
        bool subclassCtor = isAbstract && subclassable && virtuals.Count > 0 && ctors.Count == 0
                            && CanSubclassFromManaged(className, index, new HashSet<string>(StringComparer.Ordinal));
        var classFlags = ClassFlags.None;
        if (isAbstract)
            classFlags |= ClassFlags.Abstract;
        if (subclassable)
            classFlags |= ClassFlags.Subclassable;
        if (subclassCtor)
            classFlags |= ClassFlags.SubclassCtor;
        if (OwnedOf(root))
            classFlags |= ClassFlags.Owned;
        // A class the binding cannot copy, when a virtual hands it over by value. Only the virtual
        // dispatch path copies a value (so an override owns its parameter); everywhere else a
        // boxed value crosses as a handle.
        if ((VirtualValueClasses.Contains(className) || VirtualValueClasses.Contains(root.Class))
            && !CopyableByValue(record))
            classFlags |= ClassFlags.NonCopyable;
        // `operator QVariant()` is a conversion function, not a callable Member(): it has no
        // name to forward and no parameter list. The flag is what lets the code generator publish
        // the conversion as an interface and register the value type with the QVariant bridge.
        if (HasVariantConversion(record))
            classFlags |= ClassFlags.ToVariant;
        if (classFlags != ClassFlags.None)
            body.Append("      \"flags\": [")
                .Append(string.Join(", ", ClassFlagNames(classFlags).Select(Json)))
                .Append("],\n");
        var fields = FieldsOf(record);
        if (fields.Count > 0)
        {
            body.Append("      \"fields\": [\n");
            for (int i = 0; i < fields.Count; i++)
            {
                body.Append($"        {{ \"name\": {Json(fields[i].Name)}, \"type\": {Json(fields[i].Type)} }}");
                body.Append(i + 1 < fields.Count ? ",\n" : "\n");
            }
            body.Append("      ],\n");
        }
        WriteConstructors2(body, ctors);
        WriteFunctions2(body, "methods", methods, className);
        WriteVirtuals2(body, virtuals);
        // Before the signals: WriteSignals is the last key and relies on having no trailing comma.
        WriteProperties2(body, classProperties);
        WriteSignals(body, classSignals);
        body.Append("    }\n");
        return body.ToString();
    }

    // A signal's parameter list, built from the AST declaration the header scan pointed at.
    // A signal is matched by name and by the number of *public* parameters - the scanner knows
    // the QPrivateSignal marker the AST spells as a nested type.
    static List<(FnFact Fn, string Name, List<ParamFact> Params)> SignalFactsOf(
        string className, List<Program.SignalInfo> signals, List<FnFact> callable)
    {
        var result = new List<(FnFact Fn, string Name, List<ParamFact> Params)>();
        foreach (var info in signals.Where(s => s.ClassName == className))
        {
            int arity = info.Params.Count(p => !p.Private);
            FnFact match = null;
            foreach (var m in callable)
            {
                if (m.IsCtor || m.Name != info.SignalName)
                    continue;
                if (result.Any(r => ReferenceEquals(r.Fn, m)))
                    continue;                       // an overload this run already claimed
                if (m.Params.Count(p => !IsPrivateSignalParam(p)) != arity)
                    continue;
                match = m;
                break;
            }
            if (match == null)
                continue;

            var ps = match.Params.Where(p => !IsPrivateSignalParam(p)).ToList();
            // Every parameter has to be marshalable, and a signal parameter is always an input:
            // there is no such thing as an out parameter on a signal. The string *views* are read
            // but cannot be emitted (a QStringView is not a QString, and the emit side has to
            // build the exact storage type Qt declared).
            if (ps.Any(p => p.Type == null || p.Mode != ParamMode.In
                            || p.Type is "QStringView" or "QAnyStringView"
                            // A span view has no moc argument storage: the emit side would have
                            // to build a native array and a two-word span, and no bound signal
                            // needs one. Calls and virtual overrides carry it instead.
                            || ApiTypes.IsSpanView(p.Type)
                            || !SupportedType(p.ClangType, isParameter: true)))
                continue;
            result.Add((match, info.SignalName, ps));
        }
        return result;
    }

    // moc puts a QPrivateSignal marker parameter on a "private" signal (QTimer::timeout). It
    // carries no data and is not part of the managed surface.
    static bool IsPrivateSignalParam(ParamFact p)
        => p.CppType != null && p.CppType.Contains("QPrivateSignal");

    // Whether C++ lets us derive from the class at all: a private (or deleted) destructor makes
    // every subclass undestructible, which MSVC rejects outright.
    static bool IsSubclassable(CXCursor record)
    {
        foreach (var child in Children(record))
        {
            if (clang.getCursorKind(child) != CXCursorKind.CXCursor_Destructor)
                continue;
            if (Access(child) == CX_CXXAccessSpecifier.CX_CXXPrivate)
                return false;
            if (clang.CXXMethod_isDeleted(child) != 0)
                return false;
        }
        return true;
    }

    // Whether the binding may copy a value of this class. A virtual's by-value parameter is
    // cloned so the managed override gets an object it can keep, and a class that switches
    // copying off (Q_DISABLE_COPY: QDataStream) has no copy constructor to call. Such a parameter
    // crosses as a transient handle over Qt's own object instead - it is alive for the duration
    // of the override, which is as long as the managed code may use it.
    static bool CopyableByValue(CXCursor record)
    {
        bool sawCopy = false;
        bool sawMove = false;
        foreach (var child in Children(record))
        {
            if (clang.getCursorKind(child) != CXCursorKind.CXCursor_Constructor)
                continue;
            if (clang.Cursor_getNumArguments(child) != 1)
                continue;
            var type = clang.getCursorType(clang.Cursor_getArgument(child, 0));
            if (!IsRecordOf(type, record))
                continue;
            // A parameter of the class's own type makes it a copy or a move constructor.
            if (Unwrap(type).kind == CXTypeKind.CXType_RValueReference)
            {
                sawMove = true;
                continue;
            }
            sawCopy = true;
            if (clang.CXXMethod_isDeleted(child) == 0
                && Access(child) == CX_CXXAccessSpecifier.CX_CXXPublic)
                return true;
        }
        // No copy constructor of its own: the implicit one exists - unless a move constructor was
        // declared, which deletes it.
        return !sawCopy && !sawMove;
    }

    static bool IsRecordOf(CXType type, CXCursor record)
    {
        var declaration = NoRef(type).CanonicalType.Declaration;
        return clang.getCursorKind(declaration) == clang.getCursorKind(record)
               && clang.getCursorUSR(declaration).ToString() == clang.getCursorUSR(record).ToString();
    }

    // The base classes that are bound types, in declaration order. Template bases
    // (QPolygon : QList<QPoint>) are not modelled.
    static List<string> BaseNames(CXCursor record)
    {
        var bases = new List<string>();
        foreach (var child in Children(record))
        {
            if (clang.getCursorKind(child) != CXCursorKind.CXCursor_CXXBaseSpecifier)
                continue;
            var name = ModelName(clang.getCursorType(child));
            if (name == null || name.EndsWith("*") || !RootClasses.Contains(name))
                continue;
            bases.Add(name);
        }
        return bases;
    }

    // Filled for a whole chunk before any of its classes is rendered, because the walk can go
    // either way along the chain.
    static readonly Dictionary<string, List<string>> ClassBases = new(StringComparer.Ordinal);

    // Whether the binding publishes a release path for the class: Dispose, a finalizer and the
    // native Destroy_<X> entry point.
    //
    // It used to be "the Roots flag, unless the class derives from QObject" - and that rule was
    // decided per *chunk* (a class whose primary base sat in another header looked like a plain
    // value type). The result was backwards: QSharedMemory/QTimer/QThread/QEventLoop, which a
    // program creates and should be able to release, had no Dispose at all, while QPushButton did.
    //
    // "Does Qt own this?" is a question about the *object*, not about the class, so the model no
    // longer answers it: the Roots flag says whether the managed side may ever release an instance
    // (true for everything a program can construct; false for the events Qt builds on the stack,
    // the item classes a view or a scene holds, and the few values Qt adopts by a route that
    // leaves no parent). The generated destructor answers the runtime half by asking Qt first -
    // `if (object->parent()) return;` - and the wrapper only ever releases what it created
    // (__ownsNative).
    static bool OwnedOf(Root root) => root.Owned;

    // Methods whose C++ return value is a *new* object the caller has to release. The headers do
    // not spell ownership, so the list is hand-maintained, exactly like the graphics-item adoption
    // list in the code generator. A null value means the return is always ours; a non-null value
    // names the parameter that decides - the return is ours only when that parameter is null
    // (QWidget::createWindowContainer hands back a parented child otherwise, which Qt owns). The
    // extractor records the answer in the model, so a hand-edited model is never the source.
    static readonly Dictionary<(string Class, string Method), string> OwnedReturns = new()
    {
        [("QScrollArea", "takeWidget")] = null,
        [("QWidget", "createWindowContainer")] = "parent",
    };

    // The ownership annotation for one method: whether the return is ours, and when it is
    // conditional, the parameter that has to be null. The predicate is checked against the
    // declaration, because a renamed parameter would otherwise silently turn the annotation off.
    static (bool Owned, string WhenNull) OwnedReturnOf(string className, FnFact method)
    {
        if (!OwnedReturns.TryGetValue((className, method.Name), out string whenNull))
            return (false, null);
        if (whenNull != null && !method.Visible.Any(p => p.Name == whenNull))
            throw new InvalidOperationException(
                $"OwnedReturns lists {className}::{method.Name} as owned when '{whenNull}' is null, " +
                "but the declaration has no such parameter.");
        return (true, whenNull);
    }

    // The application classes. Their exec()/quit()/exit() act on the process's one application
    // object, so the binding publishes them as *instance* members: C# cannot call a static member
    // through an instance reference, and `app.Exec()` is the spelling PyQt (and every reader) uses.
    static bool IsApplicationClassName(string className) =>
        className is "QCoreApplication" or "QGuiApplication" or "QApplication";

    static bool IsApplicationSingletonMember(string className, string name) =>
        IsApplicationClassName(className) && name is "exec" or "quit" or "exit";

    // QGuiApplication::exec and QApplication::exec are re-declarations of QCoreApplication::exec.
    // The model keeps the one that can be inherited.
    static bool IsRedundantApplicationExec(string className, string name) =>
        className is "QGuiApplication" or "QApplication" && name == "exec";


    // One class-body child that is a function: methods, constructors, operators and templates.
    static unsafe FnFact Member(CXCursor cursor)
    {
        var kind = clang.getCursorKind(cursor);
        if (kind != CXCursorKind.CXCursor_Constructor &&
            kind != CXCursorKind.CXCursor_CXXMethod &&
            kind != CXCursorKind.CXCursor_FunctionTemplate)
            return null;

        // Qt's Q_WEAK_OVERLOAD is "template <typename = void>", so a plain-looking member comes
        // back as a function template: libclang reports no arguments for the template cursor
        // itself, and the signature lives in the templated declaration underneath it - or, when
        // there is none, in the function type (which loses only the names and defaults).
        var handle = cursor;
        if (kind == CXCursorKind.CXCursor_FunctionTemplate)
        {
            if (!CallableTemplate(PrettyPrinted(cursor)))
                return null;
            var inner = new InnerDecl();
            cursor.VisitChildren(inner.Visit, default);
            if (inner.Found)
                handle = inner.Cursor;
        }

        var isCtor = clang.getCursorKind(handle) == CXCursorKind.CXCursor_Constructor;
        // A member whose name equals its class's is a constructor, whatever libclang calls it:
        // Q_WEAK_OVERLOAD wraps a constructor in the `template <typename = void>` trick
        // (QVersionNumber(const QList<int> &)), and the cursor then reads as a function template.
        // Without this the constructor is published as a method named after the class, and the
        // generated forwarder (`self->QVersionNumber(...)`) does not compile.
        if (!isCtor)
        {
            var parent = clang.getCursorSemanticParent(handle);
            if (clang.getCursorKind(parent) == CXCursorKind.CXCursor_ClassDecl ||
                clang.getCursorKind(parent) == CXCursorKind.CXCursor_StructDecl)
                isCtor = clang.getCursorSpelling(handle).ToString() == clang.getCursorSpelling(parent).ToString();
        }
        if (!isCtor && !IsCopyableResult(clang.getCursorResultType(handle)))
            return null;
        // `= delete` removes a member from the API rather than declaring one. Qt uses it to turn a
        // stray argument into a compile error (QCborValue(const void *) = delete), and taking the
        // declaration at face value publishes an untyped-pointer constructor that cannot compile.
        if (clang.CXXMethod_isDeleted(handle) != 0)
            return null;
        // A byte buffer only makes sense as an argument: a returned one would have no length.
        if (!isCtor && ModelName(clang.getCursorResultType(handle)) == "uchar*")
            return null;

        var fn = new FnFact
        {
            Cursor = handle,
            Name = clang.getCursorSpelling(handle).ToString(),
            IsCtor = isCtor,
            IsStatic = clang.CXXMethod_isStatic(handle) != 0,
            IsVirtual = clang.CXXMethod_isVirtual(handle) != 0,
            IsPure = clang.CXXMethod_isPureVirtual(handle) != 0,
            IsConst = clang.CXXMethod_isConst(handle) != 0,
            // A *private* virtual cannot be called from the generated subclass at all, so a
            // managed override has no base implementation to chain to (Qt declares
            // QAbstractListModel::columnCount private).
            Private = !isCtor && Access(handle) == CX_CXXAccessSpecifier.CX_CXXPrivate,
            IsProtected = !isCtor && Access(handle) == CX_CXXAccessSpecifier.CX_CXXProtected,
            ReturnType = isCtor ? "void" : ModelName(clang.getCursorResultType(handle)),
            ReturnClangType = clang.getCursorResultType(handle),
        };
        if (fn.Name.Length == 0)
            fn.Name = clang.getCursorSpelling(cursor).ToString();

        // QJsonObject::insert and QJsonArray::insert return the class's nested iterator, which no
        // managed type can represent. Taking an iterator is how C++ reaches the value, so the
        // managed return is that value (the glue spells the call `insert(...).value()`). A
        // non-iterator unsupported return stays a plain void call.
        if (!isCtor && fn.Name == "insert" && !SupportedType(fn.ReturnClangType, isReturn: true))
        {
            string spelling = Spelling(fn.ReturnClangType);
            string parent = clang.getCursorSpelling(clang.getCursorSemanticParent(handle)).ToString();
            // The cursor spells the nested type unqualified ("iterator") in the class scope, and
            // qualified when the model names it from outside.
            bool iteratorReturn = spelling == "iterator" || spelling == "const_iterator"
                                  || spelling.EndsWith("::iterator", StringComparison.Ordinal)
                                  || spelling.EndsWith("::const_iterator", StringComparison.Ordinal);
            if (iteratorReturn && (parent == "QJsonObject" || parent == "QJsonArray"))
            {
                fn.ReturnType = "QJsonValue";
                fn.ReturnFromIterator = true;
            }
            else
            {
                fn.ReturnType = "void";
            }
            fn.ReturnDropped = true;
        }

        int count = clang.Cursor_getNumArguments(handle);
        if (count < 0)
        {
            var signature = clang.getCursorType(handle);
            var names = TemplateParamNames(cursor);
            for (uint i = 0; i < (uint)signature.NumArgTypes; i++)
            {
                var type = signature.GetArgType(i);
                var spelled = names != null && i < names.Count ? names[(int)i] : null;
                fn.Params.Add(new ParamFact
                {
                    Name = spelled ?? "arg" + i,
                    Type = ModelName(type),
                    ClangType = type,
                    CppType = ParamCppSpelling(type),
                });
            }
        }
        else
        {
            for (uint i = 0; i < count; i++)
            {
                var arg = clang.Cursor_getArgument(handle, i);
                var spelled = clang.getCursorSpelling(arg).ToString();
                var type = clang.getCursorType(arg);
                var fact = new ParamFact
                {
                    Name = spelled.Length > 0 ? spelled : "arg" + i,
                    Type = ModelName(type),
                    ClangType = type,
                    CppType = ParamCppSpelling(type),
                };
                // libclang has no "has default argument" query: the default argument shows up as
                // the expression child of the ParmDecl cursor. An array declarator also has
                // expression children (the bounds of `GLfloat value[2][2]`), so the declaration's
                // own text has to show an initialiser before the child is taken for a default.
                var probe = new FirstExpr();
                arg.VisitChildren(probe.Visit, default);
                if (probe.HasRange && !IsArrayDeclarator(arg))
                {
                    fact.Optional = true;
                    var text = SourceText(probe.Range);
                    fact.Default = DefaultLiteral2(text, fact.Type);
                    if (fact.Default == null)
                        fact.DefaultCpp = CppDefaultExpression(text);
                    if (Environment.GetEnvironmentVariable("QTSHARP_MODEL_DEBUG") == "1")
                        Console.WriteLine($"[model2-debug] {fn.Name}({fact.Name}) default: '{text}' kind={clang.getCursorKind(probe.Cursor).ToString().Replace("CXCursor_", "")} type={fact.Type} literal={fact.Default} cpp={fact.DefaultCpp}");
                }
                fn.Params.Add(fact);
            }
        }

        foreach (var p in fn.Params)
            p.Mode = ParamModeOf(p.ClangType);

        // QIODevice's read/watch hooks hand the implementation a raw byte buffer; the mapping
        // lives with the bridge registry (Bridges.cs).
        VirtualBridges.MapParameters(fn, clang.getCursorSpelling(clang.getCursorSemanticParent(handle)).ToString());

        fn.Visible = VisibleParamsOf(fn);
        return fn;
    }

    // A namespace-scope function (qCompress, qRegisterResourceData, qDrawShadePanel, ...). It is
    // the same shape as a static method, minus the class: no self, no virtuals, no access.
    static unsafe FnFact FreeFunction(CXCursor cursor)
    {
        var spelling = clang.getCursorSpelling(cursor).ToString();
        if (spelling.Length == 0)
            return null;
        var returnClang = clang.getCursorResultType(cursor);
        if (ModelName(returnClang) == "uchar*")
            return null;        // a byte buffer only makes sense as an argument
        if (!IsCopyableResult(returnClang))
            return null;

        var fn = new FnFact
        {
            Cursor = cursor,
            Name = spelling,
            ReturnType = ModelName(returnClang),
            ReturnClangType = returnClang,
        };

        int count = clang.Cursor_getNumArguments(cursor);
        if (count < 0)
            return null;        // a template / unprototyped function: no explicit parameters
        for (uint i = 0; i < count; i++)
        {
            var arg = clang.Cursor_getArgument(cursor, i);
            var spelled = clang.getCursorSpelling(arg).ToString();
            var type = clang.getCursorType(arg);
            var fact = new ParamFact
            {
                Name = spelled.Length > 0 ? spelled : "arg" + i,
                Type = ModelName(type),
                ClangType = type,
                CppType = ParamCppSpelling(type),
            };
            var probe = new FirstExpr();
            arg.VisitChildren(probe.Visit, default);
            if (probe.HasRange && !IsArrayDeclarator(arg))
            {
                fact.Optional = true;
                fact.Default = DefaultLiteral2(SourceText(probe.Range), fact.Type);
                if (fact.Default == null)
                    fact.DefaultCpp = CppDefaultExpression(SourceText(probe.Range));
            }
            fn.Params.Add(fact);
        }

        foreach (var p in fn.Params)
            p.Mode = ParamModeOf(p.ClangType);
        fn.Visible = VisibleParamsOf(fn);
        return fn;
    }

    // The Qt modules whose public free functions we publish, and the same one-pass filter the
    // classes get: an exported, non-inline, non-variadic, non-template function whose whole
    // signature is inside the vocabulary.
    static unsafe void CollectFreeFunctions(ClangIndex index, ModelPart part)
    {
        var modules = new[] { "QtCore", "QtGui", "QtWidgets", "QtNetwork", "QtSvg", "QtSvgWidgets", "QtPrintSupport", "QtXml", "QtOpenGLWidgets", "QtOpenGL" }
            .Select(m => (Name: m, Dir: Path.GetFullPath(Path.Combine(QtLibrary.QtIncludeRoot, m)) + Path.DirectorySeparatorChar))
            .ToArray();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var cursor in index.Functions)
        {
            var name = clang.getCursorSpelling(cursor).ToString();
            // Operators have no C# spelling, and these are internal helpers that happen to be
            // exported (the equality-comparison macro's comparesEqual, the aligned allocators, the
            // qHash plumbing) - not part of the API PyQt publishes.
            if (name.Length == 0 || name.StartsWith("operator", StringComparison.Ordinal)
                || name.StartsWith("qt_", StringComparison.Ordinal) || DeniedFunctions.Contains(name))
                continue;
            if (clang.Cursor_isFunctionInlined(cursor) != 0)
                continue;
            if (clang.Cursor_isVariadic(cursor) != 0)
                continue;
            if (clang.getCursorLinkage(cursor) != CXLinkageKind.CXLinkage_External)
                continue;
            if (clang.Cursor_getStorageClass(cursor) != CX_StorageClass.CX_SC_None)
                continue;
            var location = clang.getCursorLocation(cursor);
            location.GetSpellingLocation(out var file, out _, out _, out _);
            if (file.Handle == IntPtr.Zero)
                continue;
            var path = Path.GetFullPath(clang.getFileName(file).ToString());
            var module = modules.FirstOrDefault(m => path.StartsWith(m.Dir, StringComparison.OrdinalIgnoreCase));
            if (module.Name == null)
                continue;

            var fn = FreeFunction(cursor);
            if (fn == null || !Accept(fn, string.Empty))
                continue;
            // An enum in the signature (Qt::ChecksumType) is only published if it is collected
            // here, exactly as a class's methods collect theirs.
            CollectEnums2(fn.ReturnClangType, fn.Visible, index, part.Enums);
            // Fold overloads that collapse to one managed signature, the same way class methods
            // do, or the generated C# would be two methods with identical parameters (CS0111).
            if (!seen.Add(DedupeKey(fn)))
                continue;
            part.Functions.Add(FunctionJson(fn, module.Name + "/" + Path.GetFileName(path)));
        }
        Console.WriteLine($"[model2] {part.Functions.Count} free function(s) published");
    }

    // Exported but internal: not the API PyQt publishes, and several take raw void* buffers.
    static readonly HashSet<string> DeniedFunctions = new(StringComparer.Ordinal)
    {
        "comparesEqual", "qbswap", "qMallocAligned", "qReallocAligned", "qFreeAligned",
        "qmemrchr", "qFlagLocation", "qHashBits", "qHasPixmapTexture",
        "qAreNtfsPermissionChecksEnabled", "qDisableNtfsPermissionChecks", "qEnableNtfsPermissionChecks",
    };

    // One namespace function, in the same shape a method has (so the code generator reads it with
    // the same queries). The name is the C++ spelling; the class-free C# side is a static class.
    // The header is what the generated C++ glue has to include to see the declaration.
    static string FunctionJson(FnFact fn, string header)
    {
        var sb = new StringBuilder();
        sb.Append("{ \"name\": ").Append(Json(fn.Name));
        sb.Append(", \"header\": ").Append(Json(header));
        sb.Append(", \"returnType\": ").Append(Json(fn.ReturnType));
        sb.Append(", \"parameters\": [");
        sb.Append(string.Join(", ", fn.Visible.Select(p => ParamJson2(p))));
        sb.Append("] }");
        return sb.ToString();
    }

    static CX_CXXAccessSpecifier Access(CXCursor cursor) => clang.getCXXAccessSpecifier(cursor);

    // The generated glue hands a returned value to managed code by copying it, so a class whose
    // copy constructor is deleted (QDataStream, returned by its own fluent writeBytes) cannot be
    // a return type at all.
    static bool IsCopyableResult(CXType type)
    {
        type = Unwrap(type);
        if (type.kind == CXTypeKind.CXType_LValueReference ||
            type.kind == CXTypeKind.CXType_RValueReference)
            type = type.PointeeType;
        var declaration = type.CanonicalType.Declaration;
        if (clang.getCursorKind(declaration) != CXCursorKind.CXCursor_ClassDecl &&
            clang.getCursorKind(declaration) != CXCursorKind.CXCursor_StructDecl)
            return true;
        foreach (var child in Children(declaration))
        {
            if (clang.getCursorKind(child) != CXCursorKind.CXCursor_Constructor)
                continue;
            if (clang.CXXConstructor_isCopyConstructor(child) != 0)
                return clang.CXXMethod_isDeleted(child) == 0;
        }
        return true;    // an implicitly declared copy constructor
    }

    static readonly HashSet<string> TypeWords = new(StringComparer.Ordinal)
    {
        "void", "bool", "char", "short", "int", "long", "float", "double", "signed", "unsigned",
        "const", "volatile", "auto", "wchar_t", "char8_t", "char16_t", "char32_t", "size_t",
        "qreal", "qsizetype", "qint8", "quint8", "qint16", "quint16", "qint32", "quint32",
        "qint64", "quint64", "qlonglong", "qulonglong", "uint", "ulong", "ushort", "uchar",
    };

    static unsafe string PrettyPrinted(CXCursor cursor)
    {
        var policy = clang.getCursorPrintingPolicy(cursor);
        try
        {
            using var printed = clang.getCursorPrettyPrinted(cursor, policy);
            return printed.ToString();
        }
        finally
        {
            clang.PrintingPolicy_dispose(policy);
        }
    }

    // A function template can only be called without an explicit template argument when every
    // template parameter has a default. Qt's Q_WEAK_OVERLOAD is "template <typename = void>", so
    // it is callable; QVariant::canConvert<T>() is not, and there is nothing to bind.
    static bool CallableTemplate(string pretty)
    {
        int open = pretty.IndexOf('<');
        if (open < 0)
            return true;
        int depth = 0, close = -1;
        for (int i = open; i < pretty.Length; i++)
        {
            if (pretty[i] == '<') depth++;
            else if (pretty[i] == '>' && --depth == 0) { close = i; break; }
        }
        if (close < 0)
            return false;
        foreach (var parameter in SplitAtTopLevel(pretty.Substring(open + 1, close - open - 1)))
            if (!parameter.Contains('='))
                return false;
        return true;
    }

    // libclang does not expose the declaration inside a function template, so the parameter names
    // are recovered from clang's pretty-printed declaration. Only the names are missing; the
    // types come from the function type.
    static List<string> TemplateParamNames(CXCursor cursor)
    {
        var text = PrettyPrinted(cursor);
        int open = text.IndexOf('(');
        if (open < 0)
            return null;
        int depth = 0, close = -1;
        for (int i = open; i < text.Length; i++)
        {
            if (text[i] == '(') depth++;
            else if (text[i] == ')' && --depth == 0) { close = i; break; }
        }
        if (close < 0)
            return null;

        var names = new List<string>();
        foreach (var part in SplitAtTopLevel(text.Substring(open + 1, close - open - 1)))
        {
            // Drop a default argument, then the name is the last identifier of what is left.
            var declaration = part;
            int equals = IndexAtTopLevel(declaration, '=');
            if (equals >= 0)
                declaration = declaration.Substring(0, equals);
            var tokens = declaration.Split(new[] { ' ', '\t', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries);
            var last = tokens.Length == 0 ? null : tokens[tokens.Length - 1].Trim('*', '&');
            names.Add(last != null && IsIdentifier(last) && !TypeWords.Contains(last) ? last : null);
        }
        return names;
    }

    static bool IsIdentifier(string text)
    {
        if (text.Length == 0 || (!char.IsLetter(text[0]) && text[0] != '_'))
            return false;
        return text.All(c => char.IsLetterOrDigit(c) || c == '_');
    }

    static IEnumerable<string> SplitAtTopLevel(string text)
    {
        var parts = new List<string>();
        int depth = 0, start = 0;
        for (int i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '(' || c == '<' || c == '[') depth++;
            else if (c == ')' || c == '>' || c == ']') depth--;
            else if (c == ',' && depth == 0) { parts.Add(text.Substring(start, i - start)); start = i + 1; }
        }
        if (start < text.Length)
            parts.Add(text.Substring(start));
        return parts.Where(p => p.Trim().Length > 0);
    }

    static int IndexAtTopLevel(string text, char needle)
    {
        int depth = 0;
        for (int i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '(' || c == '<' || c == '[') depth++;
            else if (c == ')' || c == '>' || c == ']') depth--;
            else if (c == needle && depth == 0) return i;
        }
        return -1;
    }

    sealed class InnerDecl
    {
        public CXCursor Cursor;
        public bool Found;

        public unsafe CXChildVisitResult Visit(CXCursor cursor, CXCursor parent, void* data)
        {
            if (!Found)
            {
                var kind = clang.getCursorKind(cursor);
                if (kind == CXCursorKind.CXCursor_CXXMethod ||
                    kind == CXCursorKind.CXCursor_FunctionDecl ||
                    kind == CXCursorKind.CXCursor_Constructor)
                {
                    Cursor = cursor;
                    Found = true;
                }
            }
            return CXChildVisitResult.CXChildVisit_Continue;
        }
    }

    sealed class FirstExpr
    {
        public CXCursor Cursor;
        public CXSourceRange Range;
        public bool HasRange;

        public unsafe CXChildVisitResult Visit(CXCursor cursor, CXCursor parent, void* data)
        {
            // A ParmDecl's first children are the type references of its own type; the default
            // argument is the expression child.
            var kind = clang.getCursorKind(cursor);
            if (!HasRange && kind >= CXCursorKind.CXCursor_FirstExpr && kind <= CXCursorKind.CXCursor_LastExpr)
            {
                Cursor = cursor;
                Range = clang.getCursorExtent(cursor);
                HasRange = true;

                // A cast or a parenthesised default is rendered as its operand, which is what the
                // CppSharp side sees: static_cast<Qt::MatchFlags>(Qt::A|Qt::B) -> Qt::A|Qt::B.
                if (IsTransparent(kind))
                {
                    var inner = new FirstExpr();
                    cursor.VisitChildren(inner.Visit, default);
                    if (inner.HasRange)
                    {
                        Cursor = inner.Cursor;
                        Range = inner.Range;
                    }
                }
            }
            return CXChildVisitResult.CXChildVisit_Continue;
        }

        static bool IsTransparent(CXCursorKind kind) =>
            kind == CXCursorKind.CXCursor_CXXStaticCastExpr ||
            kind == CXCursorKind.CXCursor_CXXFunctionalCastExpr ||
            kind == CXCursorKind.CXCursor_CStyleCastExpr ||
            kind == CXCursorKind.CXCursor_CXXConstCastExpr ||
            kind == CXCursorKind.CXCursor_CXXReinterpretCastExpr ||
            kind == CXCursorKind.CXCursor_CXXDynamicCastExpr ||
            kind == CXCursorKind.CXCursor_ParenExpr;
    }

    // The source text of a range, using spelling locations: a declaration that came out of a
    // macro (Q_OBJECT's tr/metaObject/...) otherwise resolves to the macro invocation token.
    static string SourceText(CXSourceRange range)
    {
        var start = clang.getRangeStart(range);
        var end = clang.getRangeEnd(range);
        start.GetSpellingLocation(out var file, out _, out _, out var from);
        end.GetSpellingLocation(out var toFile, out _, out _, out var to);
        if (file.Handle == IntPtr.Zero || file.Handle != toFile.Handle || to <= from)
            return null;
        var contents = CurrentUnit.GetFileContents(file, out var size);
        if (to > (ulong)size)
            return null;
        var text = Encoding.UTF8.GetString(contents.Slice((int)from, (int)(to - from)));
        return string.Join(" ", text.Split((char[])null, StringSplitOptions.RemoveEmptyEntries));
    }

    // --------------------------------------------------------------- model rules
    // The parameters we can actually marshal: the *longest prefix* of the declaration.
    //
    // Dropping an unmarshalable parameter is only safe if it is defaulted, because C++ then
    // guarantees that everything after it is defaulted too. A required parameter we cannot
    // marshal rejects the whole declaration instead (it is kept here so the signature check
    // fails).
    static List<ParamFact> VisibleParamsOf(FnFact fn)
    {
        var result = new List<ParamFact>();
        foreach (var p in fn.Params)
        {
            if (p.Type != null && SupportedType(p.ClangType, isParameter: true))
            {
                // A by-reference parameter cannot carry a C# default (`out int a = 0` is not
                // legal), so an optional one is dropped and the C++ default applies - which is
                // exactly what QColor::getRgb(int *r, int *g, int *b, int *a = nullptr) means.
                if (p.Mode != ParamMode.In && p.Optional)
                    break;
                // A boxed value parameter whose optional default we cannot express (QRect(),
                // QVariant(), QSize(-1, -1)) used to end the signature here. It does not have to:
                // the managed parameter defaults to null and the native glue substitutes the C++
                // default expression (QColor(Qt::white), QHostAddress(QHostAddress::Any)) - so
                // QPixmap::fill(QColor), QWidget::grab(QRect) and QTcpServer::listen(address,
                // port) keep their parameters. The same goes for an enum whose default is not an
                // enumerator (QNativeIpcKey::DefaultTypeForOs): that one still truncates, because
                // the C# default would be 0 and 0 is the one value Qt reserved for "invalid".
                if (p.Optional && p.Default == null)
                {
                    if (RootClasses.Contains(p.Type) && p.DefaultCpp != null)
                    {
                        result.Add(p);
                        continue;
                    }
                    if (RootClasses.Contains(p.Type) || p.Type.Contains("::"))
                        break;
                }
                result.Add(p);
                continue;
            }
            if (!p.Optional)
                result.Add(p);      // not droppable: poison the signature so the method is rejected
            break;
        }
        return result;
    }

    static bool Accept(FnFact fn, string className)
    {
        var blocker = fn.ReturnDropped || SupportedType(fn.ReturnClangType, isReturn: true)
            ? null
            : DescribeBlocked(fn.ReturnClangType);
        if (blocker == null && fn.Visible.Any(p => p.Mode != ParamMode.In))
        {
            // A by-reference parameter is fine on a plain method: the generated forwarder carries
            // it through an out slot, and the managed spelling is `ref`/`out`. (A virtual with one
            // is an override point - PublishesAsVirtual accepts it - and its dispatch writes the
            // value back.) A constructor has no such slot, and a pointer written as a *buffer*
            // has no length the ABI could carry.
            if (fn.IsCtor)
                // The generated constructor forwarders take the flat C ABI types and have no
                // room for the extra out slot a by-reference parameter needs.
                blocker = "a by-reference constructor parameter";
            else if (IsOutBufferMethod(fn.Name))
                blocker = "a buffer written through a non-const pointer";
        }
        if (blocker == null)
        {
            foreach (var p in fn.Visible)
            {
                // A QIODevice byte buffer is an IntPtr by construction (QioDeviceBridge.cs); its
                // C++ type is deliberately outside the vocabulary.
                if (p.Buffer)
                    continue;
                if (p.Type != null && SupportedType(p.ClangType, isParameter: true))
                    continue;
                blocker = DescribeBlocked(p.ClangType);
                break;
            }
        }
        if (blocker == null)
            return true;

        Skipped2.TryGetValue(blocker, out int n);
        Skipped2[blocker] = n + 1;
        // Which declaration the type blocks is what says whether the gap is worth closing, so
        // the debug log names the function and the blocker together.
        if (Environment.GetEnvironmentVariable("QTSHARP_MODEL_DEBUG") == "1")
            Console.WriteLine($"[model2-debug] skipped {fn.Name}({string.Join(",", fn.Visible.Select(p => p.Type ?? "?"))}) blocked by {blocker}");
        return false;
    }

    // Overloads are keyed by the *managed* signature: two C++ overloads that surface as the same
    // C# method cannot both be generated. Qt regularly declares a view overload next to the
    // owning type (QObject::setObjectName(QString) / (QAnyStringView)); both become
    // `SetObjectName(string)`, so only the first declaration is kept.
    static string DedupeKey(FnFact fn)
        => fn.Name + "(" + string.Join(",", fn.Visible.Select(p => ApiTypes.Managed(p.Type ?? "?", RootClasses.ToArray()))) + ")";

    // Constructors all surface as the same C# name, so overloads that only differed by a dropped
    // parameter have to be folded by shape alone.
    static string CtorDedupeKey(FnFact fn)
        => "(" + string.Join(",", fn.Visible.Select(p => ApiTypes.Managed(p.Type ?? "?", RootClasses.ToArray()))) + ")";

    static string SignatureKey(FnFact fn)
        => fn.Name + "(" + string.Join(",", fn.Visible.Select(p => p.Type ?? "?")) + ")";

    // A default argument is only handed to C# when it is a plain literal; anything else becomes a
    // type default. Enumerators matter here: `default` is the zero member, which is not the same
    // as the declared default (Qt::BrushStyle's zero is NoBrush, while QBrush::QBrush declares
    // SolidPattern), so a named enumerator is carried over as the matching C# enum member.
    // Whether the parameter's type is an array (including a pointer-to-array, which is what
    // `const GLfloat value[2][2]` decays to: `const GLfloat (*)[2]`). Such a parameter has
    // expression children of its own - the bounds - and they are not a default argument, so they
    // must not be mistaken for one. (A macro-expanded declaration like QObject::tr cannot be
    // checked by its source text: the spelling range spans the expansion.)
    static bool IsArrayDeclarator(CXCursor arg)
        => clang.getTypeSpelling(clang.getCursorType(arg)).ToString().Contains("[");

    // The C++ default expression as written, for a parameter whose default cannot be a C# default
    // (a boxed value type). The code generator wraps it in the type name, so a bare enumerator
    // (Qt::white) becomes QColor(Qt::white) and a full expression (QHostAddress::Any) becomes
    // QHostAddress(QHostAddress::Any).
    static string CppDefaultExpression(string text)
    {
        text = text?.Trim();
        if (string.IsNullOrEmpty(text))
            return null;
        // The slice starts at the `=` of the assignment.
        if (text.StartsWith("=", StringComparison.Ordinal))
            text = text.Substring(1).Trim();
        return text.Length == 0 ? null : text;
    }

    static string DefaultLiteral2(string text, string type)
    {        text = text?.Trim();
        if (string.IsNullOrEmpty(text))
            return null;
        // The slice starts at the `=` of the assignment (clang reports the range from there), so
        // `= {}` is what a value-initialised default looks like.
        if (text.StartsWith("=", StringComparison.Ordinal))
            text = text.Substring(1).Trim();
        if (text.Length == 0)
            return null;
        if (text is "nullptr" or "NULL" or "0")
            // A function pointer's zero is the null delegate, not the integer 0 (a C# default
            // argument of 0 is not convertible to Action/Func).
            return type != null && (ApiTypes.IsCallback(type) || type.EndsWith("*") || type == "QString" || RootClasses.Contains(type))
                ? "null"
                : "0";
        if (text is "true" or "false")
            return text;
        // A disengaged std::optional default; the managed spelling is null for both a Nullable<T>
        // and a nullable reference.
        if (text is "std::nullopt" or "nullopt")
            return "null";
        // A value-initialised default: `{}`, `Type()` or `Type{}`. An empty pair of braces is the
        // zero of the type - a flag set with no bits for the flags and enum types Qt writes this
        // for (QUrl::AceProcessingOptions, Qt::WindowFlags), and "let the C++ default stand in"
        // for a class-typed one (QRect()).
        if (text is "{}" or "()")
            return IsFlagLike(type) ? "0" : null;
        // Qt also writes a flag set it builds: `StandardButtons(Yes | No)`, `Qt::WindowFlags(...)`.
        // Only the argument list matters.
        if (type != null)
        {
            int open = text.IndexOfAny(new[] { '(', '{' });
            char close = open >= 0 && text[open] == '(' ? ')' : '}';
            if (open > 0 && text[text.Length - 1] == close)
            {
                string head = text.Substring(0, open).Trim();
                string inner = text.Substring(open + 1, text.Length - open - 2);
                if (head == type || head == ItemOf(type))
                {
                    if (inner.Trim().Length == 0)
                        return IsFlagLike(type) ? "0" : null;
                    return DefaultLiteral2(inner, type);
                }
            }
        }
        // An enumerator, or a set of them joined with `|`. Two spellings have to work: the
        // qualified one Qt writes for a plain enum (Qt::AutoColor) and the bare one it writes for
        // a QFlags enumerator (QDir::NoFilter, spelled `NoFilter` because the parameter's type is
        // already the flag type). Both fold to the same C# member reference. Getting this wrong is
        // silent: `default` is 0, and 0 is not what Qt declared (QDir's NoFilter is -1, so a
        // zero-valued filter returns no entries at all).
        if (type != null && type.Contains("::"))
        {
            var parts = text.Split('|').Select(p => p.Trim()).ToList();
            if (parts.Count > 0 && parts.All(IsEnumeratorName) && parts.All(p => IsEnumeratorOf(type, p)))
                return string.Join(" | ", parts.Select(p =>
                    ApiTypes.Managed(type, RootClasses.ToArray()) + "." + ItemOf(p)));
        }
        var isHex = text.StartsWith("0x") || text.StartsWith("0X");
        var digits = isHex ? text.Substring(2) : text;
        try
        {
            return Convert.ToInt64(digits, isHex ? 16 : 10).ToString(CultureInfo.InvariantCulture);
        }
        catch
        {
            return null;
        }
    }

    // The model types whose zero is `0` rather than a null handle: an enum, or a QFlags typedef
    // (both are published as a managed enum). A class is the other case.
    static bool IsFlagLike(string type)
        => type != null && type.Contains("::") && !RootClasses.Contains(type);


    // The enumerator out of `Qt::AutoColor` or a bare `NoFilter` (Qt writes the bare spelling when
    // the parameter's type is already the flag type).
    static string ItemOf(string qualified)
    {
        int at = qualified.LastIndexOf("::", StringComparison.Ordinal);
        return at < 0 ? qualified : qualified.Substring(at + 2);
    }

    // Whether the default argument really names an enumerator of something the parameter's type
    // could mean. `Qt::AutoColor` and the bare `QDir::NoFilter` do; `QNativeIpcKey::DefaultTypeForOs`
    // only looks like it does - it is a static constexpr member of the class - and translating it
    // into `QNativeIpcKey.Type.DefaultTypeForOs` names a member that does not exist. The spelling
    // alone cannot tell the two apart, so the parse index decides.
    static bool IsEnumeratorOf(string type, string qualified)
    {
        string item = ItemOf(qualified);
        // `Qt::AutoColor` names the namespace its enum lives in, while `CheckIndexOption::NoOption`
        // names the enum itself (the parameter's type is the *flags* typedef around it). Both are
        // accepted as long as some enum with that name contains the enumerator.
        string head = qualified.Contains("::")
            ? qualified.Substring(0, qualified.LastIndexOf("::", StringComparison.Ordinal))
            : null;
        // A bare enumerator (`NoFilter`) is looked up in the type's own scope (QDir::Filters -> QDir::).
        string scope = head == null && type.LastIndexOf("::", StringComparison.Ordinal) is int at && at >= 0
            ? type.Substring(0, at + 2)
            : null;
        foreach (var kv in CurrentIndex.Enums)
        {
            if (head != null)
            {
                if (kv.Key != head
                    && !kv.Key.StartsWith(head + "::", StringComparison.Ordinal)
                    && !kv.Key.EndsWith("::" + head, StringComparison.Ordinal))
                    continue;
            }
            else if (kv.Key != type && (scope == null || !kv.Key.StartsWith(scope, StringComparison.Ordinal)))
            {
                continue;
            }
            if (Children(kv.Value).Any(c => clang.getCursorKind(c) == CXCursorKind.CXCursor_EnumConstantDecl
                                            && clang.getCursorSpelling(c).ToString() == item))
                return true;
        }
        return false;
    }

    // `NoFilter`, `Qt::AutoColor`: a single qualified name with no operators of any kind. Anything
    // that mentions a function call, a template or arithmetic stays out.
    static bool IsEnumeratorName(string text)
    {
        bool expectLetter = true;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (expectLetter)
            {
                if (!char.IsLetter(c) && c != '_')
                    return false;
                expectLetter = false;
            }
            else if (c == ':')
            {
                // Only ever as the "::" separator.
                if (i + 1 >= text.Length || text[i + 1] != ':')
                    return false;
                i++;
                expectLetter = true;
            }
            else if (!char.IsLetterOrDigit(c) && c != '_')
                return false;
        }
        return !expectLetter;
    }

    // Every public enum declared by this extension module: the enums nested in its root classes
    // and the namespace-level enums in its own headers. A dependent module may name any of them
    // in its signatures, so the owner has to publish all of them, not only those its own methods
    // mention.
    static void CollectDeclaredEnums(ClangIndex index, Dictionary<string, EnumEntry> enums)
    {
        if (CurrentModule == null)
            return;

        foreach (var root in ActiveRoots)
        {
            if (!TryGetClass(index, root.Class, out var record))
                continue;
            foreach (var child in Children(record))
            {
                if (clang.getCursorKind(child) != CXCursorKind.CXCursor_EnumDecl)
                    continue;
                if (Access(child) != CX_CXXAccessSpecifier.CX_CXXPublic)
                    continue;
                Add(child);
            }
        }

        foreach (var cursor in index.Enums.Values.Distinct())
        {
            if (ModuleOfDeclaration(cursor) != CurrentModule)
                continue;
            if (clang.getCursorKind(clang.getCursorSemanticParent(cursor)) != CXCursorKind.CXCursor_Namespace)
                continue;
            Add(cursor);
        }

        void Add(CXCursor cursor)
        {
            var spelling = clang.getCursorSpelling(cursor).ToString();
            // Anonymous enums (`enum { Type = 14 }`) have no identifier; clang spells them
            // "(unnamed enum at <file>:<line>:<col>)", which is not a C# type name.
            if (spelling.Length == 0
                || spelling.StartsWith("(unnamed", StringComparison.Ordinal)
                || spelling.StartsWith("(anonymous", StringComparison.Ordinal))
                return;
            var name = EnumTypeName(cursor);
            if (enums.ContainsKey(name))
                return;
            enums[name] = new EnumEntry
            {
                Name = spelling,
                Qualified = name,
                CppQualified = FullQualifiedName(cursor),
                Module = CurrentModule.Name,
                Items = EnumItems(cursor),
                Flags = false,
            };
        }
    }

    // Any enum that reaches an accepted signature is part of the model; enums are open (plain
    // integers with no further reachability), but their scope has to be somewhere managed code
    // can put them.
    static void CollectEnums2(CXType returnType, List<ParamFact> parameters, ClangIndex index,
                              Dictionary<string, EnumEntry> enums)
    {
        Visit(returnType);
        foreach (var p in parameters)
            Visit(p.ClangType);

        void Visit(CXType type)
        {
            // An enum inside a callback's signature (QtMsgType in qInstallMessageHandler) is only
            // reachable through the function prototype; the pointer-level spelling says nothing
            // about it.
            if (IsFunctionPointer(type))
            {
                var prototype = Unwrap(type).CanonicalType.PointeeType.CanonicalType;
                if (prototype.kind == CXTypeKind.CXType_FunctionProto)
                {
                    Visit(prototype.ResultType);
                    for (uint i = 0; i < (uint)prototype.NumArgTypes; i++)
                        Visit(prototype.GetArgType(i));
                }
                return;
            }
            var flags = FlagsName(type);
            if (flags != null)
            {
                var underlying = FlagsEnumName(type);
                if (underlying != null &&
                    (index.Enums.TryGetValue(underlying, out var enumCursor) ||
                     index.FullEnums.TryGetValue(underlying, out enumCursor)))
                    enums[flags] = new EnumEntry
                    {
                        Name = flags.Substring(flags.LastIndexOf("::", StringComparison.Ordinal) + 2),
                        Qualified = flags,
                        CppQualified = FullQualifiedName(type.Declaration),
                        Module = ModuleOfDeclaration(type.Declaration)?.Name,
                        Items = EnumItems(enumCursor),
                        Flags = true,
                    };
                return;
            }
            var declaration = type.CanonicalType.Declaration;
            if (clang.getCursorKind(declaration) != CXCursorKind.CXCursor_EnumDecl)
                return;
            var spelling = clang.getCursorSpelling(declaration).ToString();
            if (spelling.Length == 0
                || spelling.StartsWith("(unnamed", StringComparison.Ordinal)
                || spelling.StartsWith("(anonymous", StringComparison.Ordinal))
                return;
            var name = EnumTypeName(declaration);
            enums[name] = new EnumEntry
            {
                Name = spelling,
                Qualified = name,
                CppQualified = FullQualifiedName(declaration),
                Module = ModuleOfDeclaration(declaration)?.Name,
                Items = EnumItems(declaration),
                Flags = false,
            };
        }
    }

    // Enums an application needs but no bound *signature* mentions. QKeyEvent::key() returns a
    // plain int, so Qt::Key - the table every key handler compares against - would otherwise be
    // missing from the model entirely, and the keyboard modifiers only reach it through the
    // QFlags spelling (Qt::KeyboardModifiers, which carries the same items). Both are published
    // as enums of their own so managed code can name the values.
    static readonly string[] ExtraEnums =
    {
        "Qt::Key", "Qt::KeyboardModifier", "QTextFormat::FormatType",
        // Item roles are plain ints in every signature (QAbstractItemModel::data), so the table
        // every model implementation switches on would otherwise be missing.
        "Qt::ItemDataRole",
    };

    static void CollectExtraEnums(ClangIndex index, Dictionary<string, EnumEntry> enums)
    {
        foreach (var qualified in ExtraEnums)
        {
            if (!index.Enums.TryGetValue(qualified, out var cursor))
                continue;
            enums[qualified] = new EnumEntry
            {
                Name = qualified.Substring(qualified.LastIndexOf("::", StringComparison.Ordinal) + 2),
                Qualified = qualified,
                CppQualified = FullQualifiedName(cursor),
                Module = ModuleOfDeclaration(cursor)?.Name,
                Items = EnumItems(cursor),
                Flags = false,
            };
        }
    }

    static List<(string Name, long Value)> EnumItems(CXCursor enumCursor)
    {
        var items = new List<(string, long)>();
        foreach (var child in Children(enumCursor))
        {
            if (clang.getCursorKind(child) != CXCursorKind.CXCursor_EnumConstantDecl)
                continue;
            items.Add((clang.getCursorSpelling(child).ToString(), clang.getEnumConstantDeclValue(child)));
        }
        return items;
    }

    // ------------------------------------------------------------------ rendering
    static void WriteConstructors2(StringBuilder sb, List<FnFact> ctors)
    {
        sb.Append("      \"constructors\": [\n");
        for (int i = 0; i < ctors.Count; i++)
        {
            sb.Append("        { \"parameters\": [");
            sb.Append(string.Join(", ", ctors[i].Visible.Select(p => ParamJson2(p))));
            sb.Append("] }");
            sb.Append(i + 1 < ctors.Count ? ",\n" : "\n");
        }
        sb.Append("      ],\n");
    }

    static void WriteFunctions2(StringBuilder sb, string key, List<FnFact> methods, string className)
    {
        sb.Append($"      \"{key}\": [\n");
        for (int i = 0; i < methods.Count; i++)
        {
            var m = methods[i];
            sb.Append("        { \"name\": ").Append(Json(m.Name));
            var ownedReturn = OwnedReturnOf(className, m);
            var methodFlags = MethodFlags.None;
            if (m.IsStatic)
                methodFlags |= MethodFlags.Static;
            if (m.IsProtected)
                methodFlags |= MethodFlags.Protected;
            if (m.IsConst)
                methodFlags |= MethodFlags.Const;
            if (m.ReturnFromIterator)
                methodFlags |= MethodFlags.Iterator;
            // A conditional return keeps the flag off: `ownedWhenNull` already says the return is
            // ours, and only under that predicate. The two spellings must not disagree.
            if (ownedReturn.Owned && ownedReturn.WhenNull == null)
                methodFlags |= MethodFlags.OwnedReturn;
            if (m.IsSlot)
                methodFlags |= MethodFlags.Slot;
            if (m.IsInvokable)
                methodFlags |= MethodFlags.Invokable;
            if (methodFlags != MethodFlags.None)
                sb.Append(", \"flags\": [")
                  .Append(string.Join(", ", MethodFlagNames(methodFlags).Select(Json)))
                  .Append("]");
            if (ownedReturn.WhenNull != null)
                sb.Append(", \"ownedWhenNull\": ").Append(Json(ownedReturn.WhenNull));
            sb.Append(", \"returnType\": ").Append(Json(m.ReturnType));
            sb.Append(", \"parameters\": [");
            sb.Append(string.Join(", ", m.Visible.Select(p => ParamJson2(p))));
            sb.Append("] }");
            sb.Append(i + 1 < methods.Count ? ",\n" : "\n");
        }
        sb.Append("      ],\n");
    }

    static void WriteVirtuals2(StringBuilder sb, List<FnFact> virtuals)
    {
        sb.Append("      \"virtuals\": [\n");
        for (int i = 0; i < virtuals.Count; i++)
        {
            var v = virtuals[i];
            sb.Append("        { \"name\": ").Append(Json(v.Name));
            // One flag list, not four independent booleans: the traits are read together by the
            // code generator (and grow here without another field).
            var flags = VirtualFlags.None;
            if (v.IsPure)
                flags |= VirtualFlags.Pure;         // mandatory, no base implementation to chain to
            if (v.IsConst)
                flags |= VirtualFlags.Const;        // the native override must repeat `const`
            if (v.Private)
                flags |= VirtualFlags.NoBase;       // private: no hook, no base call
            if (IsFinalVirtual(v.Cursor))
                flags |= VirtualFlags.Final;        // callable, not overridable (C3248)
            if (flags != VirtualFlags.None)
                sb.Append(", \"flags\": [")
                  .Append(string.Join(", ", FlagNames(flags).Select(Json)))
                  .Append("]");
            sb.Append(", \"returnType\": ").Append(Json(v.ReturnType));
            // The native override has to repeat the return type exactly (a const pointer, a
            // typedef such as qreal, a nested enum), and the model type is the normalized managed
            // one. The spelling clang printed is what the override is emitted with.
            sb.Append(", \"returnCpp\": ").Append(Json(Spelling(v.ReturnClangType)));
            sb.Append(", \"parameters\": [");
            sb.Append(string.Join(", ", v.Visible.Select(p => ParamJson2(p, withCpp: true))));
            sb.Append("] }");
            sb.Append(i + 1 < virtuals.Count ? ",\n" : "\n");
        }
        sb.Append("      ],\n");
    }

    // The properties a class publishes: the Qt name, the model type (the getter's return type)
    // and the accessors the generated C# property calls.
    static void WriteProperties2(StringBuilder sb, List<(Program.PropertyInfo Property, FnFact Getter, FnFact Setter)> properties)
    {
        if (properties.Count == 0)
            return;
        sb.Append("      \"properties\": [\n");
        for (int i = 0; i < properties.Count; i++)
        {
            var (property, getter, setter) = properties[i];
            sb.Append($"        {{ \"name\": {Json(property.Name)}, \"type\": {Json(getter.ReturnType)}, \"getter\": {Json(getter.Name)}");
            if (setter != null)
                sb.Append($", \"setter\": {Json(setter.Name)}");
            sb.Append(" }");
            sb.Append(i + 1 < properties.Count ? ",\n" : "\n");
        }
        sb.Append("      ],\n");
    }

    static IEnumerable<string> ClassFlagNames(ClassFlags flags)
    {
        if ((flags & ClassFlags.Abstract) != 0)
            yield return "abstract";
        if ((flags & ClassFlags.Subclassable) != 0)
            yield return "subclassable";
        if ((flags & ClassFlags.SubclassCtor) != 0)
            yield return "subclassCtor";
        if ((flags & ClassFlags.Owned) != 0)
            yield return "owned";
        if ((flags & ClassFlags.NonCopyable) != 0)
            yield return "nonCopyable";
        if ((flags & ClassFlags.ToVariant) != 0)
            yield return "toVariant";
    }

    static IEnumerable<string> MethodFlagNames(MethodFlags flags)
    {
        if ((flags & MethodFlags.Static) != 0)
            yield return "static";
        if ((flags & MethodFlags.Protected) != 0)
            yield return "protected";
        if ((flags & MethodFlags.Const) != 0)
            yield return "const";
        if ((flags & MethodFlags.Iterator) != 0)
            yield return "iterator";
        if ((flags & MethodFlags.OwnedReturn) != 0)
            yield return "ownedReturn";
        if ((flags & MethodFlags.Slot) != 0)
            yield return "slot";
        if ((flags & MethodFlags.Invokable) != 0)
            yield return "invokable";
    }

    static IEnumerable<string> ParamFlagNames(ParamFlags flags)
    {
        if ((flags & ParamFlags.Buffer) != 0)
            yield return "buffer";
        if ((flags & ParamFlags.Optional) != 0)
            yield return "optional";
    }

    static IEnumerable<string> FlagNames(VirtualFlags flags)
    {
        if ((flags & VirtualFlags.Pure) != 0)
            yield return "pure";
        if ((flags & VirtualFlags.Const) != 0)
            yield return "const";
        if ((flags & VirtualFlags.NoBase) != 0)
            yield return "noBase";
        if ((flags & VirtualFlags.Final) != 0)
            yield return "final";
    }

    static string ParamJson2(ParamFact p, bool withCpp = false)
    {
        var sb = new StringBuilder();
        sb.Append("{ \"name\": ").Append(Json(p.Name));
        sb.Append(", \"type\": ").Append(Json(p.Type));
        // A virtual override has to repeat Qt's declaration exactly, so its parameters carry the
        // spelling clang printed. A duration needs it too: which unit it is decides the C++
        // conversion (std::chrono::duration_cast<std::chrono::milliseconds>). A function type
        // needs it so the native glue can cast the ABI void* back to exactly the pointer Qt
        // declared (QEasingCurve::EasingFunction, QtMessageHandler, QFunctionPointer).
        if ((withCpp || p.Type == "TimeSpan" || p.Type == "QFunctionPointer"
             || (p.Type != null && ApiTypes.IsCallback(p.Type)))
            && p.CppType != null)
            sb.Append(", \"cpp\": ").Append(Json(p.CppType));
        // How the parameter crosses is one mode; the traits are one flag list.
        if (p.Mode == ParamMode.Out)
            sb.Append(", \"mode\": \"out\"");
        else if (p.Mode == ParamMode.Ref)
            sb.Append(", \"mode\": \"ref\"");
        var paramFlags = ParamFlags.None;
        if (p.Buffer)
            paramFlags |= ParamFlags.Buffer;
        if (p.Optional)
            paramFlags |= ParamFlags.Optional;
        if (paramFlags != ParamFlags.None)
            sb.Append(", \"flags\": [")
              .Append(string.Join(", ", ParamFlagNames(paramFlags).Select(Json)))
              .Append("]");
        if (p.Optional)
        {
            if (p.Default != null)
                sb.Append(", \"default\": ").Append(Json(p.Default));
            else if (p.DefaultCpp != null)
                sb.Append(", \"defaultCpp\": ").Append(Json(p.DefaultCpp));
        }
        sb.Append(" }");
        return sb.ToString();
    }

    // What is *not* in the model and why: growing the model is a matter of widening the type
    // vocabulary, so the interesting number is which type blocks the most declarations.
    static readonly Dictionary<string, int> Skipped2 = new(StringComparer.Ordinal);

    static void ReportCoverage2()
    {
        foreach (var kv in Skipped2.OrderByDescending(k => k.Value).ThenBy(k => k.Key, StringComparer.Ordinal).Take(20))
            Console.WriteLine($"[model2]   blocked by {kv.Key} x{kv.Value}");
    }
}
