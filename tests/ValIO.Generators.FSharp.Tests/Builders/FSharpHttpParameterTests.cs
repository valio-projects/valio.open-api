using FluentAssertions;
using NUnit.Framework;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.Ast.Nodes.Statements;
using ValIO.Core.IR;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Core.Services;
using ValIO.Generators.FSharp.Ast.Builders;
using ValIO.Generators.FSharp.Ast.Nodes;
using ValIO.Generators.FSharp.Ast.Renderers;

namespace ValIO.Generators.FSharp.Tests.Builders;

/// <summary>Exercises parameter mutations and optional values independently of the native F# toolchain.</summary>
[TestFixture]
public sealed class FSharpHttpParameterTests
{
    /// <summary>Rejects unmatched or unbound path expressions before rendering the request.</summary>
    /// <param name="path">An invalid path for the one declared item-id parameter.</param>
    [TestCase("/items/{item_id}")]
    [TestCase("/items/{item-id")]
    [TestCase("/items/{item-id}}")]
    [TestCase("/items")]
    public void PathTemplate_MustMatchOriginalNames(string path)
    {
        var build = () => BuildClient(path);
        build.Should().Throw<InvalidOperationException>().WithMessage("*path*");
    }

    /// <summary>Ensures repeated placeholders are escaped separately and optional arrays expand inside their match.</summary>
    [Test]
    public void RequestAst_ExpandsEachPlaceholderAndGuardsOptionalWrites()
    {
        var file = BuildClient("/items/{item-id}/{item-id}");
        var nodes = Descendants(file).ToArray();
        nodes.OfType<ForEachStatementNode>().Should().ContainSingle();
        nodes.OfType<FSharpMatchOptionNode>().Should().HaveCount(3);
        nodes.OfType<CallExpressionNode>()
            .Count(call => call.Target is IdentifierExpressionNode { Identifier.Name: "System.Uri.EscapeDataString" })
            .Should().Be(4);
        var source = new FSharpAstRenderer().Render(file);
        source.Should().Contain("(body: Entry option)")
            .And.Contain("let __valioPath = ")
            .And.Contain("Regex.IsMatch(__valioPath, ")
            .And.Contain("RestRequest(__valioPath, ")
            .And.Contain("match body with")
            .And.Contain("req.AddJsonBody(v)")
            .And.Contain("for __valioItem in v do")
            .And.Contain("req.AddQueryParameter(\"a%2Fb\", System.Uri.EscapeDataString(__valioItem), false)")
            .And.Contain("System.String.Join(\"%7C\", v |> List.map")
            .And.NotContain("AddUrlSegment");
    }

    /// <summary>Preserves numeric literals and disambiguates string case names that normalize identically.</summary>
    [Test]
    public void EnumClone_UsesDeclaredLiteralsIndependentlyOfCaseNames()
    {
        var builder = new FSharpEnumAstBuilder(new NamingConverter());
        var codes = builder.BuildFile(new IrEnum
        {
            Name = "Code", BaseType = IrEnumBaseType.Integer,
            Values = [new() { Name = "_7", Value = -7 }, new() { Name = "_9007199254740993", Value = 9007199254740993L }]
        }, "Generated.Models.Code");
        var renderer = new FSharpAstRenderer();
        renderer.Render((FSharpFileNode)codes.Clone()).Should()
            .Contain("Code.Negative7 -> \"-7\"").And.Contain("Code.Value9007199254740993 -> \"9007199254740993\"");
        var names = builder.BuildFile(new IrEnum
        {
            Name = "State", BaseType = IrEnumBaseType.String,
            Values = [new() { Name = "in_progress", Value = "in-progress" }, new() { Name = "inProgress", Value = "inProgress" }]
        }, "Generated.Models.State");
        renderer.Render((FSharpFileNode)names.Clone()).Should()
            .Contain("State.InProgress -> \"in-progress\"").And.Contain("State.InProgress_ -> \"inProgress\"");
    }

    /// <summary>Creates a path argument, two optional list styles and one optional JSON request body.</summary>
    /// <param name="path">The template whose wire names are resolved.</param>
    /// <returns>The generated API module before rendering.</returns>
    private static FSharpFileNode BuildClient(string path)
    {
        var text = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.String };
        var array = new IrArrayType { ElementType = text };
        var operation = new IrOperation
        {
            MethodName = "Send", HttpMethod = "POST", Path = path,
            PathParameters = [new() { Name = "item_id", OriginalName = "item-id", Type = text, IsRequired = true }],
            QueryParameters =
            [
                new() { Name = "a_b", OriginalName = "a/b", Type = array, IsRequired = false },
                new() { Name = "tags", Type = array, IsRequired = false, Style = IrParameterStyle.PipeDelimited, Explode = false }
            ],
            HeaderParameters = [],
            RequestBody = new IrRequestBody { Type = new IrModelReference { ModelName = "Entry" }, IsRequired = false },
            Responses = [new() { StatusCode = "204" }]
        };
        return new RestSharpClientAstBuilder(new NamingConverter(), new FSharpIrTypeMapper())
            .BuildFile(new IrClient { Name = "Items", Operations = [operation] }, "Generated.Api.ItemsClient");
    }

    /// <summary>Visits each syntax occurrence, including repeated uses of one wire value.</summary>
    /// <param name="node">The parent syntax node.</param>
    /// <returns>Its descendants in declaration order.</returns>
    private static IEnumerable<AstNode> Descendants(AstNode node) =>
        node.Children.SelectMany(child => Descendants(child).Prepend(child));
}
