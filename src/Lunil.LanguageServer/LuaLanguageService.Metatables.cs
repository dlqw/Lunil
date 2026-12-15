using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Lunil.Analysis;
using Lunil.Core;
using Lunil.Core.Text;
using Lunil.Semantics.Binding;
using Lunil.Syntax.Lexing;
using Lunil.Syntax.Parsing;

namespace Lunil.LanguageServer;

internal sealed partial class LuaLanguageService
{
    private static IEnumerable<string> MetamethodNames(LanguageDocumentAnalysis analysis)
    {
        var grammar = LuaGrammarFeatureTable.Get(analysis.Compilation.LanguageVersion);
        var features = LuaVersionFeatureTable.Get(analysis.Compilation.LanguageVersion);
        foreach (var name in new[] { "__index", "__newindex", "__call", "__tostring", "__metatable",
            "__mode", "__gc", "__add", "__sub", "__mul", "__div", "__mod", "__pow", "__unm",
            "__concat", "__eq", "__lt", "__le" })
        {
            yield return name;
        }

        if (features.HasRawLength)
        {
            yield return "__len";
            yield return "__pairs";
            if (!grammar.SupportsBitwiseOperators) yield return "__ipairs";
        }

        if (features.HasToBeClosedProtocol) yield return "__close";
        if (grammar.SupportsFloorDivision) yield return "__idiv";
        if (grammar.SupportsBitwiseOperators)
        {
            yield return "__name";
            yield return "__band";
            yield return "__bor";
            yield return "__bxor";
            yield return "__bnot";
            yield return "__shl";
            yield return "__shr";
        }
    }

    private sealed record MetaSlot(string Name, Uri Uri, TextSpan Span, LspRange Range, MetaValue Value);
    private sealed record MetaHit(TextSpan Span, MetaSlot Slot, string? Via, bool Declaration = false);

    private sealed class MetaValue
    {
        internal Dictionary<string, MetaSlot> Fields { get; } = new(StringComparer.Ordinal);
        internal MetaValue? Meta { get; set; }
        internal MetaValue? Returns { get; set; }
        internal LuaType? Type { get; init; }
        internal bool Function { get; init; }
        internal string? Builtin { get; init; }
        internal MetaSlot? Raw(string name) => Fields.GetValueOrDefault(name);
        internal MetaSlot? Hook(string name) => Meta?.Raw(name);

        internal IEnumerable<MetaSlot> VisibleFields()
        {
            var visited = new HashSet<MetaValue>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (var table = this; table is not null && visited.Add(table);)
            {
                foreach (var slot in table.Fields.Values)
                {
                    if (seen.Add(slot.Name)) yield return slot;
                }

                var index = table.Hook("__index")?.Value;
                table = index is { Function: false } ? index : null;
            }
        }
    }

    /// <summary>
    /// Resolves statically known table identities in source order. This pass uses
    /// binder symbol ids for locals, including captures. It never calls user code.
    /// </summary>
    private sealed class MetatableBindings
    {
        private readonly LanguageDocumentAnalysis _analysis;
        private readonly Dictionary<int, MetaValue> _locals = [];
        private readonly Dictionary<string, MetaValue> _globals = new(StringComparer.Ordinal);
        private readonly Dictionary<int, MetaValue> _valuesByEnd = [];
        private readonly Dictionary<TextSpan, LuaType> _types = [];
        private readonly ServiceCaches _cache;
        private readonly Dictionary<string, MetaValue> _imports;
        private readonly CancellationToken _cancellation;
        private readonly LuaGrammarFeatures _features;
        private bool TableLength => LuaVersionFeatureTable.Get(_analysis.Compilation.LanguageVersion).HasRawLength;
        private readonly List<MetaHit> _hits = [];
        private readonly HashSet<MetaValue> _delegates = [];
        private MetaValue? _self;
        private MetaValue? _returnValue;
        private int _depth;

