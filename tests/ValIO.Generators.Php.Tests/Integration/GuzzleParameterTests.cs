using FluentAssertions;
using NUnit.Framework;
using ValIO.Core.IR;
using ValIO.Core.IR.Constraints;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Core.Services;
using ValIO.Generators.Php.Ast.Builders;
using ValIO.Generators.Php.Ast.Renderers;

namespace ValIO.Generators.Php.Tests.Integration;

/// <summary>Checks argument validation in PHP before the Guzzle request runs.</summary>
[TestFixture]
public sealed class GuzzleParameterTests
{
    /// <summary>Checks separate inclusive and exclusive bounds and invariant decimal rendering.</summary>
    [Test]
    [SetCulture("fr-FR")]
    public void NumericChecksPreserveWireNamesAndOperationSignature()
    {
        var source = Render();
        source.Should().Contain("public function find(int $id, ?float $weight = null, ?int $revision = null): ResponseInterface");
        source.Should().Contain("""
                    if ($id < 1) {
                        throw new \InvalidArgumentException('find: path parameter \'id\' is below its minimum.');
                    }
                    if ($id > 9) {
                        throw new \InvalidArgumentException('find: path parameter \'id\' exceeds its maximum.');
                    }
                    if ($weight !== null) {
                        if (\is_finite($weight) === false) {
                            throw new \InvalidArgumentException('find: query parameter \'sort.weight\' must be finite.');
                        }
                        if ($weight <= 0.25) {
                            throw new \InvalidArgumentException('find: query parameter \'sort.weight\' must exceed its exclusive minimum.');
                        }
                        if ($weight >= 1.5) {
                            throw new \InvalidArgumentException('find: query parameter \'sort.weight\' must be below its exclusive maximum.');
                        }
                    }
                    if ($revision !== null) {
                        if ($revision < 0) {
                            throw new \InvalidArgumentException('find: header parameter \'X-Revision\' is below its minimum.');
                        }
                    }
                    return $this->client->request(
            """.ReplaceLineEndings("\n"));
    }

    /// <summary>Renders a path ID, a fractional query parameter and an optional header.</summary>
    /// <returns>A complete PHP client with a single operation.</returns>
    private static string Render()
    {
        var integer = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Integer };
        var operation = new IrOperation
        {
            MethodName = "Find", HttpMethod = "GET", Path = "/items/{id}",
            PathParameters = [new IrParameter
            {
                Name = "id", IsRequired = true, Type = integer,
                Constraints = new IrPropertyConstraints { Min = 1, Max = 9 }
            }],
            QueryParameters = [new IrParameter
            {
                Name = "weight", OriginalName = "sort.weight", IsRequired = false,
                Type = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Number },
                Constraints = new IrPropertyConstraints { ExclusiveMin = 0.25m, ExclusiveMax = 1.5m }
            }],
            HeaderParameters = [new IrParameter
            {
                Name = "revision", OriginalName = "X-Revision", IsRequired = false,
                Type = integer, Constraints = new IrPropertyConstraints { Min = 0 }
            }],
            Responses = []
        };
        var builder = new GuzzleClientAstBuilder(new NamingConverter(), new PhpIrTypeMapper());
        var file = builder.BuildSourceFile(new IrClient { Name = "Items", Operations = [operation] }, "Demo");
        return new PhpAstRenderer().Render(file).ReplaceLineEndings("\n");
    }
}
