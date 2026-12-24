using System.Numerics;
using Bistable.App.Services;
using Bistable.Core.Design;
using Bistable.Core.Design.Ast;
using Bistable.Core.Projects;
using Bistable.Engine;
using Bistable.Protocol;
using Bistable.Verilator;

namespace Bistable.Tests.Ast;

/// <summary>Constructs that used to be dropped or misread while elaborating real designs.</summary>
[Trait("Category", "Integration")]
public sealed class VerilatorLanguageConstructTests
{
    private const string Source = """
        module lane #(parameter int W = 4) (input logic clk, input logic [W-1:0] d, output logic [W-1:0] q);
          logic [W-1:0] held;
          always_ff @(posedge clk) held <= d;
          assign q = held;
        endmodule

        module constructs (
          input  logic              clk,
          input  logic [7:0]        d,
          input  logic signed [7:0] a, b,
          input  logic [1:0]        sel,
          output logic [7:0]        q, inverted, repeated,
          output logic              less,
          output logic signed [15:0] wide,
          output logic [3:0]        picked);
          for (genvar i = 0; i < 2; i++) begin : gen
            logic [3:0] local_q;
            lane u_lane (.clk(clk), .d(d[i*4 +: 4]), .q(local_q));
            assign q[i*4 +: 4] = local_q;
            assign inverted[i*4 +: 4] = ~local_q;
          end
          assign repeated = {8{a[0]}};
          assign less = a < b;
          assign wide = 16'(a);
          always_comb
            case (sel)
              2'd0, 2'd2: picked = 4'd1;
              2'd1:       picked = 4'd2;
              default:    picked = 4'd3;
            endcase
        endmodule
        """;

    [Fact]
    public async Task GenerateLoop_InstancesAndSignalsKeepTheirScope()
    {
        using Design design = await Design.ElaborateAsync();
        ModuleAst top = design.Ast.TopModule!;

        Assert.Equal(["gen[0].u_lane", "gen[1].u_lane"], top.Instances.Select(static i => i.InstanceName).Order());
        Assert.Contains(top.LocalSignals, static s => s is { Name: "gen[0].local_q", Width: 4 });
        Assert.Contains(top.LocalSignals, static s => s is { Name: "gen[1].local_q", Width: 4 });
        Assert.DoesNotContain(top.LocalSignals, static s => s.Name.EndsWith(".i", StringComparison.Ordinal));

        InstanceDecl second = top.Instances.Single(static i => i.InstanceName == "gen[1].u_lane");
        Assert.Equal(new BitRange(7, 4), second.PortConnections.Single(static p => p.PortName == "d").SignalRange);
        Assert.Equal("gen[1].local_q", second.PortConnections.Single(static p => p.PortName == "q").SignalName);
    }

    [Fact]
    public async Task GenerateLoop_InstancePathResolvesAndExpands()
    {
        using Design design = await Design.ElaborateAsync();

        Assert.Equal("lane", EngineInstancePathResolver.Resolve(design.Ast, "constructs.gen[1].u_lane").Name);
        EngineSchematicGraph graph = new EngineSchematicComposer()
            .Compose(design.Ast, "constructs", ["gen[1].u_lane"]);
        Assert.Contains(graph.Nodes, static node => node.Id == "container:gen[1].u_lane");
    }

    [Fact]
    public async Task GenerateLoop_SignalsAreReadableFromTheWorker()
    {
        using Design design = await Design.ElaborateAsync();
        SimulationWorkerBuildResult worker = await new SimulationWorkerBuilder().BuildAsync(
            design.Project, VerilatorXmlParser.Parse(design.XmlPath), design.Directory, CancellationToken.None,
            progress: null, designAst: design.Ast);
        await using SimulationWorkerClient client = new(worker.ExecutablePath);

        await client.StepAsync(new SimulationCommand(SimulationCommandType.SetInput, "d", "0xA5"), CancellationToken.None);
        await client.StepAsync(new SimulationCommand(SimulationCommandType.Tick, Signal: "clk"), CancellationToken.None);

        Assert.Equal("0x5", (await client.ReadSignalAsync("constructs.gen[0].local_q", CancellationToken.None)).Value);
        Assert.Equal("0xa", (await client.ReadSignalAsync("constructs.gen[1].u_lane.held", CancellationToken.None)).Value);
    }

    [Fact]
    public async Task SignedOperatorsAndReplication_KeepTheirMeaning()
    {
        using Design design = await Design.ElaborateAsync();

        BinaryExpr less = Assert.IsType<BinaryExpr>(design.SourceOf("less"));
        Assert.Equal((BinaryOp.LessThan, new SignalRef("a"), new SignalRef("b")), (less.Op, less.Left, less.Right));
        Assert.True(Assert.IsType<ExtendExpr>(design.SourceOf("wide")).IsSigned);
        ReplicateExpr repeated = Assert.IsType<ReplicateExpr>(design.SourceOf("repeated"));
        Assert.Equal(8, repeated.Count);
        Assert.Equal(new SignalRef("a"), Assert.IsType<BitSelectExpr>(repeated.Pattern).Base);
        Assert.Empty(design.Diagnostics);
    }

    [Fact]
    public async Task CaseItemWithSeveralLabels_KeepsEveryLabel()
    {
        using Design design = await Design.ElaborateAsync();
        StatementAst body = Assert.Single(design.Ast.TopModule!.CombinationalBlocks).Body;
        while (body is BeginAst { Statements: [StatementAst only] }) body = only;
        CaseAst selection = Assert.IsType<CaseAst>(body);

        Assert.Equal(
            [BigInteger.Zero, new BigInteger(2), BigInteger.One],
            selection.Arms.Select(static arm => Assert.IsType<ConstExpr>(arm.Label).Value));
        Assert.Equal(selection.Arms[0].Body, selection.Arms[1].Body);
        Assert.NotNull(selection.Default);
    }

    private sealed class Design : IDisposable
    {
        public required string Directory { get; init; }
        public required string XmlPath { get; init; }
        public required ProjectConfiguration Project { get; init; }
        public required DesignAst Ast { get; init; }
        public required IReadOnlyList<VerilatorXmlAstDiagnostic> Diagnostics { get; init; }

        public static async Task<Design> ElaborateAsync()
        {
            string directory = System.IO.Directory.CreateTempSubdirectory("bistable-constructs-").FullName;
            await File.WriteAllTextAsync(Path.Combine(directory, "constructs.sv"), Source);
            ProjectConfiguration project = new() { TopModule = "constructs", Sources = ["constructs.sv"] };
            string xmlPath = Path.Combine(directory, "constructs.xml");
            await new VerilatorTool().GenerateXmlAsync(project, directory, xmlPath, CancellationToken.None);
            VerilatorXmlAstReader reader = new();
            return new Design
            {
                Directory = directory,
                XmlPath = xmlPath,
                Project = project,
                Ast = reader.Read(xmlPath),
                Diagnostics = reader.LastDiagnostics.ToArray(),
            };
        }

        public ExpressionAst SourceOf(string target) => Ast.TopModule!.ContAssigns
            .Single(assign => assign.Target is VarRefLValue lvalue && lvalue.Name == target).Source;

        public void Dispose() => System.IO.Directory.Delete(Directory, recursive: true);
    }
}