        public MetatableBindings(LanguageDocumentAnalysis analysis, Dictionary<string, MetaValue> imports,
            CancellationToken cancellationToken)
        {
            _analysis = analysis;
            _cache = ServiceCaches.Get(analysis);
            _imports = imports;
            _cancellation = cancellationToken;
            _features = LuaGrammarFeatureTable.Get(analysis.Compilation.LanguageVersion);
            foreach (var item in analysis.Compilation.Analysis.Expressions)
            {
                _types.TryAdd(item.Span, item.Type);
            }

            var functionTypes = analysis.Compilation.Analysis.Functions.ToDictionary(static item => item.FunctionId);
            foreach (var function in analysis.Compilation.SemanticModel.Functions)
            {
                if (function.Id != 0 && functionTypes.TryGetValue(function.Id, out var info))
                {
                    _types[function.Span] = info.Type;
                }
            }

            Visit(analysis.Compilation.Syntax.Root);
        }

        internal MetaValue? Export => _returnValue;
        internal bool IsDelegated(MetaSlot slot) =>
            _delegates.Any(table => ReferenceEquals(table.Raw(slot.Name), slot));
        internal IReadOnlyList<MetaHit> Hits => _hits;
        internal MetaValue? Receiver(int end) => _valuesByEnd.GetValueOrDefault(end);
        internal MetaHit? At(int offset) => _hits.FirstOrDefault(hit =>
            offset >= hit.Span.Start && offset < hit.Span.End);

        private string Text(TextSpan span) => Slice(_analysis.Document, span);
        private MetaValue Unknown(LuaSyntaxNode node) => new() { Type = _types.GetValueOrDefault(node.Span) };

        private MetaValue? Name(LuaSyntaxToken token)
        {
            var reference = _cache.ReferenceAt(token.Span.Start, startsHere: true);
            if (reference is null || reference.ResolutionKind == LuaNameResolutionKind.Global)
            {
                var name = Text(token.Span);
                if (_globals.TryGetValue(name, out var assigned)) return assigned;
                return name is "setmetatable" or "getmetatable" or "rawget" or "rawset" or
                    "tostring" or "pairs" or "ipairs" or "require"
                    ? new MetaValue { Builtin = name, Function = true } : null;
            }

            return _locals.GetValueOrDefault(reference.Symbol.Id) ?? (reference.Name == "self" ? _self : null);
        }

        private void Assign(LuaSyntaxToken token, MetaValue? value, bool declaration)
        {
            var symbol = declaration ? _cache.Declarations[token.Span.Start].FirstOrDefault() :
                _cache.ReferenceAt(token.Span.Start, startsHere: true)?.Symbol;
            if (symbol is not null && symbol.Kind is not (LuaSymbolKind.Environment or LuaSymbolKind.Global))
            {
                if (value is null) _locals.Remove(symbol.Id);
                else _locals[symbol.Id] = value;
            }
            else if (!declaration)
            {
                if (value is null) _globals.Remove(Text(token.Span));
                else _globals[Text(token.Span)] = value;
            }
        }

        private void Define(MetaValue table, string name, TextSpan span, MetaValue? value)
        {
            if (name.Length == 0) return;
            if (value is null)
            {
                table.Fields.Remove(name);
                return;
            }

            var slot = new MetaSlot(name, _analysis.Document.Uri, span, _analysis.Document.ToRange(span), value);
            table.Fields[name] = slot;
            if (name is "__index" or "__newindex" && !value.Function) _delegates.Add(value);
            _hits.Add(new MetaHit(span, slot, null, Declaration: true));
        }

        private MetaValue? Member(MetaValue? table, string? name, TextSpan span, bool write = false,
            MetaValue? assigned = null)
        {
            var first = table;
            var hook = write ? "__newindex" : "__index";
            var visited = new HashSet<MetaValue>();
            while (table is not null && visited.Add(table))
            {
                if (name is not null && table.Raw(name) is { } slot)
                {
                    if (write)
                    {
                        Define(table, name, span, assigned);
                    }
                    else
                    {
                        _hits.Add(new MetaHit(span, slot, first == table ? table.Meta is null ? null : "raw" : hook));
                    }

                    return slot.Value;
                }

                if (table.Hook(hook) is not { } handler)
                {
                    if (write && name is not null) Define(table, name, span, assigned);
                    return null;
                }

                if (write && !handler.Value.Function)
                {
                    var forwarded = name is not null ? handler.Value.Raw(name) : null;
                    _hits.Add(new MetaHit(span, forwarded ?? handler, hook));
                }

                if (handler.Value.Function)
                {
                    _hits.Add(new MetaHit(span, handler, hook));
                    return handler.Value.Returns;
                }

                table = handler.Value;
            }

            return null;
        }

