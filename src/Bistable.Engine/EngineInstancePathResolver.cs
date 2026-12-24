using Bistable.Core.Design.Ast;

namespace Bistable.Engine;

/// <summary>
/// A hierarchical instance path that does not resolve to a module in the
/// elaborated design. Carries a structured, frontend-presentable message.
/// </summary>
public sealed class InvalidInstancePathException(string message) : Exception(message);

/// <summary>
/// Resolves a hierarchical instance path (<c>top.u_core.u_alu</c>) to the
/// module definition it instantiates. The instance path — never the module
/// type name — is the identity of a hierarchical schematic document, so two
/// instances of the same module type resolve independently and keep distinct
/// probe prefixes.
/// </summary>
public static class EngineInstancePathResolver
{
    public static ModuleAst Resolve(DesignAst ast, string instancePath)
    {
        ArgumentNullException.ThrowIfNull(ast);
        if (string.IsNullOrWhiteSpace(instancePath))
        {
            throw new InvalidInstancePathException("Instance path must not be empty.");
        }

        ModuleAst top = ast.TopModule
            ?? throw new InvalidInstancePathException("Elaborated design has no top module.");
        string[] parts = instancePath.Split('.', 2);
        if (!SegmentMatchesModule(parts[0], top))
        {
            throw new InvalidInstancePathException(
                $"Instance path '{instancePath}' must start at the top module '{top.SourceName}'.");
        }

        ModuleAst current = top;
        IReadOnlyList<string> segments = parts.Length > 1 ? SplitInstanceNames(ast, top, parts[1]) : [];
        foreach (string segment in segments)
        {
            InstanceDecl? instance = current.Instances
                .FirstOrDefault(candidate => string.Equals(candidate.InstanceName, segment, StringComparison.Ordinal));
            if (instance is null)
            {
                throw new InvalidInstancePathException(
                    $"Module '{current.SourceName}' has no instance named '{segment}' "
                    + $"(while resolving '{instancePath}').");
            }
            current = FindModule(ast, instance.ModuleName)
                ?? throw new InvalidInstancePathException(
                    $"Instance '{segment}' refers to module '{instance.ModuleName}', "
                    + $"which is not part of the elaborated design (while resolving '{instancePath}').");
        }
        return current;
    }

    /// <summary>
    /// Splits a path relative to <paramref name="start"/> into instance names. Instances inside
    /// generate blocks have dots in their names (<c>gen[0].u_core</c>), so names are matched
    /// against the design; text that matches nothing is split at the next dot.
    /// </summary>
    internal static IReadOnlyList<string> SplitInstanceNames(DesignAst ast, ModuleAst start, string relativePath)
    {
        List<string> names = [];
        ModuleAst? module = start;
        string? rest = relativePath;
        while (rest is not null)
        {
            InstanceDecl? instance = module?.Instances
                .Where(candidate => rest == candidate.InstanceName
                    || rest.StartsWith(candidate.InstanceName + ".", StringComparison.Ordinal))
                .MaxBy(static candidate => candidate.InstanceName.Length);
            string name = instance?.InstanceName ?? rest.Split('.', 2)[0];
            names.Add(name);
            module = instance is null ? null : FindModule(ast, instance.ModuleName);
            rest = rest.Length > name.Length ? rest[(name.Length + 1)..] : null;
        }
        return names;
    }

    private static bool SegmentMatchesModule(string segment, ModuleAst module) =>
        string.Equals(segment, module.Name, StringComparison.Ordinal)
        || string.Equals(segment, module.SourceName, StringComparison.Ordinal);

    private static ModuleAst? FindModule(DesignAst ast, string moduleName) =>
        ast.Modules.FirstOrDefault(candidate =>
            string.Equals(candidate.Name, moduleName, StringComparison.Ordinal))
        ?? ast.Modules.FirstOrDefault(candidate =>
            string.Equals(candidate.SourceName, moduleName, StringComparison.Ordinal));
}
