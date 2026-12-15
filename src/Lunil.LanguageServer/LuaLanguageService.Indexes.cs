using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Lunil.Compiler;
using Lunil.Core.Text;
using Lunil.Syntax.Lexing;
using Lunil.Syntax.Parsing;
using Lunil.Workspace;

namespace Lunil.LanguageServer;

internal sealed partial class LuaLanguageService
{
    // Both compact workspace builders order modules, exports and call edges by
    // ordinal module name. Snapshot serialization preserves this ordering.
    private static int ModuleStart<T>(ImmutableArray<T> items, string name, Func<T, string> module)
    {
        var lo = 0;
        var hi = items.Length;
        while (lo < hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            if (string.CompareOrdinal(module(items[mid]), name) < 0) lo = mid + 1;
            else hi = mid;
        }

        return lo;
    }

    private static LuaWorkspaceModuleCallBinding? FindCall(LuaWorkspaceCompactSnapshot snapshot,
        string moduleName, int offset)
    {
        var calls = snapshot.CallBindings.Edges;
        for (var i = ModuleStart(calls, moduleName, static item => item.SourceModuleName); i < calls.Length; i++)
        {
            var call = calls[i];
            if (call.SourceModuleName != moduleName || call.Span.Start > offset) break;
            if (Contains(call.Span, offset)) return call;
        }

        return null;
    }

    private readonly ConditionalWeakTable<LuaWorkspaceExportGraph, ExportIndex> _exportIndexes = new();

    private ExportIndex Exports(LuaWorkspaceCompactSnapshot snapshot) =>
        _exportIndexes.GetValue(snapshot.ExportGraph, static source => new ExportIndex(source));

    private sealed class ExportIndex
    {
        private readonly ImmutableArray<LuaWorkspaceExportSymbol> _symbols;
        private readonly Lazy<Dictionary<string, LuaWorkspaceExportSymbol?>> _unique;

        public ExportIndex(LuaWorkspaceExportGraph graph)
        {
            _symbols = graph.Symbols;
            _unique = new(BuildUnique);
        }

        // Only a dynamic receiver needs a workspace-wide uniqueness check.
        private Dictionary<string, LuaWorkspaceExportSymbol?> BuildUnique()
        {
            var result = new Dictionary<string, LuaWorkspaceExportSymbol?>(StringComparer.Ordinal);
            foreach (var symbol in _symbols)
            {
                var path = symbol.Path;
                if (symbol.IsExternal || path.Length == 0) continue;
                var start = path.LastIndexOf('.') + 1;
                var name = path.AsSpan(start).SequenceEqual(symbol.Name) ? symbol.Name : path[start..];
                if (!result.TryAdd(name, symbol)) result[name] = null;
            }

            return result;
        }

        public IEnumerable<LuaWorkspaceExportSymbol> InModule(string name)
        {
            for (var i = ModuleStart(_symbols, name, static item => item.ModuleName); i < _symbols.Length; i++)
            {
                var symbol = _symbols[i];
                if (symbol.ModuleName != name) yield break;
                if (!symbol.IsExternal) yield return symbol;
            }
        }

        public LuaWorkspaceExportSymbol? Unique(string name) => _unique.Value.GetValueOrDefault(name);
    }

    private readonly record struct SymbolMatch(int Rank, string Name, string Module,
        LuaWorkspaceExportSymbol? Export, HostApiIndex.Symbol? Host, MetaDeclaration? Meta = null);

    private sealed record MetaDeclaration(Uri Uri, string Name, LspRange Range, bool Function);

    private sealed class MetaDeclarations
    {
        public LuaFrontEndSession? Session { get; set; }
        public ImmutableArray<MetaDeclaration> Members { get; set; }
    }

    private readonly ConditionalWeakTable<LspTextDocument, MetaDeclarations> _metaDeclarations = new();