        private MetaValue? Visit(LuaSyntaxNode? node)
        {
            if (node is null || _depth >= 256) return null;
            _cancellation.ThrowIfCancellationRequested();
            _depth++;
            var result = Evaluate(node);
            _depth--;
            if (result is not null) _valuesByEnd[node.Span.End] = result;
            return result;
        }

        private MetaValue? Evaluate(LuaSyntaxNode node)
        {
            switch (node.Kind)
            {
                case LuaSyntaxKind.IdentifierExpression:
                    return node.ChildTokens().FirstOrDefault() is { } id ? Name(id) : null;
                case LuaSyntaxKind.ParenthesizedExpression:
                    return Visit(node.ChildNodes().FirstOrDefault());
                case LuaSyntaxKind.NilLiteralExpression:
                    return null;
                case LuaSyntaxKind.FunctionExpression:
                    return Function(node, null);
                case LuaSyntaxKind.FunctionDeclarationStatement:
                case LuaSyntaxKind.LocalFunctionDeclarationStatement:
                    DeclareFunction(node);
                    return null;
                case LuaSyntaxKind.TableConstructorExpression:
                    return Constructor(node);
                case LuaSyntaxKind.LocalDeclarationStatement:
                case LuaSyntaxKind.AssignmentStatement:
                    Assignment(node);
                    return null;
                case LuaSyntaxKind.MemberAccessExpression:
                case LuaSyntaxKind.IndexExpression:
                    return Access(node);
                case LuaSyntaxKind.ReturnStatement:
                    // Lua imports the first result, but all expressions can invoke handlers.
                    var expressions = node.ChildNodes().FirstOrDefault()?.ChildNodes();
                    if (expressions is not null)
                    {
                        var first = true;
                        foreach (var expression in expressions)
                        {
                            var result = Visit(expression);
                            if (first) _returnValue = result;
                            first = false;
                        }
                    }
                    return null;
                case LuaSyntaxKind.CallExpression:
                case LuaSyntaxKind.MethodCallExpression:
                    return Call(node);
                case LuaSyntaxKind.BinaryExpression:
                case LuaSyntaxKind.UnaryExpression:
                    return Operator(node);
                default:
                    foreach (var child in node.ChildNodes()) Visit(child);
                    return node.Kind is LuaSyntaxKind.NumericLiteralExpression or LuaSyntaxKind.StringLiteralExpression or
                        LuaSyntaxKind.TrueLiteralExpression or LuaSyntaxKind.FalseLiteralExpression ? Unknown(node) : null;
            }
        }

        private void Assignment(LuaSyntaxNode statement)
        {
            var values = statement.ChildNodes().FirstOrDefault(static n => n.Kind == LuaSyntaxKind.ExpressionList)?
                .ChildNodes().Select(Visit).ToArray() ?? [];
            var local = statement.Kind == LuaSyntaxKind.LocalDeclarationStatement;
            var variables = local ? statement.ChildNodes().Where(static n => n.Kind == LuaSyntaxKind.AttributedName) :
                statement.ChildNodes().First().ChildNodes();
            var index = 0;
            foreach (var variable in variables)
            {
                var value = index < values.Length ? values[index] : null;
                index++;
                if (variable.Kind is LuaSyntaxKind.MemberAccessExpression or LuaSyntaxKind.IndexExpression)
                {
                    Access(variable, true, value);
                }
                else if (variable.ChildTokens().FirstOrDefault(static t => t.Kind == LuaTokenKind.Identifier) is { } token)
                {
                    Assign(token, value, local);
                    if (LuaVersionFeatureTable.Get(_analysis.Compilation.LanguageVersion).HasToBeClosedProtocol &&
                        value?.Hook("__close") is { } close)
                    {
                        foreach (var attr in variable.DescendantTokens().Where(t =>
                            t.Span.Start > token.Span.Start && Text(t.Span) == "close"))
                        {
                            _hits.Add(new MetaHit(attr.Span, close, "__close"));
                        }
                    }
                }
            }
        }

