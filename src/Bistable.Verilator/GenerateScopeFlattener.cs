using System.Xml.Linq;

namespace Bistable.Verilator;

/// <summary>
/// Lifts the contents of generate blocks to module level. Verilator nests them in named
/// <c>&lt;begin&gt;</c> elements; the design model has no generate scopes, so instances and
/// signals carry the scope in their name instead (<c>gen[0].u_core</c>).
/// </summary>
internal static class GenerateScopeFlattener
{
    public static void Flatten(XElement module)
    {
        foreach (XElement block in module.Elements("begin").ToList())
        {
            block.ReplaceWith(FlattenBlock(block, scope: string.Empty, new Dictionary<string, string>(StringComparer.Ordinal)));
        }
    }

    private static List<XElement> FlattenBlock(
        XElement block,
        string scope,
        IReadOnlyDictionary<string, string> outerNames)
    {
        string? blockName = (string?)block.Attribute("name");
        if (IsLoopTemplate(block, blockName))
        {
            return [];
        }

        if (!string.IsNullOrEmpty(blockName))
        {
            scope += blockName + ".";
        }

        // Names declared in this scope hide outer ones.
        Dictionary<string, string> names = new(outerNames, StringComparer.Ordinal);
        foreach (string name in block.Elements("var").Select(NameOf))
        {
            names[name] = scope + name;
        }

        List<XElement> flattened = [];
        foreach (XElement item in block.Elements())
        {
            if (item.Name.LocalName == "begin")
            {
                flattened.AddRange(FlattenBlock(item, scope, names));
                continue;
            }

            XElement lifted = new(item);
            if (lifted.Name.LocalName is "var" or "instance")
            {
                string scopedName = scope + NameOf(item);
                lifted.SetAttributeValue("name", scopedName);
                // Verilator's spelling of the name inside the generated C++ model.
                lifted.SetAttributeValue("origName", ProbeTableEnumerator.MangleFieldName(scopedName));
            }
            foreach (XElement reference in lifted.Descendants("varref"))
            {
                if (names.TryGetValue(NameOf(reference), out string? scopedName))
                {
                    reference.SetAttributeValue("name", scopedName);
                }
            }
            flattened.Add(lifted);
        }
        return flattened;
    }

    // An unrolled loop leaves an empty "gen" block holding only the genvar next to "gen[0]", "gen[1]"...
    private static bool IsLoopTemplate(XElement block, string? name) =>
        !string.IsNullOrEmpty(name)
        && (block.Parent?.Elements("begin").Any(sibling =>
            NameOf(sibling).StartsWith(name + "[", StringComparison.Ordinal)) ?? false);

    private static string NameOf(XElement element) => (string?)element.Attribute("name") ?? string.Empty;
}
