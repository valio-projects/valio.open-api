using FluentAssertions;
using NUnit.Framework;
using ValIO.Core.IR;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Core.Services;
using ValIO.Generators.Rust.Ast.Builders;
using ValIO.Generators.Rust.Ast.Renderers;

namespace ValIO.Generators.Rust.Tests.Integration;

/// <summary>Exercises the shared HTTP presence policy in ordinary and diagnostic Reqwest functions.</summary>
[TestFixture]
public sealed class ReqwestResponseTests
{
    /// <summary>A JSON string used for body-bearing responses.</summary>
    private static readonly IrType Text = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.String };

    /// <summary>A binary schema whose wire reader differs from the JSON success reader.</summary>
    private static readonly IrType File = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Binary };

    /// <summary>Checks that forbidden payloads cannot select a reader or reserve the result type.</summary>
    /// <param name="method">The operation's HTTP method.</param>
    /// <param name="status">A status declaring an unreachable payload.</param>
    [TestCase("HEAD", "200")]
    [TestCase("head", "2XX")]
    [TestCase("HEAD", "default")]
    [TestCase("GET", "204")]
    [TestCase("GET", "205")]
    public void BodylessOperationsOnlyCheckTheNativeStatus(string method, string status)
    {
        var source = Render(method, [new() { StatusCode = status, Type = Text }]);

        source.Should().Contain("Result<(), reqwest::Error>", Exactly.Twice())
            .And.Contain("response.error_for_status()").And.Contain("__valio_call.check_status(response)?;")
            .And.Contain("Ok(())", Exactly.Twice()).And.NotContain(".json()").And.NotContain(".bytes()");
    }

    /// <summary>Checks that an empty success range yields to each explicit payload regardless of source order.</summary>
    /// <param name="rangeFirst">Whether the empty range precedes the exact statuses.</param>
    [TestCase(true)]
    [TestCase(false)]
    public void EmptyRangeDoesNotHideTypedExactStatuses(bool rangeFirst)
    {
        IrResponse[] responses = [
            new() { StatusCode = "2XX" }, new() { StatusCode = "204", Type = File },
            new() { StatusCode = "201", Type = Text }, new() { StatusCode = "200", Type = Text },
            new() { StatusCode = "default", Type = File }
        ];
        var source = Render("GET", rangeFirst ? responses : responses.Reverse().ToArray());
        source.Should().Contain("Result<Option<String>, reqwest::Error>", Exactly.Twice())
            .And.Contain("if checked_response.status().is_success() && status != 200 && status != 201 { return Ok(None); }", Exactly.Twice())
            .And.Contain("checked_response.json()", Exactly.Twice()).And.NotContain("checked_response.bytes()")
            .And.Contain("Ok(Some(parsed))", Exactly.Twice());
    }

    /// <summary>Checks that broad payload schemas still exclude HTTP 204 and 205 independently of declaration order.</summary>
    /// <param name="selector">A typed broad fallback covering HTTP successes.</param>
    [TestCase("2xx")]
    [TestCase("default")]
    public void TypedFallbackSkipsForbiddenContentBeforeReadingBytes(string selector)
    {
        var source = Render("GET", [new() { StatusCode = selector, Type = File }]);
        source.Should().Contain("Result<Option<Vec<u8>>, reqwest::Error>", Exactly.Twice())
            .And.Contain("if status == 204 || status == 205 { return Ok(None); }", Exactly.Twice())
            .And.Contain("Ok(Some(bytes.to_vec()))", Exactly.Twice());
        source.IndexOf("return Ok(None);", StringComparison.Ordinal).Should()
            .BeLessThan(source.IndexOf("checked_response.bytes()", StringComparison.Ordinal));
    }

    /// <summary>Checks that an explicit successful schema leaves a default error out of the return type.</summary>
    [Test]
    public void TypedSuccessTakesPrecedenceOverAnUnrelatedDefaultError()
    {
        var source = Render("GET", [new() { StatusCode = "default", Type = File }, new() { StatusCode = "200", Type = Text }]);
        source.Should().Contain("Result<String, reqwest::Error>", Exactly.Twice()).And.NotContain("return Ok(None);");
    }

    /// <summary>Renders both generated entry points against the same status declarations.</summary>
    /// <param name="method">The HTTP verb from the schema.</param>
    /// <param name="responses">The success and error declarations in source order.</param>
    /// <returns>The generated API module.</returns>
    private static string Render(string method, IReadOnlyList<IrResponse> responses)
    {
        var operation = new IrOperation
        {
            MethodName = "Fetch", HttpMethod = method, Path = "/assets",
            PathParameters = [], QueryParameters = [], HeaderParameters = [], Responses = responses
        };
        var client = new IrClient { Name = "Assets", Operations = [operation] };
        var context = new IrDocumentContext(new IrDocument
        {
            Metadata = new(), Models = [], Enums = [], Clients = [client],
            TypeDependencies = new() { Dependencies = new Dictionary<string, IReadOnlyList<string>>(), TopologicalOrder = [] }
        });
        var module = new ReqwestClientAstBuilder(new NamingConverter(), new RustIrTypeMapper())
            .BuildFile(client, context, transportDiagnostics: true);
        return new RustAstRenderer().Render(module);
    }
}