        private MetaValue? Access(LuaSyntaxNode node, bool write = false, MetaValue? assigned = null)
        {
            var receiver = Visit(node.ChildNodes().FirstOrDefault());
            if (node.Kind == LuaSyntaxKind.IndexExpression)
            {
                var key = node.ChildNodes().Skip(1).FirstOrDefault();
                if (key is null) return null;
                Visit(key);
                return Member(receiver, key.TryGetConstantString(out var name) ? name : null, key.Span, write, assigned);
            }

            var token = node.ChildTokens().LastOrDefault(static t => t.Kind == LuaTokenKind.Identifier && !t.IsMissing);
            return token is null ? null : Member(receiver, Text(token.Span), token.Span, write, assigned);
        }

        private MetaValue Constructor(LuaSyntaxNode node)
        {
            var table = Unknown(node);
            foreach (var field in node.ChildNodes())
            {
                var key = field.ChildTokens().FirstOrDefault(static t => t.Kind == LuaTokenKind.Identifier);
                var parts = field.ChildNodes().ToArray();
                if (parts.Length == 0) continue;
                var value = Visit(parts[^1]);
                if (key is not null) Define(table, Text(key.Span), key.Span, value);
                else if (parts.Length > 1 && parts[0].TryGetConstantString(out var name))
                {
                    Define(table, name, parts[0].Span, value);
                }
            }

            return table;
        }

        private void DeclareFunction(LuaSyntaxNode node)
        {
            var name = node.ChildNodes().FirstOrDefault(static n => n.Kind == LuaSyntaxKind.FunctionName);
            var names = (name ?? node).ChildTokens().Where(static t => t.Kind == LuaTokenKind.Identifier).ToArray();
            if (names.Length == 0) return;
            if (names.Length == 1)
            {
                Assign(names[0], Function(node, null), node.Kind == LuaSyntaxKind.LocalFunctionDeclarationStatement);
                return;
            }

            var receiver = Name(names[0]);
            for (var i = 1; i < names.Length - 1; i++) receiver = receiver?.Raw(Text(names[i].Span))?.Value;
            var method = name!.ChildTokens().Any(static t => t.Kind == LuaTokenKind.Colon);
            var value = Function(node, method ? receiver : null);
            if (receiver is not null) Define(receiver, Text(names[^1].Span), names[^1].Span, value);
        }

        private MetaValue Function(LuaSyntaxNode node, MetaValue? receiver)
        {
            var body = node.ChildNodes().FirstOrDefault(static n => n.Kind == LuaSyntaxKind.FunctionBody);
            var saved = (_self, _returnValue);
            _self = receiver;
            _returnValue = null;
            Visit(body);
            var result = _returnValue;
            (_self, _returnValue) = saved;
            var type = _types.GetValueOrDefault(node.Span) as LuaFunctionType;
            type ??= body is not null ? _types.GetValueOrDefault(body.Span) as LuaFunctionType : null;
            if (type is null && body is not null)
            {
                var parameters = body.ChildNodes().FirstOrDefault(static n => n.Kind == LuaSyntaxKind.ParameterList);
                type = new LuaFunctionType([.. (parameters?.ChildTokens() ?? [])
                    .Where(static t => t.Kind is LuaTokenKind.Identifier or LuaTokenKind.VarArg)
                    .Select(t => new LuaFunctionParameter(Text(t.Span), LuaTypes.Any, IsVararg: t.Kind == LuaTokenKind.VarArg))],
                    new LuaTypePack([result?.Type ?? LuaTypes.Any]), []);
            }

            return new MetaValue { Function = true, Returns = result, Type = type };
        }

