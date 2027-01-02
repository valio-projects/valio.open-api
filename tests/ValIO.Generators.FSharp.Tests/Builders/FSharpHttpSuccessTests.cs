using FluentAssertions;
using NUnit.Framework;
using ValIO.Core.IR;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Core.Services;
using ValIO.Generators.FSharp.Ast.Builders;
using ValIO.Generators.FSharp.Ast.Nodes;
using ValIO.Generators.FSharp.Ast.Renderers;

namespace ValIO.Generators.FSharp.Tests.Builders;

/// <summary>Exercises success dispatch even when the optional native F# toolchain is unavailable.</summary>
[TestFixture]
public sealed class FSharpHttpSuccessTests
{
    /// <summary>Requires the non-generic RestSharp overload for operations that cannot have a payload.</summary>
    /// <param name="method">The HTTP operation.</param>
    /// <param name="status">The success declaration.</param>
    /// <param name="schema">Whether the input erroneously includes a body schema.</param>
    [TestCase("HEAD", "200", true)]
    [TestCase("HEAD", "2XX", true)]
    [TestCase("GET", "204", true)]
    [TestCase("GET", "205", true)]
    [TestCase("POST", "2XX", false)]
    public void BodylessOperationsReturnUnit(string method, string status, bool schema)
    {
        var source = Render(method, new IrResponse { StatusCode = status, Type = schema ? Number() : null });
        source.Should().Contain("Task<unit>").And.Contain("client.ExecuteAsync(req, cancellationToken)")
            .And.NotContain("client.Deserialize").And.NotContain("response.Data").And.NotContain("response.Content");
    }

    /// <summary>Uses the exact bodyless declaration ahead of a typed range and dispatches the same request only once.</summary>
    [Test]
    public void BodylessStatusOverridesTypedFamily()
    {
        var source = Render("GET", new IrResponse { StatusCode = "2XX", Type = Number() },
            new IrResponse { StatusCode = "202" }, new IrResponse { StatusCode = "204", Type = Number() });
        source.Split("client.ExecuteAsync(", StringSplitOptions.None).Should().HaveCount(2);
        source.Should().Contain("Task<int option>").And.Contain("client.ExecuteAsync(req, cancellationToken)")
            .And.Contain("if int response.StatusCode = 202 || int response.StatusCode = 204 || int response.StatusCode = 205 then")
            .And.Contain("return None").And.Contain("client.Deserialize<int>(response, cancellationToken)")
            .And.Contain("return Some __valioDecoded.Data");
    }

    /// <summary>Keeps JSON null distinct from the absence of a representation.</summary>
    [Test]
    public void ExactNullableSuccessOverridesBodylessFamily()
    {
        var type = new IrNullableType { InnerType = Number() };
        var source = Render("GET", new IrResponse { StatusCode = "2XX" },
            new IrResponse { StatusCode = "200", Type = type }, new IrResponse { StatusCode = "201", Type = type });
        source.Should().Contain("Task<int option option>")
            .And.Contain("if int response.StatusCode <> 200 && int response.StatusCode <> 201 then")
            .And.Contain("client.Deserialize<int option>(response, cancellationToken)")
            .And.NotContain("received null for a non-nullable response.");
    }

    /// <summary>Refuses to deserialize arbitrary success statuses as the first declared model.</summary>
    [Test]
    public void IncompatibleResultsRequireAnExplicitUnion()
    {
        var render = () => Render("GET", new IrResponse { StatusCode = "200", Type = Number() },
            new IrResponse { StatusCode = "2XX", Type = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.String } });
        render.Should().Throw<NotSupportedException>().WithMessage("*Read*explicit result union*");
    }

    /// <summary>Constructs an independent integer schema for semantic comparison.</summary>
    /// <returns>The payload schema.</returns>
    private static IrPrimitiveType Number() => new() { PrimitiveKind = IrPrimitiveKind.Integer };

    /// <summary>Clones and renders the client for a single operation without diagnostics.</summary>
    /// <param name="method">The HTTP method.</param>
    /// <param name="responses">The success declarations in source order.</param>
    /// <returns>The rendered module.</returns>
    private static string Render(string method, params IrResponse[] responses)
    {
        var operation = new IrOperation
        {
            MethodName = "Read", Path = "/items", HttpMethod = method,
            PathParameters = [], QueryParameters = [], HeaderParameters = [], Responses = responses
        };
        var builder = new RestSharpClientAstBuilder(new NamingConverter(), new FSharpIrTypeMapper());
        var file = builder.BuildFile(new IrClient { Name = "Items", Operations = [operation] }, "Generated.Api.Items");
        return new FSharpAstRenderer().Render((FSharpFileNode)file.Clone());
    }
}
