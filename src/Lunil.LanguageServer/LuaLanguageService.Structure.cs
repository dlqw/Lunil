using System.Text.Json;
using System.Text.Json.Nodes;
using Lunil.Core.Text;
using Lunil.Semantics.Binding;
using Lunil.Syntax.Lexing;
using Lunil.Syntax.Parsing;

namespace Lunil.LanguageServer;

internal sealed partial class LuaLanguageService
{
    public async Task<JsonNode> DocumentHighlightsAsync(JsonElement parameters, CancellationToken cancellationToken)
    {
        var result = new JsonArray();
        var context = await GetContextAsync(parameters, cancellationToken).ConfigureAwait(false);
        if (context is null) return result;

        var analysis = context.Analysis;
        var reference = FindReference(analysis, context.ByteOffset);
        var symbol = reference?.Symbol ?? FindDeclaredSymbolAt(analysis, context.ByteOffset);
        var ranges = new Dictionary<TextSpan, bool>();
        var meta = await MetatablesAsync(analysis, cancellationToken).ConfigureAwait(false);
        if (HostSymbolAt(analysis, context.ByteOffset) is { } host)
        {
            foreach (var item in analysis.Compilation.SemanticModel.UnifiedReferences)
            {
                if (item.Name is not null && host.Path.EndsWith(item.Name, StringComparison.Ordinal) &&
                    HostPath(analysis, item.Span.Start) == host.Path)
                {
                    ranges[item.Span] = item.Access.HasFlag(LuaReferenceAccess.Write);
                }
            }
        }
        else if (meta?.At(context.ByteOffset) is { } selected &&
            (selected.Via is not null || selected.Slot.Name.StartsWith("__", StringComparison.Ordinal)))
        {
            foreach (var hit in meta.Hits)
            {
                if (hit.Slot == selected.Slot) ranges[hit.Span] = hit.Declaration;
            }
        }
        else if (symbol is not null)
        {
            var global = reference?.ResolutionKind == LuaNameResolutionKind.Global;
            if (!global && symbol.DeclaringSpan.Length > 0)
            {
                ranges[symbol.DeclaringSpan] = true;
            }

            foreach (var item in analysis.Compilation.SemanticModel.References)
            {
                if (global ? item.ResolutionKind == LuaNameResolutionKind.Global && item.Name == reference!.Name :
                    item.Symbol.Id == symbol.Id)
                {
                    ranges[item.Span] = item.IsWrite;
                }
            }
        }
        else if (FindCodeReference(analysis, context.ByteOffset) is { } member && IsNamedMember(member))
        {
            var receiver = ResolveReceiverSymbol(analysis, member);
            var path = GetReceiverText(analysis, member)?.TrimEnd('.', ':');
            foreach (var item in analysis.Compilation.SemanticModel.UnifiedReferences)
            {
                if (IsNamedMember(item) && item.Name == member.Name &&
                    ResolveReceiverSymbol(analysis, item) == receiver &&
                    GetReceiverText(analysis, item)?.TrimEnd('.', ':') == path)
                {
                    ranges[item.Span] = item.Access.HasFlag(LuaReferenceAccess.Write);
                }
            }
        }

        foreach (var (span, write) in ranges.OrderBy(static pair => pair.Key.Start))
        {
            result.Add(new JsonObject
            {
                ["range"] = LanguageServerWorkspace.ToJson(analysis.Document.ToRange(span)),
                ["kind"] = write ? 3 : 2,
            });
        }

        return result;
    }

    public async Task<JsonNode> FoldingRangesAsync(Uri uri, CancellationToken cancellationToken)
    {
        var analysis = await workspace.GetAnalysisAsync(uri, cancellationToken).ConfigureAwait(false);
        if (analysis is null) return new JsonArray();

        var folds = new SortedDictionary<int, (int End, string Kind)>();
        void Add(TextSpan span, string kind)
        {
            var range = analysis.Document.ToRange(span);
            var first = range.Start.Line;
            var last = range.End.Line;
            if (last > first && (!folds.TryGetValue(first, out var other) || other.End < last))
            {
                folds[first] = (last, kind);
            }
        }

        foreach (var node in analysis.Compilation.Syntax.Root.DescendantNodes())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (node.Kind is LuaSyntaxKind.FunctionBody or LuaSyntaxKind.DoStatement or
                LuaSyntaxKind.WhileStatement or LuaSyntaxKind.RepeatStatement or LuaSyntaxKind.IfStatement or
                LuaSyntaxKind.NumericForStatement or LuaSyntaxKind.GenericForStatement or
                LuaSyntaxKind.TableConstructorExpression or LuaSyntaxKind.StringLiteralExpression)
            {
                Add(node.Span, "region");
            }
        }

        foreach (var token in analysis.Compilation.FrontEndSnapshot!.Lexing.Tokens)
        {
            foreach (var trivia in token.LeadingTrivia)
            {
                if (trivia.Kind == LuaTriviaKind.LongComment)
                {
                    Add(trivia.Span, "comment");
                }
            }
        }

        return new JsonArray(folds.Select(static fold => new JsonObject
        {
            ["startLine"] = fold.Key,
            ["endLine"] = fold.Value.End,
            ["kind"] = fold.Value.Kind,
        }).ToArray());
    }

    public async Task<JsonNode> SelectionRangesAsync(JsonElement parameters, CancellationToken cancellationToken)
    {
        var analysis = await workspace.GetAnalysisAsync(GetUri(parameters), cancellationToken).ConfigureAwait(false);
        var results = new JsonArray();
        if (analysis is null || !parameters.TryGetProperty("positions", out var positions))
        {
            return results;
        }

        var document = analysis.Document;
        foreach (var element in positions.EnumerateArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var offset = document.ToByteOffset(GetPosition(element));
            var outer = new TextSpan(0, document.ByteLength);
            var selection = new JsonObject { ["range"] = LanguageServerWorkspace.ToJson(document.ToRange(outer)) };

            void Select(TextSpan span)
            {
                if (span == outer || span.Length == 0 || span.Start < outer.Start || span.End > outer.End)
                {
                    return;
                }

                selection = new JsonObject
                {
                    ["range"] = LanguageServerWorkspace.ToJson(document.ToRange(span)),
                    ["parent"] = selection,
                };
                outer = span;
            }

            var node = analysis.Compilation.Syntax.Root;
            while (node is not null)
            {
                var child = node.Children.FirstOrDefault(item =>
                {
                    var span = item.Node?.Span ?? item.Token!.Span;
                    return span.Start <= offset && offset < span.End;
                });
                if (child.Node is { } inner)
                {
                    Select(inner.Span);
                    node = inner;
                }
                else
                {
                    if (child.Token is { } token) Select(token.Span);
                    break;
                }
            }

            results.Add(selection);
        }

        return results;
    }
}
