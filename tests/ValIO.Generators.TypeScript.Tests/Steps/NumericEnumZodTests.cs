using System.Text;
using FluentAssertions;
using Microsoft.OpenApi;
using NUnit.Framework;
using ValIO.Generators.TypeScript.Options;
using ValIO.Generators.TypeScript.Tests.TestHelpers;

namespace ValIO.Generators.TypeScript.Tests.Steps;

/// <summary>Verifies that generated Zod schemas preserve OpenAPI enum value types.</summary>
[TestFixture]
public sealed class NumericEnumZodTests
{
    /// <summary>Exercises the OpenAPI parser and generator with numeric literals and numeric-looking strings.</summary>
    /// <param name="validationLibrary">The selected Zod major version.</param>
    /// <param name="exactJsonNumbers">Whether the transport supplies lossless JSON number tokens.</param>
    /// <returns>The generation and TypeScript source assertions.</returns>
    [TestCase("zod3", false)]
    [TestCase("zod4", false)]
    [TestCase("zod4", true)]
    public async Task NumericEnums_UseNumericLiterals_WhileStringEnumsKeepStrings(string validationLibrary, bool exactJsonNumbers)
    {
        const string contract = """
            {
              "openapi": "3.1.0",
              "info": { "title": "Numeric enum regression", "version": "1.0" },
              "paths": {
                "/roles": { "get": { "operationId": "GetRoles", "responses": {
                  "200": { "description": "Role", "content": { "application/json": {
                    "schema": { "$ref": "#/components/schemas/Role" }
                  } } }
                } } }
              },
              "components": { "schemas": {
                "Role": { "type": "integer", "format": "int32", "enum": [-1, 2, 3] },
                "OnlyRole": { "type": "integer", "enum": [7] },
                "StringDigits": { "type": "string", "enum": ["1", "2"] },
                "SignificantSpace": { "type": "string", "enum": [" 2", "2", "2 ", "", " "] }
              } }
            }
            """;
        await using var source = new MemoryStream(Encoding.UTF8.GetBytes(contract));
        var parsed = await OpenApiDocument.LoadAsync(source, "json");
        parsed.Diagnostic?.Errors.Should().BeEmpty();
        using var harness = new PipelineTestHarness();

        var context = await harness.RunAsync(parsed.Document!, new TypeScriptGenerationOptions
        {
            Transports = ["fetch"],
            ValidationLibrary = validationLibrary,
            ExactJsonNumbers = exactJsonNumbers,
        });

        var role = context.GeneratedFiles.Single(file => file.RelativePath == "models/role/role.schema.ts").Content;
        role.Should().Contain("z.union([z.literal(-1), z.literal(2), z.literal(3)])");
        role.Contains("z.preprocess(", StringComparison.Ordinal).Should().Be(exactJsonNumbers);

        var onlyRole = context.GeneratedFiles.Single(file => file.RelativePath == "models/onlyRole/onlyRole.schema.ts").Content;
        onlyRole.Should().Contain("z.literal(7)").And.NotContain("z.union(");

        var stringDigits = context.GeneratedFiles.Single(file => file.RelativePath == "models/stringDigits/stringDigits.schema.ts").Content;
        stringDigits.Should().Contain("z.enum(StringDigitsValues)").And.NotContain("z.preprocess(");
        var stringModel = context.GeneratedFiles.Single(file => file.RelativePath == "models/stringDigits/stringDigits.ts").Content;
        stringModel.Should().Contain("type StringDigits = \"1\" | \"2\";");

        var spaces = context.GeneratedFiles.Single(file => file.RelativePath == "models/significantSpace/significantSpace.ts").Content;
        spaces.Should().Contain("type SignificantSpace = \" 2\" | \"2\" | \"2 \" | \"\" | \" \";");
        spaces.Should().Contain("[\" 2\", \"2\", \"2 \", \"\", \" \"]");

        var numericModel = context.GeneratedFiles.Single(file => file.RelativePath == "models/role/role.ts").Content;
        numericModel.Should().Contain("type Role = -1 | 2 | 3;");
    }
}
