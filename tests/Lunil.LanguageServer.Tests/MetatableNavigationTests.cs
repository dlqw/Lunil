using System.Text.Json;
using System.Text.Json.Nodes;
using Lunil.LanguageServer;

namespace Lunil.LanguageServer.Tests;

public sealed class MetatableNavigationTests
{
    private static readonly Uri Document = new("file:///src/test.lua");

    private static JsonElement At(int line, int character) => JsonSerializer.SerializeToElement(new
    {
        textDocument = new { uri = Document.AbsoluteUri },
        position = new { line, character },
        context = new { includeDeclaration = true },
    });

    private static int Line(JsonNode? location) => location!["range"]!["start"]!["line"]!.GetValue<int>();

    [Theory]
    [InlineData("obj + 1", "__add", 4)]
    [InlineData("1 - obj", "__sub", 2)]
    [InlineData("-obj", "__unm", 0)]
    [InlineData("#obj", "__len", 0)]
    [InlineData("obj * 2", "__mul", 4)]
    [InlineData("obj / 2", "__div", 4)]
    [InlineData("obj // 2", "__idiv", 5)]
    [InlineData("obj % 2", "__mod", 4)]
    [InlineData("obj ^ 2", "__pow", 4)]
    [InlineData("obj & 1", "__band", 4)]
    [InlineData("obj | 1", "__bor", 4)]
    [InlineData("obj ~ 1", "__bxor", 4)]
    [InlineData("~obj", "__bnot", 0)]
    [InlineData("obj << 1", "__shl", 4)]
    [InlineData("obj >> 1", "__shr", 4)]
    [InlineData("obj .. 's'", "__concat", 4)]
    [InlineData("obj == other", "__eq", 4)]
    [InlineData("obj ~= other", "__eq", 5)]
    [InlineData("obj < other", "__lt", 4)]
    [InlineData("obj >= other", "__le", 4)]
    [InlineData("obj(3)", "__call", 3)]
    [InlineData("tostring(obj)", "__tostring", 4)]
    [InlineData("pairs(obj)", "__pairs", 2)]
    public async Task OperatorsAndImplicitCallsResolveToTheirHandler(string expression, string hook, int column)
    {
        using var workspace = new LanguageServerWorkspace();
        workspace.Initialize([]);
        workspace.Open(Document, 1, $"local mt = {{}}\nfunction mt.{hook}(a, b) return b end\n" +
            "local obj = setmetatable({}, mt)\nlocal other = setmetatable({}, mt)\nreturn " + expression);
        var service = new LuaLanguageService(workspace);
        var at = At(4, column + 7);
        var definition = await service.DefinitionAsync(at, false, CancellationToken.None);
        Assert.Equal(1, Line(definition));
        var hover = await service.HoverAsync(at, CancellationToken.None);
        Assert.Contains(hook, hover!.ToJsonString(), StringComparison.Ordinal);
        var uses = await service.ReferencesAsync(At(1, 13), CancellationToken.None);
        Assert.Contains(uses!.AsArray(), item => Line(item) == 4);
    }

    [Fact]
    public async Task LookupPreservesRawFieldsAndUsesSeparateReadAndWriteHandlers()
    {
        using var workspace = new LanguageServerWorkspace();
        workspace.Initialize([]);
        workspace.Open(Document, 1, """
            local mt = {}
            mt.__index = function(t, k) return 1 end
            mt.__newindex = function(t, k, value) end
            local obj = setmetatable({ own = 3 }, mt)
            local copy = obj
            copy.missing = 2
            local a = copy.missing
            local b = copy.own
            local c = rawget(obj, "own")
            local d = rawget(obj, "missing")
            """);
        var service = new LuaLanguageService(workspace);
        Assert.Equal(2, Line(await service.DefinitionAsync(At(5, 6), true, CancellationToken.None)));
        Assert.Equal(1, Line(await service.DefinitionAsync(At(6, 16), false, CancellationToken.None)));
        Assert.Equal(3, Line(await service.DefinitionAsync(At(7, 16), false, CancellationToken.None)));
        Assert.Equal(3, Line(await service.DefinitionAsync(At(8, 24), false, CancellationToken.None)));
        Assert.Null(await service.DefinitionAsync(At(9, 24), false, CancellationToken.None));
    }

