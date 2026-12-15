using System.Text.Json;
using System.Text.Json.Nodes;
using Lunil.LanguageServer;

namespace Lunil.LanguageServer.Tests;

public sealed class HostApiNavigationTests
{
    private static readonly Uri Document = new("untitled:api.lua");
    private static JsonElement At(int line, int character) => JsonSerializer.SerializeToElement(new
    {
        textDocument = new { uri = Document.AbsoluteUri },
        position = new { line, character },
        context = new { includeDeclaration = true },
    });

    private const string Contract = """
        {
          "schemaVersion": 1, "contractId": "engine",
          "modules": { "engine": { "kind": "Table" } },
          "functions": {
            "engine.world.spawn": {
              "path": "engine.world.spawn",
              "documentation": "Create an entity",
              "parameters": [{ "name": "kind", "type": { "kind": "String" } }],
              "overloads": [ { "parameters": [
                { "name": "kind", "type": { "kind": "String" } },
                { "name": "id", "type": { "kind": "Integer" } }
              ] } ],
              "source": { "uri": "api.hpp", "line": 5, "column": 7,
                          "implementationUri": "api.cpp", "implementationLine": 31, "implementationColumn": 2 }
            }
          }
        }
        """;

    [Fact]
    public async Task DeclarationsAndImplementationsFollowNamespacesAndLocalAliasesWithoutCalls()
    {
        using var workspace = new LanguageServerWorkspace();
        workspace.Initialize([]);
        workspace.ConfigureHostContract(Contract, null);
        workspace.Open(Document, 1, """
            local api = engine.world
            local create = api.spawn
            local fromModule = require("engine")
            local value = fromModule.world.spawn
            local object = api.spawn("a", 2)
            local engine = {}
            return engine.world.spawn
            """);
        var service = new LuaLanguageService(workspace);
        var def = await service.DefinitionAsync(At(1, 21), false, CancellationToken.None);
        Assert.EndsWith("api.hpp", def!["uri"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal(4, def["range"]!["start"]!["line"]!.GetValue<int>());
        var impl = await service.DefinitionAsync(At(3, 33), true, CancellationToken.None);
        Assert.EndsWith("api.cpp", impl!["uri"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal(30, impl["range"]!["start"]!["line"]!.GetValue<int>());
        Assert.Equal(1, impl["range"]!["start"]!["character"]!.GetValue<int>());
        var shadowed = await service.DefinitionAsync(At(6, 21), true, CancellationToken.None);
        Assert.DoesNotContain("api.cpp", shadowed?.ToJsonString() ?? "", StringComparison.Ordinal);
        var help = await service.SignatureHelpAsync(At(4, 30), CancellationToken.None);
        Assert.Equal(2, help!["signatures"]!.AsArray().Count);
        Assert.Equal(1, help["activeSignature"]!.GetValue<int>());
        var hover = await service.HoverAsync(At(4, 22), CancellationToken.None);
        Assert.Contains("Create an entity", hover!.ToJsonString(), StringComparison.Ordinal);
        var references = await service.ReferencesAsync(At(1, 21), CancellationToken.None);
        Assert.Equal(4, references!.AsArray().Count);
        var symbol = Assert.Single(service.WorkspaceSymbols("world.spawn").AsArray());
        Assert.Equal("engine.world.spawn", symbol!["name"]!.GetValue<string>());
    }

    [Fact]
    public async Task ImportedHostFunctionValuesPreserveCallFactsAndRespectShadowing()
    {
        using var workspace = new LanguageServerWorkspace();
        workspace.Initialize([]);
        workspace.ConfigureHostContract(Contract, null);
        workspace.Open(Document, 1, """
            local engine = require("engine")
            local spawn = engine.world.spawn
            spawn("a", 2)
            local spawn = function() end
            spawn()
            """);
        var analysis = await workspace.GetAnalysisAsync(Document, CancellationToken.None);
        Assert.Equal("engine.world.spawn", Assert.Single(analysis!.Compilation.Analysis.HostEffects).FunctionPath);
    }

    [Fact]
    public async Task IndependentManifestsReloadAtomicallyAndPreserveTheirOwnSourceRoots()
    {
        var root = Directory.CreateTempSubdirectory("lunil-host-index-");
        try
        {
            var cpp = Path.Combine(root.FullName, "native.json");
            var cs = Path.Combine(root.CreateSubdirectory("managed").FullName, "engine.json");
            File.WriteAllText(cpp, Contract);
            const string managed = """
                {"schemaVersion":1,"contractId":"managed","functions":{"CS.log":{"path":"CS.log","source":{"uri":"Logger.cs"}}}}
                """;
            File.WriteAllText(cs, managed);
            using var workspace = new LanguageServerWorkspace();
            workspace.Initialize([]);
            workspace.ConfigureHostContract(null, cpp, [cs]);
            var service = new LuaLanguageService(workspace);
            workspace.Open(Document, 1, "CS.log(1)");
            var target = await service.DefinitionAsync(At(0, 4), true, CancellationToken.None);
            Assert.EndsWith("managed/Logger.cs", target!["uri"]!.GetValue<string>(), StringComparison.Ordinal);
            File.WriteAllText(cs, "{");
            Assert.ThrowsAny<JsonException>(() => workspace.ConfigureHostContract(null, cpp, [cs]));
            Assert.NotNull(workspace.HostApi?.Find("CS.log"));
            File.WriteAllText(cs, managed.Replace("CS.log", "CS.warn", StringComparison.Ordinal));
            workspace.ConfigureHostContract(null, cpp, [cs]);
            Assert.NotNull(workspace.HostApi?.Find("engine.world.spawn"));
            Assert.Null(workspace.HostApi?.Find("CS.log"));
            Assert.NotNull(workspace.HostApi?.Find("CS.warn"));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task LargeNamespacesRefineCompletionAsThePrefixChanges()
    {
        using var workspace = new LanguageServerWorkspace();
        workspace.Initialize([]);
        var functions = new JsonObject();
        for (var i = 0; i < 1000; i++)
        {
            var path = FormattableString.Invariant($"engine.action{i:D4}");
            functions[path] = new JsonObject { ["path"] = path };
        }

        workspace.ConfigureHostContract(new JsonObject { ["schemaVersion"] = 1, ["contractId"] = "test", ["functions"] = functions }.ToJsonString(), null);
        workspace.Open(Document, 1, "return engine.action099");
        var service = new LuaLanguageService(workspace);
        var initial = await service.CompletionAsync(At(0, 14), CancellationToken.None);
        Assert.True(initial!["isIncomplete"]!.GetValue<bool>());
        Assert.Equal(256, initial["items"]!.AsArray().Count);
        var filtered = await service.CompletionAsync(At(0, 23), CancellationToken.None);
        Assert.Equal(10, filtered!["items"]!.AsArray().Count);
        var symbol = Assert.Single(service.WorkspaceSymbols("engine.action0999", 1).AsArray());
        Assert.Equal("lunil-host:/contract.lua", symbol!["location"]!["uri"]!.GetValue<string>());
    }
}
