using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;

namespace Bistable.Verilator;

/// <summary>
/// Rewrites the <c>--json-only</c> tree of newer Verilator releases into the element layout
/// of the removed <c>--xml-only</c> output, so both formats share one set of readers.
/// </summary>
public sealed class VerilatorJsonToXmlConverter
{
    // Verilator trees nest far deeper than the System.Text.Json default of 64.
    private const int MaxJsonDepth = 4096;

    // Operand order must match the legacy XML: right-hand side before target for assignments,
    // source before count for replications.
    private static readonly string[] OperandKeys =
    [
        "condp", "exprp", "sensp", "fromp", "lsbp", "bitp", "srcp", "countp",
        "lhsp", "rhsp", "thsp", "thenp", "elsep", "partsp", "stmtsp", "itemsp",
    ];

    private readonly Dictionary<string, JsonElement> _nodesByAddress = new(StringComparer.Ordinal);

    private VerilatorJsonToXmlConverter()
    {
    }

    public static XDocument Convert(string jsonPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jsonPath);
        using FileStream stream = File.OpenRead(jsonPath);
        using JsonDocument json = JsonDocument.Parse(stream, new JsonDocumentOptions { MaxDepth = MaxJsonDepth });
        return new VerilatorJsonToXmlConverter().ConvertNetlist(json.RootElement);
    }

    private XDocument ConvertNetlist(JsonElement netlist)
    {
        IndexAddresses(netlist);

        List<JsonElement> modules = Children(netlist, "modulesp")
            .Where(static module => TypeOf(module) == "MODULE")
            .ToList();
        if (modules.Count == 0)
        {
            throw new InvalidDataException("Verilator JSON netlist contains no modules.");
        }

        // The elaborated top is the only module at level 1.
        int topIndex = Math.Max(0, modules.FindIndex(static module => Text(module, "level") == "1"));
        JsonElement top = modules[topIndex];
        string topName = Text(top, "name") ?? string.Empty;

        XElement xmlNetlist = new("netlist");
        for (int i = 0; i < modules.Count; i++)
        {
            xmlNetlist.Add(ConvertModule(modules[i], isTop: i == topIndex));
        }

        xmlNetlist.Add(ConvertTypeTable(netlist));
        return new XDocument(new XElement("verilator_xml",
            new XElement("cells", ConvertHierarchy(topName, topName, topName, top)),
            xmlNetlist));
    }

    // ── Hierarchy ───────────────────────────────────────────────────────────

    private XElement ConvertHierarchy(string instanceName, string moduleName, string path, JsonElement module)
    {
        XElement cell = new("cell",
            new XAttribute("name", instanceName),
            new XAttribute("submodname", moduleName),
            new XAttribute("hier", path));
        AddChildCells(cell, path, Children(module, "stmtsp"));
        return cell;
    }

    private void AddChildCells(XElement parent, string path, IEnumerable<JsonElement> statements)
    {
        foreach (JsonElement statement in statements)
        {
            string name = Text(statement, "name") ?? string.Empty;
            switch (TypeOf(statement))
            {
                case "CELL" when Resolve(statement, "modp") is { } module:
                    parent.Add(ConvertHierarchy(name, Text(module, "name") ?? string.Empty, $"{path}.{name}", module));
                    break;
                case "GENBLOCK" or "BEGIN":
                    string scope = name.Length == 0 ? path : $"{path}.{EncodeScopeName(name)}";
                    AddChildCells(parent, scope, BlockItems(statement));
                    break;
            }
        }
    }

    private static string EncodeScopeName(string name) => name
        .Replace("[", "__BRA__", StringComparison.Ordinal)
        .Replace("]", "__KET__", StringComparison.Ordinal);

    // ── Modules ─────────────────────────────────────────────────────────────

    private XElement ConvertModule(JsonElement module, bool isTop)
    {
        XElement element = Named("module", module);
        CopyAttribute(element, "origName", module, "origName");
        if (isTop)
        {
            element.SetAttributeValue("topModule", "1");
        }

        AddModuleItems(element, Children(module, "stmtsp"));
        return element;
    }

    private void AddModuleItems(XElement parent, IEnumerable<JsonElement> items)
    {
        int pinIndex = 0;
        foreach (JsonElement item in items)
        {
            switch (TypeOf(item))
            {
                case "VAR":
                    parent.Add(ConvertVariable(item, ref pinIndex));
                    break;
                case "CELL":
                    parent.Add(ConvertInstance(item));
                    break;
                case "ALWAYS" when Text(item, "keyword") == "cont_assign":
                    foreach (JsonElement assignment in Children(item, "stmtsp"))
                    {
                        parent.Add(ConvertNode(assignment));
                    }
                    break;
                case "ALWAYS":
                    parent.Add(ConvertAlways(item));
                    break;
                case "GENBLOCK" or "BEGIN":
                    XElement block = Named("begin", item);
                    AddModuleItems(block, BlockItems(item));
                    parent.Add(block);
                    break;
                default:
                    parent.Add(ConvertNode(item));
                    break;
            }
        }
    }

    private XElement ConvertVariable(JsonElement variable, ref int pinIndex)
    {
        XElement element = Named("var", variable);
        AddTypeId(element, variable);
        if (Direction(variable) is { } direction)
        {
            element.SetAttributeValue("dir", direction);
            element.SetAttributeValue("pinIndex", ++pinIndex);
        }

        CopyAttribute(element, "vartype", variable, "dtypeName");
        CopyAttribute(element, "origName", variable, "origName");
        switch (Text(variable, "varType"))
        {
            case "GPARAM":
                element.SetAttributeValue("param", "true");
                break;
            case "LPARAM":
                element.SetAttributeValue("localparam", "true");
                break;
        }

        AddNodes(element, variable, "valuep");
        return element;
    }

    private XElement ConvertInstance(JsonElement cell)
    {
        XElement element = Named("instance", cell);
        string? moduleName = Resolve(cell, "modp") is { } module ? Text(module, "name") : Text(cell, "modName");
        element.SetAttributeValue("defName", moduleName ?? string.Empty);
        CopyAttribute(element, "origName", cell, "origName");

        int portIndex = 0;
        foreach (JsonElement pin in Children(cell, "pinsp"))
        {
            XElement port = Named("port", pin);
            string? direction = Resolve(pin, "modVarp") is { } variable ? Direction(variable) : null;
            port.SetAttributeValue("direction", direction switch { "input" => "in", "output" => "out", _ => direction });
            port.SetAttributeValue("portIndex", ++portIndex);
            AddNodes(port, pin, "exprp");
            element.Add(port);
        }

        return element;
    }

    private XElement ConvertAlways(JsonElement always)
    {
        XElement element = new("always");
        foreach (JsonElement tree in Children(always, "sentreep"))
        {
            XElement sensitivity = new("sentree");
            foreach (JsonElement item in Children(tree, "sensesp"))
            {
                XElement senitem = new("senitem");
                CopyAttribute(senitem, "edgeType", item, "edgeType");
                AddNodes(senitem, item, "sensp");
                sensitivity.Add(senitem);
            }
            element.Add(sensitivity);
        }

        // Readers take a single body element, so several statements need a wrapper.
        List<XElement> body = Children(always, "stmtsp").Select(ConvertNode).ToList();
        element.Add(body.Count == 1 ? body[0] : new XElement("begin", body));
        return element;
    }

    // ── Statements and expressions ──────────────────────────────────────────

    private XElement ConvertNode(JsonElement node)
    {
        string type = TypeOf(node);
        switch (type)
        {
            case "IF":
                XElement branch = new("if");
                AddNodes(branch, node, "condp");
                branch.Add(new XElement("begin", Children(node, "thensp").Select(ConvertNode)));
                List<XElement> otherwise = Children(node, "elsesp").Select(ConvertNode).ToList();
                if (otherwise.Count > 0)
                {
                    branch.Add(new XElement("begin", otherwise));
                }
                return branch;

            case "CASE":
                XElement selection = new("case");
                AddNodes(selection, node, "exprp");
                foreach (JsonElement item in Children(node, "itemsp"))
                {
                    XElement caseItem = new("caseitem");
                    AddNodes(caseItem, item, "condsp");
                    AddNodes(caseItem, item, "stmtsp");
                    selection.Add(caseItem);
                }
                return selection;

            case "ASSIGN" or "ASSIGNDLY" or "ASSIGNW":
                XElement assignment = new(type == "ASSIGNW" ? "contassign" : type.ToLowerInvariant());
                AddNodes(assignment, node, "rhsp");
                AddNodes(assignment, node, "lhsp");
                return assignment;
        }

        XElement element = Named(type.ToLowerInvariant(), node);
        AddTypeId(element, node);
        foreach (string key in OperandKeys)
        {
            AddNodes(element, node, key);
        }

        // The JSON tree stores a constant select width as an attribute instead of an operand.
        if (type == "SEL" && Text(node, "widthConst") is { } width
            && int.TryParse(width, NumberStyles.Integer, CultureInfo.InvariantCulture, out int bits))
        {
            element.Add(new XElement("const",
                new XAttribute("name", "32'h" + bits.ToString("x", CultureInfo.InvariantCulture))));
        }

        return element;
    }

    private void AddNodes(XElement parent, JsonElement node, string key)
    {
        foreach (JsonElement child in Children(node, key))
        {
            parent.Add(ConvertNode(child));
        }
    }

    // ── Types ───────────────────────────────────────────────────────────────

    private XElement ConvertTypeTable(JsonElement netlist)
    {
        XElement table = new("typetable");
        foreach (JsonElement type in Children(netlist, "miscsp")
                     .Where(static misc => TypeOf(misc) == "TYPETABLE")
                     .SelectMany(static misc => Children(misc, "typesp")))
        {
            table.Add(ConvertType(type));
        }
        return table;
    }

    private XElement ConvertType(JsonElement type)
    {
        XElement element = Named(TypeOf(type).ToLowerInvariant(), type);
        CopyAttribute(element, "id", type, "addr");
        if (Text(type, "range")?.Split(':') is [string left, string right])
        {
            element.SetAttributeValue("left", left);
            element.SetAttributeValue("right", right);
        }
        if (Text(type, "signed") == "true")
        {
            element.SetAttributeValue("signed", "true");
        }
        if (ResolveTypeAlias(type) is { } target)
        {
            element.SetAttributeValue("sub_dtype_id", target);
        }

        foreach (JsonElement range in Children(type, "rangep"))
        {
            XElement bounds = new("range");
            AddNodes(bounds, range, "leftp");
            AddNodes(bounds, range, "rightp");
            element.Add(bounds);
        }
        foreach (JsonElement member in Children(type, "membersp"))
        {
            element.Add(ConvertType(member));
        }
        return element;
    }

    private void AddTypeId(XElement element, JsonElement node)
    {
        if (Text(node, "dtypep") is not { } address)
        {
            return;
        }

        // Legacy XML pointed signals at the underlying type, past typedefs and enums.
        while (_nodesByAddress.TryGetValue(address, out JsonElement type)
               && TypeOf(type) is "REFDTYPE" or "ENUMDTYPE"
               && ReferencedType(type) is { } next
               && next != address)
        {
            address = next;
        }
        element.SetAttributeValue("dtype_id", address);
    }

    private string? ResolveTypeAlias(JsonElement type)
    {
        string? target = ReferencedType(type);
        HashSet<string> visited = new(StringComparer.Ordinal);
        while (target is not null
               && visited.Add(target)
               && _nodesByAddress.TryGetValue(target, out JsonElement next)
               && TypeOf(next) is "REFDTYPE" or "ENUMDTYPE")
        {
            target = ReferencedType(next) ?? target;
        }
        return target;
    }

    private string? ReferencedType(JsonElement type)
    {
        foreach (string key in (string[])["refDTypep", "dtypep"])
        {
            if (Text(type, key) is { } address
                && address != Text(type, "addr")
                && _nodesByAddress.ContainsKey(address))
            {
                return address;
            }
        }
        return null;
    }

    // ── JSON access ─────────────────────────────────────────────────────────

    private void IndexAddresses(JsonElement node)
    {
        if (node.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in node.EnumerateArray())
            {
                IndexAddresses(item);
            }
        }
        else if (node.ValueKind == JsonValueKind.Object)
        {
            if (Text(node, "addr") is { } address)
            {
                _nodesByAddress[address] = node;
            }
            foreach (JsonProperty property in node.EnumerateObject())
            {
                IndexAddresses(property.Value);
            }
        }
    }

    private JsonElement? Resolve(JsonElement node, string key) =>
        Text(node, key) is { } address && _nodesByAddress.TryGetValue(address, out JsonElement target) ? target : null;

    private static IEnumerable<JsonElement> BlockItems(JsonElement block) =>
        Children(block, "itemsp").Concat(Children(block, "stmtsp"));

    private static IEnumerable<JsonElement> Children(JsonElement node, string key) =>
        node.TryGetProperty(key, out JsonElement value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray()
            : [];

    private static string TypeOf(JsonElement node) => Text(node, "type") ?? "unknown";

    private static string? Direction(JsonElement variable) =>
        Text(variable, "direction") is { } direction && direction != "NONE" ? direction.ToLowerInvariant() : null;

    private static string? Text(JsonElement node, string key) =>
        !node.TryGetProperty(key, out JsonElement value) ? null : value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => null,
        };

    private static XElement Named(string elementName, JsonElement node)
    {
        XElement element = new(elementName);
        CopyAttribute(element, "name", node, "name");
        return element;
    }

    private static void CopyAttribute(XElement element, string attribute, JsonElement node, string key)
    {
        if (Text(node, key) is { Length: > 0 } value)
        {
            element.SetAttributeValue(attribute, value);
        }
    }
}
