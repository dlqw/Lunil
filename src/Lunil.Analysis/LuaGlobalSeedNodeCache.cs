using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Lunil.Core;

namespace Lunil.Analysis;

/// <summary>
/// Memoizes the type-node closure of global seed dictionaries. The dictionaries are
/// immutable and owned outside the analysis pipeline (the embedded builtin library,
/// workspace snapshots, host contracts), so the memo is keyed by dictionary identity and
/// its lifetime follows the dictionary through the conditional weak table. The process
/// default lets concurrent document analyses walk a shared library universe at most once
/// per dictionary generation; hosts that isolate analyses can inject a dedicated cache.
/// </summary>
internal sealed class LuaGlobalSeedNodeCache
{
    internal static readonly LuaGlobalSeedNodeCache Process = new();

    private static readonly HashSet<LuaType> EmptyNodes = new(LunilReferenceEqualityComparer.Instance);

    private readonly ConditionalWeakTable<ImmutableDictionary<string, LuaType>, HashSet<LuaType>> _nodes = new();

    // Contract records are immutable. Identity, not ContractId, determines a
    // revision: a reloaded manifest may keep its id but change any signature.
    private readonly ConditionalWeakTable<LuaHostAnalysisContract, Lazy<HostTypes>> _contracts = new();

    internal sealed class HostTypes
    {
        internal ImmutableDictionary<string, LuaType> Globals { get; }
        internal ImmutableDictionary<string, LuaType> Modules { get; }
        private readonly Dictionary<LuaType, LuaHostFunctionContract> _functions = new(LunilReferenceEqualityComparer.Instance);

        internal HostTypes(LuaHostAnalysisContract contract)
        {
            contract.Validate();
            Globals = contract.CreateGlobalTypes();
            var modules = contract.CreateModuleTypes().ToBuilder();
            foreach (var (name, type) in Globals) Register(name, type);
            foreach (var (name, type) in contract.Modules)
            {
                if (type.Kind != LuaHostTypeKind.Table) continue;
                if (modules[name] is LuaStructuralTableType table &&
                    FindNamespace(name) is LuaStructuralTableType members)
                {
                    // A declared module can have additional functions described
                    // separately by the very same native path. Keep its own data.
                    modules[name] = Merge(table, members);
                }
            }

            Modules = modules.ToImmutable();

            void Register(string path, LuaType type)
            {
                if (type is LuaFunctionType && contract.Functions.TryGetValue(path, out var function))
                {
                    _functions.TryAdd(type, function);
                }
                else if (type is LuaStructuralTableType table)
                {
                    foreach (var field in table.Fields) Register(path + "." + field.Name, field.ValueType);
                }
            }
        }

        internal LuaHostFunctionContract? Function(LuaType type) => _functions.GetValueOrDefault(type);

        private LuaType? FindNamespace(string name)
        {
            var path = name.Split('.');
            var value = Globals.GetValueOrDefault(path[0]);
            for (var i = 1; i < path.Length; i++)
            {
                if (value is not LuaStructuralTableType table) return null;
                value = table.Fields.FirstOrDefault(field => field.Name == path[i])?.ValueType;
            }

            return value;
        }

        private LuaStructuralTableType Merge(LuaStructuralTableType declared, LuaStructuralTableType additional)
        {
            var fields = declared.Fields.ToBuilder();
            var indexes = new Dictionary<string, int>(StringComparer.Ordinal);
            for (var i = 0; i < fields.Count; i++)
            {
                if (fields[i].Name is { } name) indexes[name] = i;
            }

            foreach (var field in additional.Fields)
            {
                if (field.Name is null) continue;
                var exists = indexes.TryGetValue(field.Name, out var index);
                if (field.ValueType is LuaStructuralTableType child)
                {
                    var original = exists ? fields[index].ValueType as LuaStructuralTableType : null;
                    var nested = Merge(original ?? new LuaStructuralTableType([]), child);
                    if (nested.Fields.IsEmpty) continue;
                    if (exists) fields[index] = fields[index] with { ValueType = nested };
                    else fields.Add(field with { ValueType = nested });
                }
                else if (_functions.ContainsKey(field.ValueType))
                {
                    if (exists) fields[index] = field;
                    else fields.Add(field);
                }
            }

            return declared with { Fields = fields.ToImmutable() };
        }
    }

    internal HostTypes GetHostTypes(LuaHostAnalysisContract contract) =>
        _contracts.GetValue(contract, static key => new Lazy<HostTypes>(() => new HostTypes(key))).Value;

    internal HashSet<LuaType> GetOrCreate(ImmutableDictionary<string, LuaType> dictionary)
    {
        if (dictionary.IsEmpty)
        {
            return EmptyNodes;
        }

        lock (dictionary)
        {
            if (!_nodes.TryGetValue(dictionary, out var nodes))
            {
                nodes = new HashSet<LuaType>(LunilReferenceEqualityComparer.Instance);
                foreach (var pair in dictionary)
                {
                    CollectTypeNodesInto(pair.Value, nodes);
                }

                _nodes.AddOrUpdate(dictionary, nodes);
            }

            return nodes;
        }
    }

    /// <summary>
    /// Adds every composite node reachable through the edges table-mutation propagation
    /// descends. The persistent set doubles as the visited set, so repeated commits of
    /// shared graphs only touch newly published nodes.
    /// </summary>
    internal static void CollectTypeNodesInto(LuaType type, HashSet<LuaType> nodes)
    {
        if (!nodes.Add(type))
        {
            return;
        }

        switch (type)
        {
            case LuaMetatableType metatable:
                CollectTypeNodesInto(metatable.MetatableType, nodes);
                break;
            case LuaPrototypeType prototype:
                CollectTypeNodesInto(prototype.Shape, nodes);
                foreach (var baseType in prototype.BaseTypes)
                {
                    CollectTypeNodesInto(baseType, nodes);
                }

                break;
            case LuaUnionType union:
                foreach (var member in union.Types)
                {
                    CollectTypeNodesInto(member, nodes);
                }

                break;
            case LuaStructuralTableType table:
                foreach (var field in table.Fields)
                {
                    if (field.KeyType is not null)
                    {
                        CollectTypeNodesInto(field.KeyType, nodes);
                    }

                    CollectTypeNodesInto(field.ValueType, nodes);
                }

                break;
            case LuaFunctionType function:
                foreach (var parameter in function.Parameters)
                {
                    CollectTypeNodesInto(parameter.Type, nodes);
                }

                CollectTypeNodesInto(function.Returns, nodes);
                break;
            case LuaTypePack pack:
                foreach (var item in pack.Head)
                {
                    CollectTypeNodesInto(item, nodes);
                }

                if (pack.VariadicType is not null)
                {
                    CollectTypeNodesInto(pack.VariadicType, nodes);
                }

                break;
            case LuaOverloadType overload:
                foreach (var signature in overload.Signatures)
                {
                    CollectTypeNodesInto(signature, nodes);
                }

                break;
        }
    }
}