    // Private metatables do not normally appear in the module export graph.
    // Parse only candidate documents, once per revision, on an explicit __ query.
    private ImmutableArray<MetaDeclaration> Metamethods(LspTextDocument document, CancellationToken cancellationToken,
        LuaSyntaxNode? root = null)
    {
        if (!document.HasMetatableSyntax) return [];
        var entry = _metaDeclarations.GetOrCreateValue(document);
        var frontEnd = workspace.EditorFrontEnd;
        lock (entry)
        {
            if (entry.Session == frontEnd) return entry.Members;
            root ??= frontEnd.Process(LuaSourceDocument.FromOwnedBytes(document.Utf8Array, document.Uri.AbsoluteUri),
                LuaFrontEndStage.Syntax, cancellationToken: cancellationToken).Syntax.Root;
            var result = ImmutableArray.CreateBuilder<MetaDeclaration>();
            foreach (var node in root.DescendantNodes())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (node.Kind == LuaSyntaxKind.FunctionName)
                {
                    Add(node, true);
                }
                else if (node.Kind == LuaSyntaxKind.TableField)
                {
                    Add(node, node.ChildNodes().LastOrDefault()?.Kind == LuaSyntaxKind.FunctionExpression);
                }
                else if (node.Kind == LuaSyntaxKind.AssignmentStatement)
                {
                    var rhs = node.ChildNodes().Last().ChildNodes().ToArray();
                    var i = 0;
                    foreach (var variable in node.ChildNodes().First().ChildNodes())
                    {
                        if (variable.Kind is LuaSyntaxKind.MemberAccessExpression or LuaSyntaxKind.IndexExpression)
                        {
                            Add(variable, i < rhs.Length && rhs[i].Kind == LuaSyntaxKind.FunctionExpression);
                        }

                        i++;
                    }
                }
            }

            entry.Session = frontEnd;
            entry.Members = result.ToImmutable();
            return entry.Members;

            void Add(LuaSyntaxNode node, bool function)
            {
                var id = node.ChildTokens().LastOrDefault(static t => t.Kind == LuaTokenKind.Identifier);
                if (id is null && !node.ChildTokens().Any(static t => t.Kind == LuaTokenKind.OpenBracket)) return;
                var key = node.Kind == LuaSyntaxKind.IndexExpression ? node.ChildNodes().LastOrDefault() :
                    node.ChildNodes().FirstOrDefault();
                var name = id is not null ? Slice(document, id.Span) :
                    key?.TryGetConstantString(out var text) == true ? text : null;
                if (name?.StartsWith("__", StringComparison.Ordinal) != true) return;
                result.Add(new(document.Uri, name, document.ToRange(id?.Span ?? key!.Span), function));
            }
        }
    }

    private SymbolMatch[] SearchSymbols(LuaWorkspaceCompactSnapshot? snapshot,
        HostApiIndex? api, string query, int limit, CancellationToken cancellationToken)
    {
        // Maintain only the best K candidates. A one-off search never has to
        // populate the navigation index or sort every symbol in the workspace.
        var worstFirst = Comparer<SymbolMatch>.Create(static (a, b) =>
        {
            var result = b.Rank.CompareTo(a.Rank);
            if (result != 0) return result;
            result = string.CompareOrdinal(b.Name, a.Name);
            return result != 0 ? result : string.CompareOrdinal(b.Module, a.Module);
        });
        var matches = new PriorityQueue<SymbolMatch, SymbolMatch>(worstFirst);
        HashSet<(string Module, string Name)>? indexedMeta = null;
        if (query.StartsWith("__", StringComparison.Ordinal))
        {
            indexedMeta = [];
            foreach (var document in workspace.GetDocuments())
            {
                cancellationToken.ThrowIfCancellationRequested();
                foreach (var declaration in Metamethods(document, cancellationToken))
                {
                    var score = Score(declaration.Name, query);
                    if (score < 0) continue;
                    var module = workspace.GetModuleIdentity(declaration.Uri).Name;
                    indexedMeta.Add((module, declaration.Name));
                    Consider(new(score, declaration.Name, module, null, null, declaration));
                }
            }
        }

        void Consider(SymbolMatch match)
        {
            if (matches.Count == limit)
            {
                if (worstFirst.Compare(matches.Peek(), match) >= 0) return;
                matches.Dequeue();
            }

            matches.Enqueue(match, match);
        }

        if (snapshot is not null)
        {
            foreach (var symbol in snapshot.ExportGraph.Symbols)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (symbol.IsExternal || symbol.Name.Length == 0 ||
                    indexedMeta?.Contains((symbol.ModuleName, symbol.Name)) == true) continue;
                var rank = Score(symbol.Name, query);
                if (rank >= 0) Consider(new(rank, symbol.Name, symbol.ModuleName, symbol, null));
            }
        }

        if (api is not null)
        {
            foreach (var symbol in api.Symbols)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var rank = Score(symbol.Path, query);
                if (rank >= 0) Consider(new(rank, symbol.Path, api.Contract.ContractId, null, symbol));
            }
        }

        var result = new SymbolMatch[matches.Count];
        while (matches.Count > 0)
        {
            var item = matches.Dequeue();
            result[matches.Count] = item;
        }

        return result;

        static int Score(string name, string query)
        {
            if (name.Equals(query, StringComparison.OrdinalIgnoreCase)) return 0;
            if (name.StartsWith(query, StringComparison.OrdinalIgnoreCase)) return 1;
            if (name.Contains(query, StringComparison.OrdinalIgnoreCase)) return 2;
            if (query.Length > name.Length) return -1;
            var matched = 0;
            foreach (var character in name)
            {
                if (char.ToUpperInvariant(character) == char.ToUpperInvariant(query[matched]) &&
                    ++matched == query.Length)
                {
                    return 3;
                }
            }

            return -1;
        }
    }

    // The binder emits references in visit order. Store only integer offsets and
    // ordinals, preserving original tie order even for nested, overlapping spans.
    private sealed class SpanIndex<T> where T : class
    {
        private readonly ImmutableArray<T> _items;
        private readonly Func<T, TextSpan> _span;
        private readonly (int Start, int Ordinal, int MaxEnd)[] _entries;

        public SpanIndex(ImmutableArray<T> items, Func<T, TextSpan> span)
        {
            _items = items;
            _span = span;
            _entries = new (int, int, int)[items.Length];
            var ordered = true;
            for (var i = 0; i < items.Length; i++)
            {
                var range = span(items[i]);
                _entries[i] = (range.Start, i, range.End);
                ordered &= i == 0 || _entries[i - 1].Start <= range.Start;
            }

            if (!ordered)
            {
                Array.Sort(_entries);
            }

            for (var i = 1; i < _entries.Length; i++)
            {
                _entries[i].MaxEnd = Math.Max(_entries[i].MaxEnd, _entries[i - 1].MaxEnd);
            }
        }

        public T? At(int offset, bool startsHere = false)
        {
            int low = 0, high = _entries.Length;
            while (low < high)
            {
                var mid = low + (high - low) / 2;
                if (_entries[mid].Start <= offset) low = mid + 1;
                else high = mid;
            }

            var best = int.MaxValue;
            var length = int.MaxValue;
            for (var i = low - 1; i >= 0 && _entries[i].MaxEnd >= offset; i--)
            {
                var entry = _entries[i];
                if (startsHere && entry.Start != offset) break;
                var range = _span(_items[entry.Ordinal]);
                if (range.End >= offset && (range.Length < length ||
                    range.Length == length && entry.Ordinal < best))
                {
                    best = entry.Ordinal;
                    length = range.Length;
                }
            }

            return best == int.MaxValue ? null : _items[best];
        }
    }
}
