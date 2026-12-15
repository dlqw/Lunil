using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Lunil.Analysis;
using Lunil.Core.Text;
using Lunil.Semantics.Binding;
using Lunil.Syntax.Lexing;
using Lunil.Syntax.Parsing;

namespace Lunil.LanguageServer;

internal sealed partial class LuaLanguageService
{
    private static readonly ImmutableArray<string> AnnotationTags =
    [
        "alias", "cast", "class", "deprecated", "diagnostic", "enum", "field", "generic",
        "meta", "overload", "param", "return", "type", "vararg",
    ];

    // Find the last token starting before the caret. Whitespace and comments belong
    // to the following token, including the EOF token.
    private static int TokenBefore(ImmutableArray<LuaSyntaxToken> tokens, int offset)
    {
        int low = 0, high = tokens.Length;
        while (low < high)
        {
            var mid = low + (high - low) / 2;
            if (tokens[mid].Span.Start < offset)
            {
                low = mid + 1;
            }
            else
            {
                high = mid;
            }
        }

        return low - 1;
    }

    private static string Slice(LspTextDocument document, TextSpan span) =>
        Encoding.UTF8.GetString(document.Utf8.Span.Slice(span.Start, span.Length));

    private static JsonObject CompletionList(IEnumerable<JsonObject> items, bool incomplete = false) => new()
    {
        ["isIncomplete"] = incomplete,
        ["items"] = new JsonArray(items.OrderBy(static item => item["sortText"]!.GetValue<string>(),
            StringComparer.Ordinal).ToArray()),
    };

    private JsonObject? LiteralCompletion(DocumentContext context, ImmutableArray<LuaSyntaxToken> tokens,
        int index, CancellationToken cancellationToken)
    {
        var document = context.Analysis.Document;
        var offset = context.ByteOffset;
        if (index + 1 < tokens.Length)
        {
            foreach (var trivia in tokens[index + 1].LeadingTrivia)
            {
                if (trivia.Kind is not (LuaTriviaKind.Comment or LuaTriviaKind.LongComment or LuaTriviaKind.Shebang) ||
                    offset <= trivia.Span.Start || offset > trivia.Span.End)
                {
                    continue;
                }

                var prefix = Slice(document, TextSpan.FromBounds(trivia.Span.Start, offset));
                if (!prefix.StartsWith("---@", StringComparison.Ordinal))
                {
                    return CompletionList([]);
                }

                if (!prefix.AsSpan(4).ContainsAny(' ', '\t'))
                {
                    return CompletionList(AnnotationTags.Select(static name =>
                        CompletionItem(name, 14, "---@" + name)));
                }

                var parts = prefix.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                if (parts[0] is "---@type" or "---@return" or "---@cast" or "---@param" or "---@field" or "---@alias")
                {
                    return CompletionList(workspace.TypeNames.Concat(PrimitiveTypeNames).Distinct(StringComparer.Ordinal)
                        .Select(static name => CompletionItem(name, 7, "Lua type")));
                }

                return CompletionList([]);
            }
        }

        if (index < 0 || tokens[index].Kind is not (LuaTokenKind.StringLiteral or LuaTokenKind.LongStringLiteral
            or LuaTokenKind.BadToken) || offset > tokens[index].Span.End)
        {
            return null;
        }

        var span = tokens[index].Span;
        var literal = Slice(document, span);
        if (literal.Length == 0 || literal[0] is not ('\'' or '"' or '['))
        {
            return null;
        }

        var closed = literal.Length > 1 && literal[^1] == (literal[0] == '[' ? ']' : literal[0]);
        if (closed && offset == span.End)
        {
            return null;
        }

        var target = index - 1;
        if (target >= 0 && tokens[target].Kind == LuaTokenKind.OpenParenthesis)
        {
            target--;
        }

        if (literal[0] == '[' || target < 0 || tokens[target].Kind != LuaTokenKind.Identifier ||
            Slice(document, tokens[target].Span) != "require" ||
            target > 0 && tokens[target - 1].Kind is LuaTokenKind.Dot or LuaTokenKind.Colon ||
            FindReference(context.Analysis, tokens[target].Span.Start) is { ResolutionKind: not LuaNameResolutionKind.Global })
        {
            return CompletionList([]);
        }

        var prefixText = Slice(document, TextSpan.FromBounds(span.Start + 1, offset));
        var replace = document.ToRange(TextSpan.FromBounds(span.Start + 1, span.End - (closed ? 1 : 0)));
        var names = new HashSet<string>(StringComparer.Ordinal);
        var snapshot = workspace.GetSnapshot();
        var roots = workspace.RequireSearchPaths.Select(static root =>
            root.Replace('/', '.').Replace('\\', '.').Trim('.') + ".").ToArray();
        var modules = snapshot is null
            ? workspace.GetModuleUris().Keys
            : snapshot.Modules.Select(static module => module.Identity.Name);
        foreach (var name in modules.Concat(workspace.HostApi?.Contract.Modules.Keys ?? []))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (name == context.Analysis.Module.Name || name.Contains(':', StringComparison.Ordinal))
            {
                continue;
            }

            AddName(name);
            foreach (var root in roots)
            {
                if (name.StartsWith(root, StringComparison.Ordinal))
                {
                    AddName(name[root.Length..]);
                }
            }
        }

