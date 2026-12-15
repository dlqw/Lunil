using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Lunil.Analysis;

namespace Lunil.LanguageServer;

/// <summary>One immutable generation of all declared native bindings. No host code is loaded.</summary>
internal sealed class HostApiIndex
{
    internal sealed record Symbol(string Path, LuaType Signature, LuaHostSourceLocation? Declaration,
        LuaHostSourceLocation? Implementation, string? Documentation);

    private readonly Dictionary<string, Symbol> _symbols = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SortedSet<string>> _children = new(StringComparer.Ordinal);

    internal LuaHostAnalysisContract Contract { get; }
    internal string Fingerprint { get; }
    internal IEnumerable<Symbol> Symbols => _symbols.Values;

    private readonly Lazy<(string Text, Dictionary<string, int> Lines)> _stub;
    internal string Stub => _stub.Value.Text;

    internal LuaHostSourceLocation Definition(Symbol symbol) => symbol.Declaration ?? new LuaHostSourceLocation
    {
        Uri = "lunil-host:/contract.lua",
        Line = _stub.Value.Lines.GetValueOrDefault(symbol.Path) + 1,
        Column = "function ".Length + 1,
    };
    internal Symbol? Find(string path) => _symbols.GetValueOrDefault(path);
    internal SortedSet<string>? Members(string path) => _children.GetValueOrDefault(path);

    internal static HostApiIndex? Load(string? json, string? path, IEnumerable<string>? paths, string root,
        string? previousFingerprint, out bool unchanged)
    {
        var inputs = new List<(string Directory, string Json)>();
        if (!string.IsNullOrWhiteSpace(json))
        {
            inputs.Add((root, json));
        }
        else
        {
            var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            foreach (var entry in (paths ?? []).Prepend(path))
            {
                if (string.IsNullOrWhiteSpace(entry)) continue;
                var full = Path.GetFullPath(entry.Replace("${workspaceFolder}", root, StringComparison.Ordinal), root);
                if (seen.Add(full)) inputs.Add((Path.GetDirectoryName(full)!, File.ReadAllText(full)));
            }
        }

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var (directory, content) in inputs)
        {
            hash.AppendData(Encoding.UTF8.GetBytes(directory));
            hash.AppendData([0]);
            hash.AppendData(Encoding.UTF8.GetBytes(content));
            hash.AppendData([0]);
        }

