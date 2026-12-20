using FluentAssertions;
using NUnit.Framework;
using ValIO.Core.IR;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Core.Services;
using ValIO.Generators.Ruby.Ast.Builders;
using ValIO.Generators.Ruby.Ast.Renderers;

namespace ValIO.Generators.Ruby.Tests.Integration;

/// <summary>Checks that generated Faraday services reject missing arguments before making a request.</summary>
[TestFixture]
public sealed class FaradayArgumentTests
{
    /// <summary>Verifies independent nil checks with static wire names and the original calling convention.</summary>
    [Test]
    public void RequiredArgumentsRaiseSeparateErrorsBeforeDispatch()
    {
        var source = Render(new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Boolean }, required: true);

        source.Should().Contain("""
              def update(item_id, body, include_tags: nil, page: nil)
                if item_id.nil?
                  raise ArgumentError.new('Required path parameter item-id is missing')
                end
                if include_tags.nil?
                  raise ArgumentError.new('Required query parameter include.tags is missing')
                end
                if body.nil?
                  raise ArgumentError.new('Required request body is missing')
                end
                response = @conn.post("/items/#{item_id}") do |req|
                  req.params['include.tags'] = include_tags
                  req.params['page'] = page unless page.nil?
            """.ReplaceLineEndings("\n"));
        source.Should().Contain("req.body = JSON.generate(body)");
        source.Should().NotContain("if page.nil?");
    }

    /// <summary>Ensures optional and nullable contracts retain the existing nil handling.</summary>
    [Test]
    public void OptionalAndNullableArgumentsKeepTheirNilHandling()
    {
        var text = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.String };
        var nullable = new IrNullableType { InnerType = text };
        var union = new IrUnionType { Types = [text, new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Null }] };

        foreach (var source in new[] { Render(text, false), Render(nullable, true), Render(union, true) })
        {
            source.Should().Contain("if item_id.nil?");
            source.Should().Contain("req.params['include.tags'] = include_tags unless include_tags.nil?");
            source.Should().Contain("req.body = JSON.generate(body) unless body.nil?");
            source.Should().NotContain("if include_tags.nil?");
            source.Should().NotContain("if body.nil?");
        }
    }

    /// <summary>Renders an operation with positional arguments and two keyword parameters.</summary>
    /// <param name="type">Schema shared by the first query parameter and the body.</param>
    /// <param name="required">Whether the operation requires both of those values.</param>
    /// <returns>Ruby service code with normalized line endings.</returns>
    private static string Render(IrType type, bool required)
    {
        var id = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Integer };
        var operation = new IrOperation
        {
            MethodName = "Update",
            HttpMethod = "POST",
            Path = "/items/{item-id}",
            PathParameters = [new IrParameter { Name = "itemId", OriginalName = "item-id", Type = id, IsRequired = true }],
            QueryParameters =
            [
                new IrParameter { Name = "includeTags", OriginalName = "include.tags", Type = type, IsRequired = required },
                new IrParameter { Name = "page", Type = id, IsRequired = false },
            ],
            HeaderParameters = [],
            RequestBody = new IrRequestBody { Type = type, IsRequired = required },
            Responses = [],
        };
        var builder = new FaradayClientAstBuilder(new NamingConverter(), new RubyIrTypeMapper());
        var file = builder.BuildFile(new IrClient { Name = "Items", Operations = [operation] });
        return new RubyAstRenderer().Render(file).ReplaceLineEndings("\n");
    }
}
