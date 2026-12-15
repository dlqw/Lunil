using System.Collections.Immutable;
using System.Text.Json.Nodes;
using Lunil.Analysis;
using Lunil.Core.Text;
using Lunil.Semantics.Binding;
using Lunil.Syntax.Lexing;

namespace Lunil.LanguageServer;

internal sealed partial class LuaLanguageService
{
    // Preserve lexical identity. For example "local api = require('engine')" and
    // "local api = {}" in a nested block must never share a native destination.
    private static string? HostPath(LanguageDocumentAnalysis analysis, int offset, int depth = 0)
    {
        if (depth >= 32) return null;
        var tokens = analysis.Compilation.FrontEndSnapshot!.Lexing.Tokens;
        var i = TokenBefore(tokens, offset + 1);
        if (i < 0 || !Contains(tokens[i].Span, offset)) return null;
        if (tokens[i].Kind == LuaTokenKind.CloseBracket) i--;
        if (i < 0) return null;
        var token = tokens[i];
        var cache = ServiceCaches.Get(analysis);
        var reference = cache.ReferenceAt(token.Span.Start, startsHere: true);
        if (token.Kind == LuaTokenKind.Identifier && reference is not null)
        {
            if (reference.ResolutionKind == LuaNameResolutionKind.Global) return reference.Name;
            var symbol = reference.Symbol;
            if (analysis.Compilation.SemanticModel.References.Any(item => item.Symbol.Id == symbol.Id &&
                item.IsWrite && item.Span.Start > symbol.DeclaringSpan.End && item.Span.Start < offset)) return null;
            if (cache.Aliases.TryGetValue(symbol.Id, out var alias)) return alias;

            // A simple, unmodified local alias can represent a namespace or a
            // first-class native function. A call result is not an alias.
            var declaration = TokenBefore(tokens, symbol.DeclaringSpan.Start + 1);
            if (declaration <= 0 || tokens[declaration - 1].Kind != LuaTokenKind.LocalKeyword ||
                declaration + 2 >= tokens.Length || tokens[declaration + 1].Kind != LuaTokenKind.Assign) return null;
            var end = declaration + 2;
            while (end + 2 < tokens.Length && tokens[end + 1].Kind == LuaTokenKind.Dot &&
                tokens[end + 2].Kind == LuaTokenKind.Identifier) end += 2;
            if (end + 1 >= tokens.Length || tokens[end + 1].Kind is LuaTokenKind.OpenParenthesis or
                LuaTokenKind.OpenBracket or LuaTokenKind.OpenBrace or LuaTokenKind.StringLiteral or LuaTokenKind.Colon)
            {
                return null;
            }

            return HostPath(analysis, tokens[end].Span.Start, depth + 1);
        }

        if (i < 2 || tokens[i - 1].Kind is not (LuaTokenKind.Dot or LuaTokenKind.Colon or LuaTokenKind.OpenBracket))
        {
            return null;
        }

        var name = token.Kind == LuaTokenKind.Identifier ? Slice(analysis.Document, token.Span) :
            cache.CodeAt(token.Span.Start)?.Name;
        return !string.IsNullOrEmpty(name) && HostPath(analysis, tokens[i - 2].Span.Start, depth + 1) is { } prefix
            ? prefix + "." + name : null;
    }

    private HostApiIndex.Symbol? HostSymbolAt(LanguageDocumentAnalysis analysis, int offset) =>
        workspace.HostApi is { } api && HostPath(analysis, offset) is { } path ? api.Find(path) : null;

    private static JsonObject HostHover(HostApiIndex.Symbol symbol, LanguageDocumentAnalysis analysis, int offset)
    {
        var signatures = symbol.Signature is LuaOverloadType overload ? overload.Signatures :
            [(LuaFunctionType)symbol.Signature];
        var lines = string.Join("\n", signatures.Select(signature => symbol.Path + FormatMemberSignature(signature)));
        var markdown = "```lua\n" + lines + "\n```";
        if (!string.IsNullOrWhiteSpace(symbol.Documentation)) markdown += "\n\n" + symbol.Documentation;
        var span = FindCodeReference(analysis, offset)?.Span ?? new TextSpan(offset, 0);
        return HoverResult(markdown, analysis.Document.ToRange(span));
    }

    private async Task<JsonArray> HostReferencesAsync(DocumentContext context, HostApiIndex.Symbol symbol,
        bool includeDeclaration, CancellationToken cancellationToken)
    {
        var hits = ImmutableArray.CreateBuilder<JsonObject>();
        if (includeDeclaration && workspace.HostApi is { } api) hits.Add(ExternalLocation(api.Definition(symbol)));
        var name = symbol.Path[(symbol.Path.LastIndexOf('.') + 1)..];
        var files = new HashSet<Uri> { context.Analysis.Document.Uri };
        if (workspace.GetSnapshot() is { } snapshot)
        {
            var candidates = symbol.Path.Contains('.', StringComparison.Ordinal)
                ? snapshot.FindMemberReferences(name).Select(static item => item.Module.Name)
                : snapshot.FindGlobalReferences(name).Select(static item => item.Module.Name);
            foreach (var module in candidates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (workspace.GetUri(module) is { } uri) files.Add(uri);
            }
        }

        foreach (var uri in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var analysis = uri == context.Analysis.Document.Uri ? context.Analysis :
                await workspace.GetAnalysisAsync(uri, cancellationToken).ConfigureAwait(false);
            if (analysis is null) continue;
            foreach (var item in analysis.Compilation.SemanticModel.UnifiedReferences)
            {
                if (item.Name == name && HostPath(analysis, item.Span.Start) == symbol.Path)
                {
                    hits.Add(Location(uri, analysis.Document.ToRange(item.Span)));
                }
            }
        }

        return LocationsToJsonArray(hits);
    }
}
