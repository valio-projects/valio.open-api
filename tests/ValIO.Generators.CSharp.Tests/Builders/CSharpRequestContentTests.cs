using FluentAssertions;
using NUnit.Framework;
using ValIO.Core.IR;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Generators.CSharp.Ast.Builders;
using ValIO.Generators.CSharp.Ast.Renderers;
using ValIO.Generators.CSharp.Services;

namespace ValIO.Generators.CSharp.Tests.Builders;

/// <summary>Checks request content selection independently of response decoding.</summary>
[TestFixture]
public sealed class CSharpRequestContentTests
{
    /// <summary>Verifies that text uses invariant, unquoted wire values.</summary>
    /// <param name="kind">The primitive schema of the supplied body.</param>
    [TestCase(IrPrimitiveKind.String)]
    [TestCase(IrPrimitiveKind.Boolean)]
    [TestCase(IrPrimitiveKind.Number)]
    public void TextUsesWireFormatter(IrPrimitiveKind kind)
    {
        Render("text/plain", kind).Should().Contain("new StringContent(HttpWireValueFormatter.Format(request), Encoding.UTF8, \"text/plain\")")
            .And.NotContain("JsonContent.Create");
    }

    /// <summary>Checks that declared text parameters and the byte encoding agree.</summary>
    [Test]
    public void TextHonorsExplicitCharset()
    {
        Render("Text/Plain; charset=utf-16", IrPrimitiveKind.String).Should()
            .Contain("Encoding.GetEncoding(\"utf-16\")").And.Contain("MediaTypeHeaderValue.Parse(\"Text/Plain; charset=utf-16\")");
    }

    /// <summary>Checks omission of absent optional arrays and direct transmission of supplied bytes.</summary>
    /// <param name="kind">The binary schema mapping to a byte array.</param>
    [TestCase(IrPrimitiveKind.Binary)]
    [TestCase(IrPrimitiveKind.ByteArray)]
    public void OptionalBytesGuardBothContentAndHeader(IrPrimitiveKind kind)
    {
        var source = Render("application/octet-stream", kind, required: false);
        source.Should().Contain("if (request != null)").And.NotContain("JsonContent.Create");
        var guard = source.IndexOf("if (request != null)", StringComparison.Ordinal);
        var end = source.IndexOf('}', guard);
        source[guard..end].Should().Contain("new ByteArrayContent(request)")
            .And.Contain("Content.Headers.ContentType = MediaTypeHeaderValue.Parse(\"application/octet-stream\")");
    }

    /// <summary>Renders a POST method for a single primitive payload.</summary>
    /// <param name="media">The declared request media type.</param>
    /// <param name="kind">The normalized schema.</param>
    /// <param name="required">Whether the method requires a payload.</param>
    /// <returns>The generated C# method.</returns>
    private static string Render(string media, IrPrimitiveKind kind, bool required = true)
    {
        var builder = new CSharpAstBuilder(new CSharpNamingConverter(), CSharpDocumentFixture.Context([], []));
        return new CSharpAstRenderer().Render(builder.BuildMethod(new IrOperation
        {
            MethodName = "SendPayload", HttpMethod = "POST", Path = "/payload",
            PathParameters = [], QueryParameters = [], HeaderParameters = [],
            RequestBody = new IrRequestBody
            {
                IsRequired = required, ContentType = media, Type = new IrPrimitiveType { PrimitiveKind = kind },
            },
            Responses = [new IrResponse { StatusCode = "204" }],
        }));
    }
}