    [Fact]
    public async Task ImportedIndexTablesExposeMethodsButNotMetatableInternals()
    {
        using var workspace = new LanguageServerWorkspace();
        workspace.Initialize([]);
        var prototype = new Uri("file:///src/prototype.lua");
        workspace.Open(prototype, 1, """
            local Methods = {}
            function Methods:run(arg) return arg end
            return { __index = Methods, secret = 1, __call = function(self, x) return x end }
            """);
        workspace.Open(Document, 1, """
            local mt = require("prototype")
            local obj = setmetatable({}, mt)
            local result = obj:run(1)
            local item = obj(1)
            return obj.
            """);
        await workspace.WaitForWorkspaceSettledAsync();
        var service = new LuaLanguageService(workspace);
        var target = await service.DefinitionAsync(At(2, 20), false, CancellationToken.None);
        Assert.Equal(prototype.AbsoluteUri, target!["uri"]!.GetValue<string>());
        Assert.Equal(1, Line(target));
        var completion = await service.CompletionAsync(At(4, 11), CancellationToken.None);
        var labels = completion!["items"]!.AsArray().Select(item => item!["label"]!.GetValue<string>()).ToArray();
        Assert.Contains("run", labels);
        Assert.DoesNotContain("secret", labels);
        Assert.DoesNotContain("__call", labels);
        var signature = await service.SignatureHelpAsync(At(3, 18), CancellationToken.None);
        Assert.Single(signature!["signatures"]![0]!["parameters"]!.AsArray());
        Assert.Contains("x:", signature.ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task SearchAndHighlightsTrackPrivateHandlersAndDiscardObsoleteRevisions()
    {
        using var workspace = new LanguageServerWorkspace();
        workspace.Initialize([]);
        workspace.Open(Document, 1, """
            -- function ignored.__add() end
            local mt = { __add = function(a,b) return a end }
            local obj = setmetatable({}, mt)
            return obj + 1
            """);
        var service = new LuaLanguageService(workspace);
        var match = Assert.Single(service.WorkspaceSymbols("__add").AsArray());
        Assert.Equal(1, Line(match!["location"]));
        var highlights = await service.DocumentHighlightsAsync(At(3, 11), CancellationToken.None);
        Assert.Equal(2, highlights.AsArray().Count);
        Assert.Equal(3, highlights[0]!["kind"]!.GetValue<int>());
        Assert.Equal(2, highlights[1]!["kind"]!.GetValue<int>());
        Assert.True(workspace.Change(Document, 2, [new LspTextChange(null, "local mt = {}\nmt.__")]));
        Assert.Empty(service.WorkspaceSymbols("__add").AsArray());
        var completions = await service.CompletionAsync(At(1, 5), CancellationToken.None);
        Assert.Contains(completions!["items"]!.AsArray(), item => item!["label"]!.GetValue<string>() == "__close");
        workspace.ConfigureLanguageVersion(Lunil.Core.LuaLanguageVersion.Lua51);
        completions = await service.CompletionAsync(At(1, 5), CancellationToken.None);
        Assert.DoesNotContain(completions!["items"]!.AsArray(), item => item!["label"]!.GetValue<string>() == "__close");
    }

    [Fact]
    public async Task ImportedMetatableHandlersIncludeConsumerOperatorsInReferenceSearch()
    {
        using var workspace = new LanguageServerWorkspace();
        workspace.Initialize([]);
        workspace.Open(Document, 1, """
            local mt = {}
            mt["__add"] = function(a, b) return a end
            return setmetatable({}, mt)
            """);
        var other = new Uri("file:///src/consumer.lua");
        workspace.Open(other, 1, "local obj = require('test')\nreturn obj + obj");
        await workspace.WaitForWorkspaceSettledAsync();
        var service = new LuaLanguageService(workspace);
        var references = await service.ReferencesAsync(At(1, 6), CancellationToken.None);
        Assert.Contains(references!.AsArray(), item => item!["uri"]!.GetValue<string>() == other.AbsoluteUri);
        Assert.Single(service.WorkspaceSymbols("__add").AsArray());
    }

    [Fact]
    public async Task AliasedBuiltinsAndMultipleReturnExpressionsPreserveHandlerLocations()
    {
        using var workspace = new LanguageServerWorkspace();
        workspace.Initialize([]);
        workspace.Open(Document, 1, """
            local attach = setmetatable
            local mt = { __metatable = false,
                         __eq = function(a,b) return true end,
                         __add = function(a,b) return a end }
            local x = attach({}, mt)
            return getmetatable(x), x + x, x == 1
            """);
        var service = new LuaLanguageService(workspace);
        Assert.Equal(1, Line(await service.DefinitionAsync(At(5, 9), false, CancellationToken.None)));
        Assert.Equal(3, Line(await service.DefinitionAsync(At(5, 26), false, CancellationToken.None)));
        Assert.Null(await service.DefinitionAsync(At(5, 33), false, CancellationToken.None));
    }

    [Fact]
    public async Task DelegatedMethodReferencesFollowIntermediateModuleExports()
    {
        using var workspace = new LanguageServerWorkspace();
        workspace.Initialize([]);
        workspace.Open(Document, 1, """
            local methods = {}
            function methods:run() end
            return setmetatable({}, { __index = methods })
            """);
        workspace.Open(new Uri("file:///src/wrapper.lua"), 1, "local m = require('test')\nreturn m");
        var consumer = new Uri("file:///src/consumer.lua");
        workspace.Open(consumer, 1, "local obj = require('wrapper')\nobj:run()");
        await workspace.WaitForWorkspaceSettledAsync();
        var service = new LuaLanguageService(workspace);
        var request = JsonSerializer.SerializeToElement(new
        {
            textDocument = new { uri = consumer.AbsoluteUri },
            position = new { line = 1, character = 5 },
        });
        var target = await service.DefinitionAsync(request, true, CancellationToken.None);
        Assert.Equal(Document.AbsoluteUri, target!["uri"]!.GetValue<string>());
        Assert.Equal(1, Line(target));
        var references = await service.ReferencesAsync(At(1, 18), CancellationToken.None);
        Assert.Contains(references!.AsArray(), item => item!["uri"]!.GetValue<string>() == consumer.AbsoluteUri);
    }

    [Fact]
    public async Task InheritanceCyclesAndShadowedSetmetatableDoNotCreateFalseTargets()
    {
        using var workspace = new LanguageServerWorkspace();
        workspace.Initialize([]);
        workspace.Open(Document, 1, """
            local a, b = {}, {}
            setmetatable(a, { __index = b })
            setmetatable(b, { __index = a })
            local unknown = a.unknown
            local setmetatable = function() return {} end
            local x = setmetatable({}, {__add = function() end})
            return x + 1
            """);
        var service = new LuaLanguageService(workspace);
        Assert.Null(await service.DefinitionAsync(At(3, 20), false, CancellationToken.None));
        Assert.Null(await service.DefinitionAsync(At(6, 9), false, CancellationToken.None));
    }
}
