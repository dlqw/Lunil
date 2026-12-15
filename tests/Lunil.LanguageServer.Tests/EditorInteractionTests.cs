using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Lunil.Core;
using Lunil.LanguageServer;

namespace Lunil.LanguageServer.Tests;

public sealed class EditorInteractionTests
{
    private static readonly Uri DocumentUri = new("untitled:editing.lua");

    private static JsonElement At(int line, int character) => JsonSerializer.SerializeToElement(new
    {
        textDocument = new { uri = DocumentUri.AbsoluteUri },
        position = new { line, character },
    });

    private static async Task<JsonArray> CompleteAsync(LanguageServerWorkspace workspace, string text)
    {
        var caret = text.IndexOf('|', StringComparison.Ordinal);
        var before = text[..caret].Split('\n');
        workspace.Open(DocumentUri, 1, text.Remove(caret, 1));
        var result = await new LuaLanguageService(workspace).CompletionAsync(
            At(before.Length - 1, before[^1].Length), CancellationToken.None);
        return result!["items"]!.AsArray();
    }

    private static string[] Labels(JsonArray items) =>
        [.. items.Select(item => item!["label"]!.GetValue<string>())];

    [Fact]
    public async Task SearchRanksExactMatchesBeforePrefixesAndRefreshesAfterEdits()
    {
        using var workspace = new LanguageServerWorkspace();
        workspace.Initialize([]);
        var uri = new Uri("file:///scripts/rank.lua");
        workspace.Open(uri, 1, "local M = {}\nfunction M.findAll() end\nfunction M.find() end\nreturn M");
        await workspace.ReindexNowAsync(CancellationToken.None);
        var service = new LuaLanguageService(workspace);
        var match = Assert.Single(service.WorkspaceSymbols("find", 1).AsArray());
        Assert.Equal("find", match!["name"]!.GetValue<string>());
        Assert.Single(service.WorkspaceSymbols("fdA", 1).AsArray());
        Assert.Empty(service.WorkspaceSymbols("find", 0).AsArray());

        Assert.True(workspace.Change(uri, 2, [new LspTextChange(null, "local M = {}\nfunction M.next() end\nreturn M")]));
        await workspace.ReindexNowAsync(CancellationToken.None);
        Assert.Empty(service.WorkspaceSymbols("find").AsArray());
        Assert.Single(service.WorkspaceSymbols("next", 1).AsArray());
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        Assert.Throws<OperationCanceledException>(() => service.WorkspaceSymbols("next", 1, canceled.Token));
    }

    [Fact]
    public async Task CompletionRespectsScopeOrderAndBuiltins()
    {
        using var workspace = new LanguageServerWorkspace();
        workspace.Initialize([]);
        var labels = Labels(await CompleteAsync(workspace, """
            local outer = 1
            do
              local hidden = 1
            end
            local function run(arg)
              local inside = 2
              return |
            end
            local later = 3
            """));
        Assert.Contains("outer", labels);
        Assert.Contains("arg", labels);
        Assert.Contains("inside", labels);
        Assert.Contains("run", labels);
        Assert.Contains("math", labels);
        Assert.Contains("print", labels);
        Assert.DoesNotContain("hidden", labels);
        Assert.DoesNotContain("later", labels);
    }

    [Theory]
    [InlineData("local math = { custom = 1 }\nreturn math.|", "custom", "sqrt")]
    [InlineData("local value = { nested = { item = 1 } }\nreturn value.nested.|", "item", "nested")]
    [InlineData("local value = { field = 1, run = function() end }\nvalue:|", "run", "field")]
    [InlineData("---@pa|", "param", "print")]
    [InlineData("---@type |", "number", "print")]
    public async Task ContextualCompletionUsesTheActualReceiverOrAnnotation(string source, string expected, string excluded)
    {
        using var workspace = new LanguageServerWorkspace();
        workspace.Initialize([]);
        var items = Labels(await CompleteAsync(workspace, source));
        Assert.Contains(expected, items);
        Assert.DoesNotContain(excluded, items);
    }

