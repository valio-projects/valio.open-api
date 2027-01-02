using FluentAssertions;
using NUnit.Framework;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.IR;
using ValIO.Generators.TypeScript.Ast.Builders;

namespace ValIO.Generators.TypeScript.Tests.Steps;

/// <summary>Checks that result narrowing and decoder dispatch interpret the same OpenAPI status tokens.</summary>
[TestFixture]
public sealed class ResponseStatusTests
{
    /// <summary>Distinguishes explicit status numbers from documented ranges and non-status text.</summary>
    /// <param name="key">The response map key before code generation.</param>
    /// <param name="exact">The numeric status or zero for a non-exact key.</param>
    /// <param name="success">Whether the key describes a successful response.</param>
    [TestCase("100", 100, false)]
    [TestCase("200", 200, true)]
    [TestCase("299", 299, true)]
    [TestCase("304", 304, false)]
    [TestCase("599", 599, false)]
    [TestCase("2xx", 0, true)]
    [TestCase("default", 0, false)]
    [TestCase(" 200", 0, false)]
    [TestCase("+201", 0, false)]
    [TestCase("200 ", 0, false)]
    [TestCase("600", 0, false)]
    [TestCase("000", 0, false)]
    public void InterpretsStatusKeysWithoutNumericCoercion(string key, int exact, bool success)
    {
        var variants = new[] { new IrResponse { StatusCode = key } };

        var numeric = TypeScriptResponseBody.TryStatusCode(key, out var value);
        var successful = TypeScriptResponseBody.IsSuccess(key);
        var selected = TypeScriptResponseBody.ExactStatuses(variants).ToArray();

        value.Should().Be(exact);
        numeric.Should().Be(exact != 0);
        successful.Should().Be(success);
        selected.Should().Equal(exact == 0 ? Array.Empty<int>() : [exact]);
    }

    /// <summary>Reports a clear generation error instead of passing a fallback name to a number parser.</summary>
    [Test]
    public void CannotDispatchFallbackAsAnExactStatus()
    {
        var status = new IdentifierExpressionNode(new IdentifierNode("status"));
        var build = () => TypeScriptResponseMedia.StatusMatches(status, "default");
        build.Should().Throw<NotSupportedException>().WithMessage("*HTTP status*default*");
    }
}