        var fingerprint = inputs.Count == 0 ? null : Convert.ToHexStringLower(hash.GetHashAndReset());
        unchanged = previousFingerprint == fingerprint;
        return unchanged || fingerprint is null ? null : new HostApiIndex(inputs, fingerprint);
    }

    private HostApiIndex(List<(string Directory, string Json)> inputs, string fingerprint)
    {
        Fingerprint = fingerprint;
        var declarations = new Dictionary<string, (LuaHostSourceLocation? Implementation, string? Doc)>(StringComparer.Ordinal);
        LuaHostContractBuilder? builder = null;
        foreach (var (directory, json) in inputs)
        {
            var contract = ParseManifest(json);
            builder ??= new LuaHostContractBuilder(inputs.Count == 1 ? contract.ContractId : "workspace");
            foreach (var (key, value) in contract.Globals) builder.AddGlobal(key, value);
            foreach (var (key, value) in contract.Modules) builder.AddModule(key, value);
            using var metadata = JsonDocument.Parse(json);
            if (!metadata.RootElement.TryGetProperty("functions", out var functions)) continue;
            foreach (var pair in functions.EnumerateObject())
            {
                var function = contract.Functions[pair.Name];
                LuaHostSourceLocation? implementation = null;
                if (function.Source is { } source)
                {
                    var encoded = pair.Value.GetProperty("source");
                    var location = source with
                    {
                        Uri = Resolve(directory, source.Uri),
                        ImplementationUri = source.ImplementationUri is { Length: > 0 } uri ? Resolve(directory, uri) : null,
                    };
                    if (location.ImplementationUri is { } target)
                    {
                        implementation = location with
                        {
                            Uri = target,
                            Line = Coordinate(encoded, "implementationLine", location.Line),
                            Column = Coordinate(encoded, "implementationColumn", location.Column),
                        };
                    }

                    function = function with { Source = location };
                }

                var doc = pair.Value.TryGetProperty("documentation", out var text) ? text.GetString() : null;
                declarations.TryAdd(pair.Name, (implementation, doc));
                builder.AddFunction(function);
            }
        }

        Contract = builder!.Build();
        _stub = new(() =>
        {
            var text = Contract.ToLuaStub();
            var lines = new Dictionary<string, int>(StringComparer.Ordinal);
            var line = 0;
            foreach (var value in text.AsSpan().EnumerateLines())
            {
                if (value.StartsWith("function ", StringComparison.Ordinal) && value.IndexOf('(') is > 9 and var end)
                {
                    lines[value[9..end].ToString()] = line;
                }

                line++;
            }

            return (text, lines);
        });
        foreach (var (path, function) in Contract.Functions)
        {
            var signatures = ImmutableArray.CreateBuilder<LuaFunctionType>();
            signatures.Add(Signature(function.Parameters, function.Returns, function.HasVariadicParameters, function.HasVariadicReturns));
            foreach (var overload in function.Overloads)
            {
                signatures.Add(Signature(overload.Parameters, overload.Returns,
                    overload.HasVariadicParameters, overload.HasVariadicReturns));
            }

            var (implementation, doc) = declarations[path];
            _symbols.Add(path, new Symbol(path, signatures.Count == 1 ? signatures[0] :
                new LuaOverloadType(signatures.ToImmutable()), function.Source, implementation, doc));
            var parent = "";
            foreach (var part in path.Split('.'))
            {
                if (!_children.TryGetValue(parent, out var members))
                {
                    _children[parent] = members = new SortedSet<string>(StringComparer.Ordinal);
                }

                members.Add(part);
                parent = parent.Length == 0 ? part : parent + "." + part;
            }
        }
    }

    // Generated manifests already contain every collection. Hand-authored or
    // sparse native manifests may omit empty arrays and maps. Explicit null and
    // invalid values must still fail contract validation.
    private static LuaHostAnalysisContract ParseManifest(string json)
    {
        try
        {
            return LuaHostAnalysisContract.ParseJson(json);
        }
        catch (Exception error) when (error is ArgumentNullException or InvalidOperationException or NullReferenceException)
        {
            var root = JsonNode.Parse(json)?.AsObject() ?? throw new JsonException("Empty host manifest.");
            foreach (var key in new[] { "globals", "modules", "functions" })
            {
                if (!root.ContainsKey(key)) root.Add(key, new JsonObject());
                foreach (var pair in root[key]?.AsObject() ?? throw new JsonException("Expected a host map."))
                {
                    var node = pair.Value?.AsObject() ?? throw new JsonException("Empty host entry.");
                    if (key != "functions")
                    {
                        FillType(node);
                        continue;
                    }

                    FillSignature(node);
                    if (!node.ContainsKey("overloads")) node.Add("overloads", new JsonArray());
                    foreach (var overload in node["overloads"]?.AsArray() ?? throw new JsonException("Invalid overloads."))
                    {
                        FillSignature(overload?.AsObject() ?? throw new JsonException("Missing overload."));
                    }

                    if (node["source"] is JsonObject source)
                    {
                        if (!source.ContainsKey("line")) source.Add("line", 1);
                        if (!source.ContainsKey("column")) source.Add("column", 1);
                    }

                    if (node["persistence"]?["valueType"] is JsonObject value) FillType(value);
                }
            }

            try
            {
                return LuaHostAnalysisContract.ParseJson(root.ToJsonString());
            }
            catch (NullReferenceException exception)
            {
                throw new JsonException("Invalid collection in host manifest.", exception);
            }
        }

        static void FillType(JsonObject node)
        {
            if (!node.ContainsKey("fields")) node.Add("fields", new JsonObject());
            foreach (var field in node["fields"]?.AsObject() ?? throw new JsonException("Expected a field map."))
            {
                FillType(field.Value?.AsObject() ?? throw new JsonException("Missing field type."));
            }

            FillSignature(node);
        }

        static void FillSignature(JsonObject node)
        {
            if (!node.ContainsKey("parameters")) node.Add("parameters", new JsonArray());
            if (!node.ContainsKey("returns")) node.Add("returns", new JsonArray());
            foreach (var parameter in node["parameters"]?.AsArray() ?? throw new JsonException("Invalid parameters."))
            {
                FillType(parameter?["type"]?.AsObject() ?? throw new JsonException("Missing parameter type."));
            }

            foreach (var result in node["returns"]?.AsArray() ?? throw new JsonException("Invalid returns."))
            {
                FillType(result?.AsObject() ?? throw new JsonException("Missing return type."));
            }
        }
    }

    private static string Resolve(string directory, string uri)
    {
        if (string.IsNullOrWhiteSpace(uri)) throw new JsonException("Host source URI cannot be empty.");
        return Uri.TryCreate(uri, UriKind.Absolute, out var absolute) ? absolute.AbsoluteUri :
            new Uri(Path.GetFullPath(uri, directory)).AbsoluteUri;
    }

    private static int Coordinate(JsonElement source, string property, int fallback) =>
        !source.TryGetProperty(property, out var value) ? fallback :
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var position) && position > 0
            ? position : throw new JsonException($"Expected a positive one-based {property}.");

    private static LuaFunctionType Signature(ImmutableArray<LuaHostParameterContract> parameters,
        ImmutableArray<LuaHostTypeDescriptor> returns, bool variadic, bool variadicReturns) =>
        (LuaFunctionType)LuaHostAnalysisContract.ToLuaType(new LuaHostTypeDescriptor
        {
            Kind = LuaHostTypeKind.Function,
            Parameters = parameters,
            Returns = returns,
            HasVariadicParameters = variadic,
            HasVariadicReturns = variadicReturns,
        });
}