    [Theory]
    [InlineData("-- string.|")]
    [InlineData("--[=[require('foo|')]=]")]
    [InlineData("local s = 'math.|'")]
    [InlineData("local s = [[source|]]")]
    public async Task NonCodeTextDoesNotSuggestIdentifiers(string text)
    {
        using var workspace = new LanguageServerWorkspace();
        workspace.Initialize([]);
        Assert.Empty(await CompleteAsync(workspace, text));
    }

    [Fact]
    public async Task RequireCompletionIncludesLoadedFilesBeforeInitialIndexPublication()
    {
        using var workspace = new LanguageServerWorkspace();
        const string source = "local x = require('ut";
        workspace.LoadDocumentsForScale([
            new LspTextDocument(new Uri("file:///src/util.lua"), 1, "return {}"),
            new LspTextDocument(DocumentUri, 1, source),
        ]);

        Assert.Null(workspace.GetSnapshot());
        var result = await new LuaLanguageService(workspace).CompletionAsync(At(0, source.Length), CancellationToken.None);
        var item = Assert.Single(result!["items"]!.AsArray());
        Assert.Equal("util", item!["label"]!.GetValue<string>());
        Assert.Equal("util", item["textEdit"]!["newText"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("local x = require 'lib/u|til'", "lib/util", 19)]
    [InlineData("local x = require(\"lib.u|til\")", "lib.util", 19)]
    [InlineData("local x = require(\"lib.u|", "lib.util", 19)]
    public async Task RequireReplacesTheWholePathWithoutDuplicatingThePrefix(string source, string label, int start)
    {
        using var workspace = new LanguageServerWorkspace();
        workspace.Initialize([new Uri("file:///src/")]);
        workspace.ConfigureRequireSearchPaths(["scripts"]);
        workspace.Open(new Uri("file:///src/scripts/lib/util.lua"), 1, "return {}");
        workspace.Open(DocumentUri, 1, source.Replace("|", "", StringComparison.Ordinal));
        await workspace.WaitForWorkspaceSettledAsync();
        var result = await new LuaLanguageService(workspace).CompletionAsync(
            At(0, source.IndexOf('|', StringComparison.Ordinal)), CancellationToken.None);
        var item = Assert.Single(result!["items"]!.AsArray());
        Assert.Equal(label, item!["label"]!.GetValue<string>());
        var edit = item["textEdit"]!;
        Assert.Equal(label, edit["newText"]!.GetValue<string>());
        Assert.Equal(start, edit["range"]!["start"]!["character"]!.GetValue<int>());
        Assert.Equal(start + (source.EndsWith('|') ? 5 : 8), edit["range"]!["end"]!["character"]!.GetValue<int>());
    }

    [Theory]
    [InlineData("string.sub('a,b', math.min(1, 2), |)", "string.sub", 2)]
    [InlineData("string.sub('a,b', |)", "string.sub", 1)]
    [InlineData("local function f(a,b,c) end\nf({1, 2}, -- comment,\n  |)", "f", 1)]
    [InlineData("local function f(a,b,c) end\nf(1, f('x,y', 2, |), 2)", "f", 2)]
    [InlineData("local function f(a,b,c) end\nf('x,y', |", "f", 1)]
    public async Task SignatureHelpCountsOnlyDirectArguments(string text, string name, int active)
    {
        using var workspace = new LanguageServerWorkspace();
        workspace.Initialize([]);
        var caret = text.IndexOf('|', StringComparison.Ordinal);
        var before = text[..caret].Split('\n');
        workspace.Open(DocumentUri, 1, text.Remove(caret, 1));
        var result = await new LuaLanguageService(workspace).SignatureHelpAsync(
            At(before.Length - 1, before[^1].Length), CancellationToken.None);
        Assert.NotNull(result);
        Assert.Equal(active, result["activeParameter"]!.GetValue<int>());
        var signature = result["signatures"]![0]!;
        Assert.StartsWith(name + "(", signature["label"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal(3, signature["parameters"]!.AsArray().Count);
    }

    [Fact]
    public async Task VersionChangesUpdateKeywordsAndCompilerWithoutRestart()
    {
        using var workspace = new LanguageServerWorkspace();
        workspace.Initialize([]);
        workspace.ConfigureLanguageVersion(LuaLanguageVersion.Lua51);
        Assert.DoesNotContain("goto", Labels(await CompleteAsync(workspace, "return |")));
        workspace.ConfigureLanguageVersion(LuaLanguageVersion.Lua55);
        var items = Labels(await CompleteAsync(workspace, "return |"));
        Assert.Contains("global", items);
        Assert.Contains("goto", items);
        var analysis = await workspace.GetAnalysisAsync(DocumentUri, CancellationToken.None);
        Assert.Equal(LuaLanguageVersion.Lua55, analysis!.Compilation.LanguageVersion);
    }

    [Fact]
    public async Task ReadersShareAnAnalysisAndSaveDoesNotConsumeTheNextVersion()
    {
        using var workspace = new LanguageServerWorkspace();
        workspace.Initialize([]);
        workspace.Open(DocumentUri, 1, "return 0");
        await workspace.WaitForWorkspaceSettledAsync();
        workspace.Save(DocumentUri, "return 1");
        Assert.True(workspace.Change(DocumentUri, 2, [new LspTextChange(null, "return 2")]));
        var results = await Task.WhenAll(Enumerable.Range(0, 12)
            .Select(_ => workspace.GetAnalysisAsync(DocumentUri, CancellationToken.None)));
        Assert.Equal("return 2", results[0]!.Document.Text);
        Assert.All(results, item => Assert.Same(results[0], item));
        Assert.False(workspace.Change(DocumentUri, 2, [new LspTextChange(null, "return 3")]));
    }

    [Fact]
    public async Task InlayHintsRespectTheVisibleRange()
    {
        using var workspace = new LanguageServerWorkspace();
        workspace.Initialize([]);
        workspace.Open(DocumentUri, 1, "local x = 1\nlocal y = 2\nlocal z = 3\n");
        var result = await new LuaLanguageService(workspace).InlayHintsAsync(JsonSerializer.SerializeToElement(new
        {
            textDocument = new { uri = DocumentUri.AbsoluteUri },
            range = new { start = new { line = 1, character = 0 }, end = new { line = 2, character = 0 } },
        }), CancellationToken.None);
        Assert.Equal(1, Assert.Single(result!.AsArray())!["position"]!["line"]!.GetValue<int>());
    }

    [Fact]
    public void UnicodeAndMixedLineEndingsRoundTripAtEveryScalarBoundary()
    {
        const string text = "😀\r\n漢\né\r🪐\nend";
        var document = new LspTextDocument(DocumentUri, 1, text);
        var offset = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if (rune.Value != '\n' || document.Utf8.Span[offset - 1] != '\r')
            {
                Assert.Equal(offset, document.ToByteOffset(document.ToPosition(offset)));
            }

            offset += rune.Utf8SequenceLength;
        }

        Assert.Equal(text.Length, document.ToCharOffset(new LspPosition(4, int.MaxValue)));
        Assert.Equal(new LspPosition(0, 2), document.ToPosition(5));
    }

    [Fact]
    public async Task DeltasReconstructTheNewTokensWithoutResendingUnchangedLines()
    {
        using var workspace = new LanguageServerWorkspace();
        workspace.Initialize([]);
        const string source = "local value = 1\nprint(value)\nprint(value)\nprint(value)\n";
        workspace.Open(DocumentUri, 1, source);
        var service = new LuaLanguageService(workspace);
        var first = await service.SemanticTokensAsync(At(0, 0), false, CancellationToken.None);
        var oldData = first!["data"]!.Deserialize<List<int>>()!;
        workspace.Change(DocumentUri, 2, [new LspTextChange(
            new LspRange(new LspPosition(2, 6), new LspPosition(2, 11)), "unknown")]);
        var delta = await service.SemanticTokensAsync(JsonSerializer.SerializeToElement(new
        {
            textDocument = new { uri = DocumentUri.AbsoluteUri },
            previousResultId = first["resultId"]!.GetValue<string>(),
        }), true, CancellationToken.None);
        var edit = Assert.Single(delta!["edits"]!.AsArray())!;
        var start = edit["start"]!.GetValue<int>();
        var delete = edit["deleteCount"]!.GetValue<int>();
        Assert.True(start > 0 && start + delete < oldData.Count);
        oldData.RemoveRange(start, delete);
        oldData.InsertRange(start, edit["data"]!.Deserialize<int[]>()!);
        var updated = await service.SemanticTokensAsync(At(0, 0), false, CancellationToken.None);
        Assert.Equal(updated!["data"]!.Deserialize<int[]>(), oldData);
    }

    [Fact]
    public async Task FoldingAndSelectionsFollowRealSyntaxAndIgnoreQuotedKeywords()
    {
        using var workspace = new LanguageServerWorkspace();
        workspace.Initialize([]);
        workspace.Open(DocumentUri, 1, """
            --[[
            function pretend()
            ]]
            local t = {
              message = "end"
            }
            if t then
              print(t.message)
            elseif false then
              print("do")
            end
            """);
        var service = new LuaLanguageService(workspace);
        var folds = (await service.FoldingRangesAsync(DocumentUri, CancellationToken.None)).AsArray();
        Assert.Equal([0, 3, 6], folds.Select(fold => fold!["startLine"]!.GetValue<int>()));
        Assert.Equal([2, 5, 10], folds.Select(fold => fold!["endLine"]!.GetValue<int>()));
        var selections = await service.SelectionRangesAsync(JsonSerializer.SerializeToElement(new
        {
            textDocument = new { uri = DocumentUri.AbsoluteUri },
            positions = new[] { new { line = 7, character = 12 } },
        }), CancellationToken.None);
        var selected = Assert.Single(selections.AsArray())!;
        Assert.Equal(10, selected["range"]!["start"]!["character"]!.GetValue<int>());
        Assert.Equal(8, selected["parent"]!["range"]!["start"]!["character"]!.GetValue<int>());
    }

    [Fact]
    public async Task HighlightingExcludesShadowedDeclarationsAndDistinguishesWrites()
    {
        using var workspace = new LanguageServerWorkspace();
        workspace.Initialize([]);
        workspace.Open(DocumentUri, 1, "local x = 1\ndo local x = 2 print(x) end\nx = x + 1");
        var highlights = await new LuaLanguageService(workspace).DocumentHighlightsAsync(At(2, 0), CancellationToken.None);
        Assert.Equal([3, 3, 2], highlights.AsArray().Select(item => item!["kind"]!.GetValue<int>()));
    }

    [Fact]
    public void SuppressionFixesPreserveIndentationAndIgnoreUnrelatedDiagnostics()
    {
        using var workspace = new LanguageServerWorkspace();
        workspace.Initialize([]);
        workspace.Open(DocumentUri, 1, "do\r\n  print(x)\r\nend");
        var service = new LuaLanguageService(workspace);
        var range = new { start = new { line = 1, character = 2 }, end = new { line = 1, character = 5 } };
        var diagnostics = new[]
        {
            new { range, code = "LUA6001", source = "lunil", data = new { phase = "Analysis" } },
            new { range, code = "LUA6001", source = "lunil", data = new { phase = "Analysis" } },
            new { range, code = "LUA6002", source = "other", data = new { phase = "Analysis" } },
            new { range, code = "LUA1001", source = "lunil", data = new { phase = "Parsing" } },
        };
        var actions = service.CodeActions(JsonSerializer.SerializeToElement(new
        {
            textDocument = new { uri = DocumentUri.AbsoluteUri },
            context = new { diagnostics },
        }));
        var action = Assert.Single(actions.AsArray())!;
        Assert.Equal("  ---@diagnostic disable-next-line: LUA6001\r\n",
            action["edit"]!["changes"]![DocumentUri.AbsoluteUri]![0]!["newText"]!.GetValue<string>());
    }

    [Fact]
    public async Task SuppressedDiagnosticsRefreshAndUnchangedSettingsPreserveTheIndex()
    {
        using var workspace = new LanguageServerWorkspace();
        workspace.Initialize([]);
        workspace.Open(DocumentUri, 1, "local x = )");
        await workspace.WaitForWorkspaceSettledAsync();
        var original = workspace.GetSnapshot();
        Assert.NotNull(original);
        workspace.ConfigureHostContract("", "");
        workspace.ConfigureRequireSearchPaths([]);
        workspace.UpdateSuppressedDiagnosticCodes([]);
        Assert.Same(original, workspace.GetSnapshot());

        var analysis = await workspace.GetAnalysisAsync(DocumentUri, CancellationToken.None);
        var codes = analysis!.Compilation.Diagnostics.Select(static item => item.Code).Distinct().ToArray();
        Assert.NotEmpty(codes);
        var suppressed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var restored = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var restoring = false;
        workspace.DiagnosticsPublished = (_, _, diagnostics) =>
        {
            if (diagnostics.Count == 0) suppressed.TrySetResult();
            if (restoring && diagnostics.Count > 0) restored.TrySetResult();
            return Task.CompletedTask;
        };
        workspace.UpdateSuppressedDiagnosticCodes(codes);
        await suppressed.Task.WaitAsync(TimeSpan.FromSeconds(20));
        restoring = true;
        workspace.UpdateSuppressedDiagnosticCodes([]);
        await restored.Task.WaitAsync(TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task ExistingWaiterFollowsAnIndexReplacedWhileDebouncing()
    {
        using var workspace = new LanguageServerWorkspace();
        workspace.Initialize([]);
        workspace.Open(DocumentUri, 1, "return 1");
        var waiting = workspace.WaitForScheduledIndexAsync();
        Assert.True(workspace.Change(DocumentUri, 2, [new LspTextChange(null, "return 2")]));
        await waiting.WaitAsync(TimeSpan.FromSeconds(20));

        var snapshot = workspace.GetCurrentSnapshot();
        Assert.NotNull(snapshot);
        Assert.Single(snapshot.Modules);
    }

    [Fact]
    public async Task EditBurstsPublishTheFinalVersionAndSupersededRoundsSettle()
    {
        using var workspace = new LanguageServerWorkspace();
        workspace.Initialize([]);
        workspace.Open(DocumentUri, 1, "return 1");
        await workspace.WaitForWorkspaceSettledAsync();
        var final = new TaskCompletionSource<JsonArray>(TaskCreationOptions.RunContinuationsAsynchronously);
        workspace.DiagnosticsPublished = (_, version, diagnostics) =>
        {
            if (version == 81) final.TrySetResult(diagnostics);
            return Task.CompletedTask;
        };

        for (var version = 2; version <= 81; version++)
        {
            Assert.True(workspace.Change(DocumentUri, version,
                [new LspTextChange(null, version == 81 ? "return 81" : "return )")]));
        }

        await workspace.WaitForWorkspaceSettledAsync();
        Assert.Empty(await final.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        var result = await workspace.GetAnalysisAsync(DocumentUri, CancellationToken.None);
        Assert.Equal(81, result!.Document.Version);
        Assert.Equal("return 81", result.Document.Text);
        Assert.NotNull(workspace.GetCurrentSnapshot());
    }
}