        private MetaValue? Call(LuaSyntaxNode node)
        {
            if (!node.TryGetCallExpression(out var call) || call.Callee is null) return null;
            var callee = call.IsMethodCall ? Access(node) : Visit(call.Callee.Node);
            var args = call.Arguments.Select(arg => Visit(arg.Node)).ToArray();
            var first = args.FirstOrDefault();
            var builtin = callee?.Builtin;
            switch (builtin)
            {
                case "require" when call.Arguments.Length == 1 && call.Arguments[0].TryGetConstantString(out var module):
                    return _imports.GetValueOrDefault(module);
                case "setmetatable" when args.Length >= 2 && first is not null:
                    first.Meta = args[1];
                    return first;
                case "getmetatable":
                    if (first?.Hook("__metatable") is { } protection)
                    {
                        _hits.Add(new MetaHit(call.Callee.Span, protection, "__metatable"));
                        return protection.Value;
                    }

                    return first?.Meta;
                case "rawget":
                case "rawset":
                    if (first is not null && args.Length >= 2 && call.Arguments[1].TryGetConstantString(out var key))
                    {
                        var span = call.Arguments[1].Span;
                        if (builtin == "rawset" && args.Length >= 3)
                        {
                            Define(first, key, span, args[2]);
                            return first;
                        }

                        if (first.Raw(key) is { } raw)
                        {
                            _hits.Add(new MetaHit(span, raw, "rawget"));
                            return raw.Value;
                        }
                    }

                    return null;
                case "tostring":
                case "pairs" when TableLength:
                case "ipairs" when TableLength && !_features.SupportsBitwiseOperators:
                    if (first?.Hook("__" + builtin) is { } handler)
                    {
                        _hits.Add(new MetaHit(call.Callee.Span, handler, handler.Name));
                        return handler.Value.Returns;
                    }

                    break;
            }

            if (callee?.Hook("__call") is { } invoke)
            {
                var open = node.ChildNodes().FirstOrDefault(static n => n.Kind == LuaSyntaxKind.ArgumentList)?.Span.Start ?? node.Span.End;
                _hits.Add(new MetaHit(new TextSpan(open, 1), invoke, "__call"));
                if (call.Callee.Kind == LuaSyntaxKind.IdentifierExpression)
                {
                    _hits.Add(new MetaHit(call.Callee.Span, invoke, "__call"));
                }

                return invoke.Value.Returns;
            }

            return callee?.Returns;
        }

        private MetaValue? Operator(LuaSyntaxNode node)
        {
            var operands = node.ChildNodes().Select(Visit).ToArray();
            var op = node.ChildTokens().FirstOrDefault();
            if (op is null || operands.Length == 0) return null;
            var left = operands[0];
            var right = operands.Length == 2 ? operands[1] : null;
            if (op.Kind is LuaTokenKind.GreaterThan or LuaTokenKind.GreaterThanOrEqual) (left, right) = (right, left);
            var name = op.Kind switch
            {
                LuaTokenKind.Plus => "__add",
                LuaTokenKind.Minus => operands.Length == 1 ? "__unm" : "__sub",
                LuaTokenKind.Star => "__mul",
                LuaTokenKind.Slash => "__div",
                LuaTokenKind.FloorDivide when _features.SupportsFloorDivision => "__idiv",
                LuaTokenKind.Percent => "__mod",
                LuaTokenKind.Caret => "__pow",
                LuaTokenKind.Length when TableLength => "__len",
                LuaTokenKind.Ampersand when _features.SupportsBitwiseOperators => "__band",
                LuaTokenKind.Pipe when _features.SupportsBitwiseOperators => "__bor",
                LuaTokenKind.Tilde when _features.SupportsBitwiseOperators => operands.Length == 1 ? "__bnot" : "__bxor",
                LuaTokenKind.ShiftLeft when _features.SupportsBitwiseOperators => "__shl",
                LuaTokenKind.ShiftRight when _features.SupportsBitwiseOperators => "__shr",
                LuaTokenKind.Concatenate => "__concat",
                LuaTokenKind.Equal or LuaTokenKind.NotEqual => "__eq",
                LuaTokenKind.LessThan or LuaTokenKind.GreaterThan => "__lt",
                LuaTokenKind.LessThanOrEqual or LuaTokenKind.GreaterThanOrEqual => "__le",
                _ => null,
            };
            if (name is null || name == "__eq" && (ReferenceEquals(left, right) ||
                node.ChildNodes().Any(static n => n.Kind is LuaSyntaxKind.NumericLiteralExpression or
                    LuaSyntaxKind.StringLiteralExpression or LuaSyntaxKind.NilLiteralExpression or
                    LuaSyntaxKind.TrueLiteralExpression or LuaSyntaxKind.FalseLiteralExpression))) return Unknown(node);
            var slot = left?.Hook(name) ?? right?.Hook(name);
            if (name == "__le" && !_features.SupportsLocalAttributes) slot ??= right?.Hook("__lt") ?? left?.Hook("__lt");
            if (slot is null) return Unknown(node);
            _hits.Add(new MetaHit(op.Span, slot, slot.Name));
            return slot.Value.Returns;
        }
    }

