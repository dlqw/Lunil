using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Lunil.Core.Text;
using Lunil.Workspace;

namespace Lunil.LanguageServer;

internal sealed partial class LuaLanguageService
{
    // Readers finishing work against an old snapshot may continue to use its lookups.
    // When the last reader leaves, the service must not keep the old corpus alive.
    private readonly ConditionalWeakTable<LuaWorkspaceExportGraph, Lazy<ExportIndex>> _exportIndexes = new();

    private ExportIndex Exports(LuaWorkspaceCompactSnapshot snapshot) =>
        _exportIndexes.GetValue(snapshot.ExportGraph, static source => new(() => new ExportIndex(source))).Value;

    private sealed class ExportIndex
    {
        private readonly Dictionary<string, List<LuaWorkspaceExportSymbol>> _modules = new(StringComparer.Ordinal);
        private readonly Dictionary<string, LuaWorkspaceExportSymbol?> _unique = new(StringComparer.Ordinal);
        private readonly Lazy<LuaWorkspaceExportSymbol[]> _search;

        public ExportIndex(LuaWorkspaceExportGraph graph)
        {
            foreach (var symbol in graph.Symbols)
            {
                if (symbol.IsExternal)
                {
                    continue;
                }

                if (!_modules.TryGetValue(symbol.ModuleName, out var exports))
                {
                    _modules.Add(symbol.ModuleName, exports = []);
                }

                exports.Add(symbol);
                var path = symbol.Path;
                if (path.Length == 0)
                {
                    continue;
                }

                // A dynamic lookup can only use an unambiguous final path segment.
                var start = path.LastIndexOf('.') + 1;
                var name = path.AsSpan(start).SequenceEqual(symbol.Name) ? symbol.Name : path[start..];
                if (!_unique.TryAdd(name, symbol))
                {
                    _unique[name] = null;
                }
            }

            _search = new(() => graph.Symbols
                .Where(static item => !item.IsExternal && item.Name.Length > 0)
                .OrderBy(static item => item.Name, StringComparer.Ordinal)
                .ThenBy(static item => item.ModuleName, StringComparer.Ordinal).ToArray());
        }

        public List<LuaWorkspaceExportSymbol> InModule(string name) =>
            _modules.TryGetValue(name, out var exports) ? exports : [];

        public LuaWorkspaceExportSymbol? Unique(string name) => _unique.GetValueOrDefault(name);

        public IEnumerable<LuaWorkspaceExportSymbol> Search(string query, int limit, CancellationToken cancellationToken)
        {
            if (limit <= 0)
            {
                yield break;
            }

            // The shared order is already the tie breaker. Bound each rank by the
            // requested result count instead of sorting all matches per keystroke.
            List<LuaWorkspaceExportSymbol>?[] ranks = new List<LuaWorkspaceExportSymbol>?[4];
            string? previousName = null;
            var rank = -1;
            foreach (var symbol in _search.Value)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (previousName != symbol.Name)
                {
                    previousName = symbol.Name;
                    rank = Score(symbol.Name, query);
                }

                if (rank < 0)
                {
                    continue;
                }

                var bucket = ranks[rank] ??= [];
                if (bucket.Count < limit)
                {
                    bucket.Add(symbol);
                }

                if (bucket.Count == limit && (rank == 0 || query.Length == 0))
                {
                    break;
                }
            }

            foreach (var bucket in ranks)
            {
                if (bucket is null)
                {
                    continue;
                }

                foreach (var match in bucket)
                {
                    yield return match;
                    if (--limit == 0)
                    {
                        yield break;
                    }
                }
            }
        }

        private static int Score(string name, string query)
        {
            if (name.Equals(query, StringComparison.OrdinalIgnoreCase)) return 0;
            if (name.StartsWith(query, StringComparison.OrdinalIgnoreCase)) return 1;
            if (name.Contains(query, StringComparison.OrdinalIgnoreCase)) return 2;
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