        void AddName(string name)
        {
            if (prefixText.Contains('/', StringComparison.Ordinal))
            {
                name = name.Replace('.', '/');
            }

            if (name.StartsWith(prefixText, StringComparison.OrdinalIgnoreCase))
            {
                names.Add(name);
            }
        }

        return CompletionList(names.Select(name =>
        {
            var item = CompletionItem(name, 9, "module");
            item["textEdit"] = new JsonObject
            {
                ["range"] = LanguageServerWorkspace.ToJson(replace),
                ["newText"] = name,
            };
            return item;
        }), incomplete: true);
    }

    // Collect declarations in the blocks on the cursor's path. A local is not
    // visible inside its own initializer, except for recursive local functions.
    private static Dictionary<string, LuaSymbol> VisibleSymbols(LanguageDocumentAnalysis analysis, int offset)
    {
        var visible = new Dictionary<string, LuaSymbol>(StringComparer.Ordinal);
        var declarations = ServiceCaches.Get(analysis).Declarations;

        void Include(LuaSyntaxNode declaration, int end)
        {
            foreach (var token in declaration.DescendantTokens())
            {
                if (token.Span.Start >= end)
                {
                    break;
                }

                foreach (var symbol in declarations[token.Span.Start])
                {
                    visible[symbol.Name] = symbol;
                }
            }
        }

        void Visit(LuaSyntaxNode node)
        {
            var children = node.Children;
            for (var i = 0; i < children.Length; i++)
            {
                if (children[i].Node is not { } child)
                {
                    continue;
                }

                if (child.Kind == LuaSyntaxKind.Block)
                {
                    var start = i == 0 ? 0 : children[i - 1].Node?.Span.End ?? children[i - 1].Token!.Span.End;
                    var end = node.Kind == LuaSyntaxKind.RepeatStatement ? node.Span.End :
                        i + 1 == children.Length ? node.Span.End :
                        children[i + 1].Node?.Span.Start ?? children[i + 1].Token!.Span.Start;
                    if (offset < start || offset > end)
                    {
                        continue;
                    }

                    if (node.Kind is LuaSyntaxKind.FunctionBody or LuaSyntaxKind.GenericForStatement or
                        LuaSyntaxKind.NumericForStatement)
                    {
                        Include(node, start);
                    }

                    Visit(child);
                    continue;
                }

                if (child.Span.Start > offset)
                {
                    break;
                }

                if (child.Kind == LuaSyntaxKind.LocalFunctionDeclarationStatement)
                {
                    Include(child, child.ChildNodes().First(n => n.Kind == LuaSyntaxKind.FunctionBody).Span.Start);
                }
                else if (child.Kind is LuaSyntaxKind.LocalDeclarationStatement or LuaSyntaxKind.GlobalDeclarationStatement &&
                    child.Span.End <= offset)
                {
                    Include(child, child.ChildNodes().FirstOrDefault(n => n.Kind == LuaSyntaxKind.ExpressionList)?.Span.Start
                        ?? child.Span.End);
                }

                if (Contains(child.Span, offset))
                {
                    Visit(child);
                }
            }
        }

        Visit(analysis.Compilation.Syntax.Root);
        return visible;
    }

    public async Task<JsonNode?> CompletionAsync(JsonElement parameters, CancellationToken cancellationToken)
    {
        var context = await GetContextAsync(parameters, cancellationToken).ConfigureAwait(false);
        if (context is null)
        {
            return CompletionList([]);
        }

        var analysis = context.Analysis;
        var tokens = analysis.Compilation.FrontEndSnapshot!.Lexing.Tokens;
        var index = TokenBefore(tokens, context.ByteOffset);
        if (LiteralCompletion(context, tokens, index, cancellationToken) is { } literal)
        {
            return literal;
        }

        if (index >= 0 && tokens[index].Kind == LuaTokenKind.Identifier && tokens[index].Span.End >= context.ByteOffset)
        {
            index--;
        }

        if (index > 0 && tokens[index].Kind is LuaTokenKind.Dot or LuaTokenKind.Colon)
        {
            var prefix = Slice(analysis.Document, TextSpan.FromBounds(tokens[index].Span.End, context.ByteOffset)).Trim();
            var meta = await MetatablesAsync(analysis, cancellationToken).ConfigureAwait(false);
            return MemberCompletion(analysis, tokens[index - 1], tokens[index], prefix,
                meta?.Receiver(tokens[index - 1].Span.End), cancellationToken);
        }

        var items = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var symbol in VisibleSymbols(analysis, context.ByteOffset).Values)
        {
            var type = GetType(analysis, symbol);
            items[symbol.Name] = CompletionItem(symbol.Name, type is LuaFunctionType or LuaOverloadType ? 3 : 6,
                type?.DisplayName ?? symbol.Kind.ToString(), "0" + symbol.Name);
        }

        var snapshot = workspace.GetSnapshot();
        var filter = index + 1 < tokens.Length && tokens[index + 1].Kind == LuaTokenKind.Identifier &&
            tokens[index + 1].Span.Start <= context.ByteOffset
            ? Slice(analysis.Document, TextSpan.FromBounds(tokens[index + 1].Span.Start, context.ByteOffset)) : "";
        var rootApi = workspace.HostApi;
        var roots = rootApi?.Members("");
        var limited = roots is { Count: > 256 };
        var added = 0;
        foreach (var (name, type) in workspace.KnownGlobals.Concat(snapshot?.Globals ?? ImmutableDictionary<string, LuaType>.Empty))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!items.ContainsKey(name) && IdentifierRegex().IsMatch(name))
            {
                var isHost = roots?.Contains(name) == true;
                if (isHost && limited && (added >= 256 || !name.StartsWith(filter, StringComparison.OrdinalIgnoreCase))) continue;
                var detail = isHost && rootApi!.Members(name) is { } children
                    ? FormattableString.Invariant($"namespace ({children.Count} members)") : DisplayType(type);
                items.Add(name, CompletionItem(name, type is LuaFunctionType or LuaOverloadType ? 3 : 6,
                    detail ?? type.Kind.ToString(), "1" + name));
                if (isHost) added++;
            }
        }

        foreach (var keyword in KeywordsFor(analysis))
        {
            items.TryAdd(keyword, CompletionItem(keyword, 14, "Lua keyword", "2" + keyword));
        }

        return CompletionList(items.Values, limited || snapshot is null);
    }

    private JsonObject MemberCompletion(LanguageDocumentAnalysis analysis, LuaSyntaxToken receiverToken,
        LuaSyntaxToken separator, string prefix, MetaValue? receiverValue, CancellationToken cancellationToken)
    {
        var snapshot = workspace.GetSnapshot();
        var methodsOnly = separator.Kind == LuaTokenKind.Colon;
        var api = workspace.HostApi;
        var hostPath = api is null ? null : HostPath(analysis, receiverToken.Span.Start);
        var hostMembers = hostPath is null ? null : api?.Members(hostPath);
        var incomplete = false;
        var items = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        var receiver = ServiceCaches.Get(analysis).ReferenceAt(receiverToken.Span.Start, startsHere: true);
        if (receiver?.Span != receiverToken.Span) receiver = null;
        var receiverName = Slice(analysis.Document, receiverToken.Span);
        var symbol = receiver?.ResolutionKind == LuaNameResolutionKind.Global ? null : receiver?.Symbol;
        var type = analysis.Compilation.Analysis.Expressions.Where(info => info.Span.End == receiverToken.Span.End)
            .MaxBy(static info => info.Span.Length)?.Type;
        if (symbol is not null)
        {
            type = GetType(analysis, symbol) ?? type;
        }
        else if (receiverToken.Kind == LuaTokenKind.Identifier &&
            workspace.TryGetKnownGlobalType(receiverName, out var known) &&
            (receiver is not null || type is null || type.Kind is LuaTypeKind.Any or LuaTypeKind.Unknown))
        {
            type = known;
        }

        if (type is null && receiverToken.Kind == LuaTokenKind.Identifier)
        {
            symbol = VisibleSymbols(analysis, separator.Span.Start).GetValueOrDefault(receiverName);
            type = symbol is null ? null : GetType(analysis, symbol);
        }

        void Add(string name, LuaType? member)
        {
            if (hostMembers is { Count: > 256 } && (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                items.Count >= 256))
            {
                incomplete = true;
                return;
            }

            var function = member is LuaFunctionType or LuaOverloadType or LuaCallableType;
            if ((methodsOnly && !function) || !IdentifierRegex().IsMatch(name) || KeywordsFor(analysis).Contains(name) ||
                items.ContainsKey(name))
            {
                return;
            }

            items.Add(name, CompletionItem(name, function ? methodsOnly ? 2 : 3 : 5,
                DisplayType(member) ?? "unknown", (function ? "0" : "1") + name));
        }

        if (receiverValue?.Meta is not null)
        {
            foreach (var field in receiverValue.VisibleFields()) Add(field.Name, field.Value.Type);
        }

        if (snapshot is not null)
        {
            var candidates = ClassModuleNames(type);
            if (symbol is not null && BuildRequireAliases(analysis).TryGetValue(symbol.Id, out var requestedModule)
                && workspace.ResolveRequireName(requestedModule) is { } module)
            {
                candidates = candidates.Prepend(module);
            }

            var modules = new HashSet<string>(StringComparer.Ordinal);
            foreach (var candidate in candidates.Distinct(StringComparer.Ordinal))
            {
                modules.UnionWith(CollectChainModules(workspace.GetClassDeclarations(), candidate,
                    runtimeBases: workspace.GetRuntimeClassBases(), runtimeClassModules: workspace.GetRuntimeClassModules(),
                    mixins: workspace.GetClassMixins()));
            }

            if (modules.Count != 0)
            {
                var index = Exports(snapshot);
                foreach (var moduleName in modules)
                {
                    foreach (var export in index.InModule(moduleName))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        Add(export.Path, export.Type);
                    }
                }
            }
        }

        if (!methodsOnly && prefix.StartsWith("__", StringComparison.Ordinal))
        {
            foreach (var hook in MetamethodNames(analysis))
            {
                if (hook.StartsWith(prefix, StringComparison.Ordinal))
                {
                    items.TryAdd(hook, CompletionItem(hook, 5, "Lua metamethod", "2" + hook));
                }
            }
        }

        if (hostMembers is not null)
        {
            foreach (var name in hostMembers)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (hostMembers.Count > 256 && items.Count >= 256)
                {
                    incomplete = true;
                    break;
                }

                if (hostMembers.Count > 256 && !name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    incomplete = true;
                    continue;
                }

                var host = api!.Find(hostPath + "." + name);
                Add(name, host?.Signature);
                if (host?.Documentation is { } doc && items.TryGetValue(name, out var item)) item["documentation"] = doc;
            }
        }

        foreach (var (name, member) in CollectTypeMembers(type))
        {
            Add(name, member);
        }

        return CompletionList(items.Values, incomplete || snapshot is null);
    }

    public async Task<JsonNode?> SignatureHelpAsync(JsonElement parameters, CancellationToken cancellationToken)
    {
        var context = await GetContextAsync(parameters, cancellationToken).ConfigureAwait(false);
        if (context is null)
        {
            return null;
        }

        var analysis = context.Analysis;
        var offset = context.ByteOffset;
        var tokens = analysis.Compilation.FrontEndSnapshot!.Lexing.Tokens;
        // Only an argument list's own expression-list separators count. Nested calls,
        // table constructors, closures, comments and quoted commas are separate nodes.
        LuaSyntaxNode? arguments = null;
        var node = analysis.Compilation.Syntax.Root;
        while (node is not null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (node.Kind == LuaSyntaxKind.ArgumentList &&
                node.Children[0].Token is { Kind: LuaTokenKind.OpenParenthesis, IsMissing: false } &&
                (node.Children[^1].Token is not { IsMissing: false } close || close.Span.Start >= offset))
            {
                arguments = node;
            }

            LuaSyntaxNode? inner = null;
            foreach (var child in node.Children)
            {
                if (child.Node is not { } nested) continue;
                if (nested.Span.Start >= offset) break;
                if (nested.Span.End >= offset)
                {
                    inner = nested;
                    break;
                }
            }

            node = inner;
        }

        if (arguments is null)
        {
            return null;
        }

        var index = TokenBefore(tokens, arguments.Span.Start);
        if (index < 0 || tokens[index].Kind != LuaTokenKind.Identifier)
        {
            return null;
        }

        var active = arguments.ChildNodes().FirstOrDefault(n => n.Kind == LuaSyntaxKind.ExpressionList)?
            .ChildTokens().Count(token => token.Kind == LuaTokenKind.Comma && token.Span.Start < offset) ?? 0;
        var span = tokens[index].Span;
        var name = Slice(analysis.Document, span);
        var colon = index > 0 && tokens[index - 1].Kind == LuaTokenKind.Colon;
        var target = FindCodeReference(analysis, span.Start);
        string? docs = null;
        LuaType? type;
        if (target is not null && IsNamedMember(target))
        {
            type = ResolveMemberType(analysis, target);
            docs = TryGetBuiltinMember(analysis, target)?.Doc;
            if (target.ReceiverSpan is { } receiver)
            {
                name = Slice(analysis.Document, TextSpan.FromBounds(receiver.Start, span.End));
            }
        }
        else if (target?.LexicalReference is { ResolutionKind: not LuaNameResolutionKind.Global } reference)
        {
            type = GetType(analysis, reference.Symbol);
        }
        else
        {
            type = workspace.TryGetKnownGlobalType(name, out var known) ? known : FindExpressionType(analysis, span);
            docs = Builtin.FindDoc(name);
        }

        if (HostSymbolAt(analysis, span.Start) is { } host)
        {
            type = host.Signature;
            docs = host.Documentation;
        }

        else if (await MetatablesAsync(analysis, cancellationToken).ConfigureAwait(false) is { } bindings &&
            bindings.At(span.Start) is { } hit && hit.Slot.Value.Type is LuaFunctionType metaFunction)
        {
            type = hit.Via == "__call" && !metaFunction.Parameters.IsEmpty
                ? metaFunction with { Parameters = metaFunction.Parameters.RemoveAt(0) } : metaFunction;
        }

        ImmutableArray<LuaFunctionType> signatures = type switch
        {
            LuaFunctionType function => [function],
            LuaOverloadType overload => overload.Signatures,
            LuaCallableType callable => callable.Signatures,
            _ => [],
        };
        if (signatures.IsEmpty)
        {
            return null;
        }

        var results = new JsonArray();
        var selected = -1;
        foreach (var signature in signatures)
        {
            var args = signature.Parameters;
            if (colon && !args.IsEmpty && (signature.HasImplicitSelf || args[0].Name == "self"))
            {
                args = args.RemoveAt(0);
            }

            if (selected < 0 && (active < args.Length || !args.IsEmpty && args[^1].IsVararg))
            {
                selected = results.Count;
            }

            var labels = args.Select(static parameter =>
                $"{parameter.Name ?? (parameter.IsVararg ? "..." : "arg")}{(parameter.IsOptional ? "?" : "")}: " +
                (DisplayType(parameter.Type) ?? "any")).ToArray();
            results.Add(new JsonObject
            {
                ["label"] = $"{name}({string.Join(", ", labels)}): {signature.Returns.DisplayName}",
                ["documentation"] = docs,
                ["parameters"] = new JsonArray(labels.Select(static label => new JsonObject { ["label"] = label }).ToArray()),
                ["activeParameter"] = Math.Clamp(active, 0, Math.Max(0, args.Length - 1)),
            });
        }

        selected = Math.Max(0, selected);
        return new JsonObject
        {
            ["signatures"] = results,
            ["activeSignature"] = selected,
            ["activeParameter"] = results[selected]!["activeParameter"]!.GetValue<int>(),
        };
    }
}