    private sealed class MetaCache
    {
        public int Revision { get; set; } = -1;
        public MetatableBindings? Result { get; set; }
    }

    private readonly ConditionalWeakTable<LanguageDocumentAnalysis, MetaCache> _metaCache = new();

    private async ValueTask<MetatableBindings?> MetatablesAsync(LanguageDocumentAnalysis analysis,
        CancellationToken cancellationToken)
    {
        var revision = workspace.DocumentRevision;
        var cache = _metaCache.GetOrCreateValue(analysis);
        lock (cache)
        {
            if (cache.Revision == revision) return cache.Result;
        }

        var visited = new Dictionary<string, MetaValue?>(StringComparer.Ordinal);
        var dependencies = workspace.GetSnapshot()?.Graph.Nodes ?? [];
        var reachesMetatable = new Dictionary<string, bool>(StringComparer.Ordinal);
        var result = await BuildAsync(analysis, 0, false).ConfigureAwait(false);
        lock (cache)
        {
            if (workspace.DocumentRevision == revision)
            {
                cache.Revision = revision;
                cache.Result = result;
            }
        }

        return result;

        // A forwarding module may contain only a require and a return. Follow
        // the compact dependency graph before requesting any additional ASTs.
        bool HasMetatableDependency(string module, int depth)
        {
            if (depth >= 32 || dependencies.IsEmpty) return false;
            if (reachesMetatable.TryGetValue(module, out var known)) return known;
            cancellationToken.ThrowIfCancellationRequested();
            reachesMetatable[module] = false;
            var i = ModuleStart(dependencies, module, static item => item.Identity.Name);
            if (i >= dependencies.Length || dependencies[i].Identity.Name != module) return false;
            foreach (var edge in dependencies[i].Dependencies)
            {
                if (edge.Target is not { } target) continue;
                if ((workspace.GetUri(target.Name) is { } uri && workspace.TryGetDocument(uri, out var doc) &&
                    doc.HasMetatableSyntax) || HasMetatableDependency(target.Name, depth + 1))
                {
                    reachesMetatable[module] = true;
                    return true;
                }
            }

            return false;
        }

        async ValueTask<MetatableBindings?> BuildAsync(LanguageDocumentAnalysis source, int depth, bool needed)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (depth >= 32) return null;
            visited[source.Module.Name] = null;
            var imports = new Dictionary<string, MetaValue>(StringComparer.Ordinal);
            var relevant = source.Document.HasMetatableSyntax;
            if (source.Document.Utf8.Span.IndexOf("require"u8) >= 0)
            {
                foreach (var call in FindRequireCalls(source))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var module = workspace.ResolveRequireName(call.ModuleName) ?? call.ModuleName;
                    if (!visited.TryGetValue(module, out var value))
                    {
                        if (workspace.GetUri(module) is not { } uri || !workspace.TryGetDocument(uri, out var doc) ||
                            (!relevant && !doc.HasMetatableSyntax && (!needed || call.AliasSymbol is not null) &&
                                !HasMetatableDependency(module, depth + 1))) continue;
                        var target = await workspace.GetAnalysisAsync(uri, cancellationToken).ConfigureAwait(false);
                        if (target is null) continue;
                        var dependency = await BuildAsync(target, depth + 1, true).ConfigureAwait(false);
                        value = dependency?.Export;
                    }

                    if (value is not null) imports[call.ModuleName] = value;
                }
            }

