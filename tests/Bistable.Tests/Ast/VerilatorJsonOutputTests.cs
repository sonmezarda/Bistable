using System.Collections;
using System.Reflection;
using System.Text;
using System.Xml.Linq;
using Bistable.Core.Design.Ast;
using Bistable.Verilator;

namespace Bistable.Tests.Ast;

/// <summary>
/// Each fixture directory holds the same design as Verilator 5.020 XML and as newer JSON.
/// Both must produce the same <see cref="DesignAst"/>.
/// </summary>
public sealed class VerilatorJsonOutputTests
{
    public static IEnumerable<object[]> Fixtures =>
        Directory.GetDirectories(FixtureRoot())
            .SelectMany(static directory => Directory.GetFiles(directory, "*.json")
                .Select(file => new object[] { Path.GetFileName(directory), Path.GetFileName(file) }));

    [Theory]
    [MemberData(nameof(Fixtures))]
    public void JsonOutput_ProducesSameDesignAsLegacyXml(string design, string jsonFile)
    {
        string directory = Path.Combine(FixtureRoot(), design);
        string expected = Dump(new VerilatorXmlAstReader().Read(Path.Combine(directory, "legacy.xml")));
        string xmlPath = Path.Combine(Path.GetTempPath(), $"bistable-json-{Guid.NewGuid():N}.xml");
        try
        {
            VerilatorJsonToXmlConverter.Convert(Path.Combine(directory, jsonFile)).Save(xmlPath);
            Assert.Equal(expected, Dump(new VerilatorXmlAstReader().Read(xmlPath)));
        }
        finally
        {
            File.Delete(xmlPath);
        }
    }

    [Theory]
    [MemberData(nameof(Fixtures))]
    public void JsonOutput_ProducesSameHierarchyAsLegacyXml(string design, string jsonFile)
    {
        string directory = Path.Combine(FixtureRoot(), design);
        XDocument legacy = XDocument.Load(Path.Combine(directory, "legacy.xml"));
        XDocument converted = VerilatorJsonToXmlConverter.Convert(Path.Combine(directory, jsonFile));

        Assert.Equal(Cells(legacy), Cells(converted));
    }

    [Theory]
    [InlineData("Verilator 5.020 2024-01-01 rev (Debian 5.020-1)", false)]
    [InlineData("Verilator 5.040 2025-08-30 rev UNKNOWN.REV", false)]
    [InlineData("Verilator 5.044 2026-01-01", true)]
    [InlineData("Verilator 5.054 2026-11-01", true)]
    [InlineData("Verilator 6.000 2027-01-01", true)]
    [InlineData("unexpected", false)]
    public void UsesJsonOutput_SelectsFormatByVersion(string version, bool expected) =>
        Assert.Equal(expected, VerilatorTool.UsesJsonOutput(version));

    private static string[] Cells(XDocument document) =>
    [
        .. document.Descendants("cell")
            .Select(static cell => $"{(string?)cell.Attribute("hier")}:{(string?)cell.Attribute("submodname")}")
            .Order(StringComparer.Ordinal),
    ];

    private static string Dump(object? value)
    {
        StringBuilder output = new();
        Write(value, output, 0);
        return output.ToString();
    }

    private static void Write(object? value, StringBuilder output, int depth)
    {
        string indent = new(' ', depth * 2);
        switch (value)
        {
            case null or string or ValueType:
                output.Append(indent).Append(value ?? "null").Append('\n');
                break;
            case BeginAst { Statements: [StatementAst only] }:
                // Redundant begin/end nesting differs between releases but has no meaning.
                Write(only, output, depth);
                break;
            case IEnumerable items:
                foreach (object? item in items)
                {
                    Write(item, output, depth);
                }
                break;
            default:
                output.Append(indent).Append(value.GetType().Name).Append('\n');
                foreach (PropertyInfo property in value.GetType().GetProperties()
                             .Where(static property => property.Name is not ("EqualityContract" or "TopModule")))
                {
                    output.Append(indent).Append(' ').Append(property.Name).Append('\n');
                    object? member = property.GetValue(value);
                    // Module and concurrent assignment order is not significant.
                    if (member is IReadOnlyList<ModuleAst> or IReadOnlyList<ContAssignAst>)
                    {
                        member = ((IEnumerable)member).Cast<object>().Select(Dump).Order(StringComparer.Ordinal).ToArray();
                    }
                    Write(member, output, depth + 1);
                }
                break;
        }
    }

    private static string FixtureRoot()
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            string candidate = Path.Combine(directory.FullName, "tests", "Bistable.Tests", "Ast", "fixtures", "verilator");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }
        }
        throw new DirectoryNotFoundException("Verilator fixtures were not found.");
    }
}
