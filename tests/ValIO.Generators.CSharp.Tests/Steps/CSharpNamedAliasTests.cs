using System.Text;
using FluentAssertions;
using Microsoft.OpenApi;
using NUnit.Framework;
using ValIO.Core.IR;
using ValIO.Core.IR.Builders;
using ValIO.Core.IR.Types;
using ValIO.Core.Models;
using ValIO.Core.Plugins;
using ValIO.Core.Services;
using ValIO.Generators.CSharp.Ast.Renderers;
using ValIO.Generators.CSharp.Options;
using ValIO.Generators.CSharp.Services;
using ValIO.Generators.CSharp.Steps;

namespace ValIO.Generators.CSharp.Tests.Steps;

/// <summary>Checks named value schemas across DTO generation and the HTTP client contract.</summary>
[TestFixture]
public sealed class CSharpNamedAliasTests
{
    /// <summary>Defines one bounded decimal reused through a named array and dictionary.</summary>
    private const string Specification = """
        {
          "openapi": "3.1.0",
          "info": { "title": "Measurements", "version": "1.0" },
          "paths": {
            "/history": {
              "post": {
                "tags": ["Metrics"],
                "operationId": "SaveHistory",
                "parameters": [
                  { "name": "threshold", "in": "query", "required": true,
                    "schema": { "$ref": "#/components/schemas/Distance" } }
                ],
                "requestBody": {
                  "required": true,
                  "content": {
                    "application/json": { "schema": { "$ref": "#/components/schemas/Distances" } }
                  }
                },
                "responses": {
                  "200": {
                    "description": "Stored measurements",
                    "headers": {
                      "X-Distance": { "required": true, "schema": { "$ref": "#/components/schemas/Distance" } }
                    },
                    "content": {
                      "application/json": { "schema": { "$ref": "#/components/schemas/History" } }
                    }
                  }
                }
              }
            }
          },
          "components": {
            "schemas": {
              "Distance": { "type": "number", "format": "decimal", "minimum": 0.001 },
              "Distances": { "type": "array", "minItems": 1, "items": { "$ref": "#/components/schemas/Distance" } },
              "History": { "type": "object", "additionalProperties": { "$ref": "#/components/schemas/Distances" } },
              "Batch": {
                "type": "object",
                "required": ["history"],
                "properties": { "history": { "$ref": "#/components/schemas/History" } }
              }
            }
          }
        }
        """;

    /// <summary>Verifies CLR types and the minimum on both the query parameter and nested DTO values.</summary>
    /// <returns>The in-memory OpenAPI, IR and C# generation checks.</returns>
    [Test]
    public async Task NamedValues_ExpandInModelsAndHttpContractsWithTheirConstraints()
    {
        await using var input = new MemoryStream(Encoding.UTF8.GetBytes(Specification));
        var parsed = await OpenApiDocument.LoadAsync(input, "json");
        var ir = new IrBuilder(new SchemaResolver(parsed.Document!), new NamingConverter()).BuildFromOpenApi(parsed.Document!);

        var context = await Generate(ir);

        var models = context.GeneratedFiles.Where(file => file.RelativePath.StartsWith("Models/", StringComparison.Ordinal));
        models.Select(file => file.RelativePath).Should().Equal("Models/Batch.cs");
        models.Single().Content.Should().Contain("Dictionary<string, decimal[]> History")
            .And.MatchRegex(@"ApiValidationRule\(true, false, 2,[^)]*""0\.001""[^)]*""decimal""");

        var client = context.GeneratedFiles.Single(file => file.RelativePath.EndsWith("Client.cs", StringComparison.Ordinal)).Content;
        client.Should().Contain("Task<Dictionary<string, decimal[]>> SaveHistory(")
            .And.Contain("Task<ApiResponse<Dictionary<string, decimal[]>>> SaveHistoryWithResponse(")
            .And.Contain("decimal threshold")
            .And.Contain("decimal[] request")
            .And.Contain("Check(\"request.query\", \"threshold\", threshold, typeof(decimal), SaveHistoryRules.query_threshold")
            .And.MatchRegex(@"\bquery_threshold\s*=\s*[^;]*""0\.001""")
            .And.Contain("ExpectHeaderValue(\"200\", \"X-Distance\", typeof(decimal), SaveHistoryRules.ResponseHeader0")
            .And.Contain("new ApiResponseContract(200, \"application/json\", typeof(Dictionary<string, decimal[]>),");
    }

    /// <summary>Checks that a direct IR producer cannot introduce an infinitely expanding value alias.</summary>
    /// <returns>The check for an explicit unsupported alias diagnostic.</returns>
    [Test]
    public async Task RecursiveValueAlias_ReportsTheOffendingComponent()
    {
        IrModel[] models =
        [
            new() { Name = "Loop", Properties = [], ScalarType = new IrModelReference { ModelName = "Loop" } }
        ];
        var document = new IrDocument
        {
            Metadata = new IrDocumentMetadata(),
            Models = models,
            Enums = [],
            Clients = [],
            TypeDependencies = new IrTypeDependencyGraphBuilder().Build(models, [])
        };

        Func<Task> generate = () => Generate(document);

        await generate.Should().ThrowAsync<NotSupportedException>().WithMessage("*Recursive value alias 'Loop'*");
    }

    /// <summary>Shares the same alias projection between the model writer and both client surfaces.</summary>
    /// <param name="document">The schema and operation declarations to project.</param>
    /// <returns>The generated C# sources held in memory.</returns>
    /// <exception cref="NotSupportedException">A recursive alias has no finite CLR representation.</exception>
    private static async Task<GenerationContext> Generate(IrDocument document)
    {
        var context = new GenerationContext
        {
            IrDocument = document,
            Configuration = new GenerationConfiguration
            {
                Namespace = "Generated.Measurements",
                NamingConvention = new NamingConventions { Properties = NamingConvention.PascalCase }
            },
            PluginOptions = new CSharpGenerationOptions { DetailedValidation = true, GenerateResponseMetadata = true }
        };
        var naming = new CSharpNamingConverter();
        var renderer = new CSharpAstRenderer();
        await new CSharpModelsStep(naming, renderer).ExecuteAsync(context);
        await new CSharpClientStep(naming, renderer).ExecuteAsync(context);
        return context;
    }
}