            if (!needed && !relevant && imports.Count == 0) return null;
            var bindings = new MetatableBindings(source, imports, cancellationToken);
            visited[source.Module.Name] = bindings.Export;
            return bindings;
        }
    }

    private async ValueTask<MetaHit?> MetatableHitAsync(DocumentContext context, CancellationToken cancellationToken)
    {
        var index = await MetatablesAsync(context.Analysis, cancellationToken).ConfigureAwait(false);
        var hit = index?.At(context.ByteOffset);
        return hit is { Declaration: false } && (hit.Via is not null || hit.Slot.Name.StartsWith("__", StringComparison.Ordinal))
            ? hit : null;
    }

    private static JsonObject MetaHover(MetaHit hit, LanguageDocumentAnalysis analysis)
    {
        var slot = hit.Slot;
        var detail = slot.Value.Type is { } type ? FormatMemberSignature(type) : "";
        var via = hit.Via is not null && hit.Via != slot.Name ? "\n\nvia `" + hit.Via + "`" : "";
        return HoverResult("```lua\n" + slot.Name + detail + "\n```" + via, analysis.Document.ToRange(hit.Span));
    }

    private async Task<JsonArray?> MetaReferencesAsync(DocumentContext context, bool includeSource,
        CancellationToken cancellationToken)
    {
        var model = await MetatablesAsync(context.Analysis, cancellationToken).ConfigureAwait(false);
        var selected = model?.At(context.ByteOffset);
        if (selected is null) return null;
        var slot = selected.Slot;
        if (selected.Via is null && !slot.Name.StartsWith("__", StringComparison.Ordinal) &&
            !model!.IsDelegated(slot) && !model.Hits.Any(item => item.Via is not null && item.Slot == slot)) return null;

        var locations = ImmutableArray.CreateBuilder<JsonObject>();
        if (includeSource) locations.Add(Location(slot.Uri, slot.Range));
        var sources = new HashSet<Uri> { slot.Uri, context.Analysis.Document.Uri };
        if (workspace.GetSnapshot() is { } snapshot)
        {
            var module = workspace.GetModuleIdentity(slot.Uri).Name;
            var dependents = snapshot.Graph.Dependencies.Where(static d => d.Target is not null)
                .ToLookup(static d => d.Target!.Name, static d => d.Source.Name, StringComparer.Ordinal);
            var queue = new Queue<string>();
            var visited = new HashSet<string>(StringComparer.Ordinal) { module };
            queue.Enqueue(module);
            while (queue.TryDequeue(out var parent))
            {
                cancellationToken.ThrowIfCancellationRequested();
                foreach (var child in dependents[parent])
                {
                    if (visited.Add(child))
                    {
                        if (workspace.GetUri(child) is { } uri) sources.Add(uri);
                        queue.Enqueue(child);
                    }
                }
            }
        }

        foreach (var uri in sources)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var source = uri == context.Analysis.Document.Uri ? context.Analysis :
                await workspace.GetAnalysisAsync(uri, cancellationToken).ConfigureAwait(false);
            if (source is null) continue;
            var index = await MetatablesAsync(source, cancellationToken).ConfigureAwait(false);
            if (index is null) continue;
            foreach (var hit in index.Hits)
            {
                if (!hit.Declaration && hit.Slot.Uri == slot.Uri && hit.Slot.Span == slot.Span &&
                    !(hit.Via == "__call" && hit.Span.Start > 0 && index.Hits.Any(other =>
                        other.Via == "__call" && other.Span.End == hit.Span.Start && other.Slot == hit.Slot)))
                {
                    locations.Add(Location(uri, source.Document.ToRange(hit.Span)));
                }
            }
        }

        return LocationsToJsonArray(locations);
    }
}
