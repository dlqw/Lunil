using Lunil.Compiler;
using Lunil.Core.Text;

namespace Lunil.Workspace;

/// <summary>Immutable module source together with stable module and source identities.</summary>
public sealed record LuaWorkspaceDocument
{
    public LuaWorkspaceDocument(LuaModuleIdentity module, LuaSourceDocument source)
    {
        LunilGuard.NotNull(module);
        LunilGuard.NotNull(source);
        Module = module;
        _source = source.SourceName is null
            ? new LuaSourceDocument(source.Text, CreateDefaultSourceIdentity(module))
            : source;
        SourceIdentity = _source.SourceName!;
        SourceLength = _source.Text.Length;
    }

    public LuaModuleIdentity Module { get; }

    private readonly LuaSourceDocument? _source;
    private readonly Lazy<LuaSourceDocument>? _deferred;

    internal LuaWorkspaceDocument(LuaModuleIdentity module, string identity, int length,
        string hash, Func<LuaSourceDocument> load)
    {
        Module = module;
        SourceIdentity = identity;
        SourceLength = length;
        KnownHash = hash;
        _deferred = new Lazy<LuaSourceDocument>(load);
    }

    internal string? KnownHash { get; }

    internal int SourceLength { get; }

    public LuaSourceDocument Source => _source ?? _deferred!.Value;

    public string SourceIdentity { get; }

    public static LuaWorkspaceDocument FromUtf8(
        string moduleName,
        string source,
        string? sourceIdentity = null) =>
        new(
            new LuaModuleIdentity(moduleName),
            LuaSourceDocument.FromUtf8(source, sourceIdentity));

    public static LuaWorkspaceDocument FromBytes(
        string moduleName,
        ReadOnlySpan<byte> source,
        string? sourceIdentity = null) =>
        new(
            new LuaModuleIdentity(moduleName),
            new LuaSourceDocument(new SourceText(source), sourceIdentity));

    private static string CreateDefaultSourceIdentity(LuaModuleIdentity module) =>
        "@" + module.Name.Replace('.', '/').TrimStart('@') + ".lua";
}
