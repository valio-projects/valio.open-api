using System.Text;
using FluentAssertions;
using Microsoft.OpenApi;
using NUnit.Framework;
using ValIO.Core.IR;
using ValIO.Core.IR.Builders;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Core.Models;
using ValIO.Core.Plugins;
using ValIO.Core.Services;
using ValIO.Generators.CSharp.Ast.Renderers;
using ValIO.Generators.CSharp.Options;
using ValIO.Generators.CSharp.Services;
using ValIO.Generators.CSharp.Steps;

namespace ValIO.Generators.CSharp.Tests;

/// <summary>Exercises the OpenAPI type array through the production IR, C# projection and HTTP runtime.</summary>
public sealed partial class CSharpGeneratedCompilationTests
{
    /// <summary>Compiles mixed scalar contracts and verifies nested and top-level JSON token checks in both directions.</summary>
    /// <param name="detailed">Whether to emit recursive validation and transport diagnostics.</param>
    /// <returns>Completion after the generated client has made requests through a controlled handler.</returns>
    [TestCase(false)]
    [TestCase(true)]
    public async Task MixedPrimitivesKeepWireKindsAndRejectUndeclaredValues(bool detailed)
    {
        const string schema = """
            {
              "openapi":"3.1.0", "info":{"title":"Mixed values","version":"1"},
              "paths":{"/values":{"post":{
                "operationId":"Echo",
                "requestBody":{"required":true,"content":{"application/json":{"schema":{"$ref":"#/components/schemas/Payload"}}}},
                "responses":{"200":{"description":"OK","content":{"application/json":{"schema":{"type":["integer","string"]}}}}}
              }}},
              "components":{"schemas":{
                "Choice":{"type":["integer","string"]},
                "Payload":{"type":"object","required":["token","items","values"],"properties":{
                  "token":{"$ref":"#/components/schemas/Choice"},
                  "items":{"type":"array","items":{"type":["boolean","string","null"]}},
                  "values":{"type":"object","additionalProperties":{"type":["number","boolean","string"]}},
                  "optional":{"type":["integer","string"]},
                  "limited":{"type":["integer","string"],"minimum":1,"minLength":2}
                }}
              }}
            }
            """;
        await using var input = new MemoryStream(Encoding.UTF8.GetBytes(schema));
        var parsed = await OpenApiDocument.LoadAsync(input, "json");
        var source = new IrBuilder(new SchemaResolver(parsed.Document!), new NamingConverter()).BuildFromOpenApi(parsed.Document!);
        var operation = new IrOperation(source.Clients.Single().Operations.Single()) { MethodName = "Echo" };
        var context = new GenerationContext
        {
            IrDocument = new IrDocument(source) { Clients = [new IrClient { Name = "ValuesApi", Operations = [operation] }] },
            Configuration = new GenerationConfiguration { Namespace = "Generated.Contracts", GenerateClients = true, GenerateModels = true },
            PluginOptions = new CSharpGenerationOptions
            {
                GenerateResponseMetadata = true, TransportDiagnostics = detailed, DetailedValidation = detailed
            }
        };
        var naming = new CSharpNamingConverter();
        var renderer = new CSharpAstRenderer();
        await new CSharpModelsStep(naming, renderer).ExecuteAsync(context);
        context.GeneratedFiles.Should().ContainSingle(file => file.RelativePath == "Models/ValioJsonPrimitive.cs");
        await new CSharpClientStep(naming, renderer).ExecuteAsync(context);
        context.GeneratedFiles.Should().ContainSingle(file => file.RelativePath == "Models/ValioJsonPrimitive.cs");

        var directory = Path.Combine(Path.GetTempPath(), "ValIO.CSharp.Mixed", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            foreach (var file in context.GeneratedFiles)
                await File.WriteAllTextAsync(Path.Combine(directory, Path.GetFileName(file.RelativePath)), file.Content);
            await WriteShadowedPrimitiveModels(directory);
            await File.WriteAllTextAsync(Path.Combine(directory, "Smoke.csproj"), $$"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <OutputType>Exe</OutputType>
                    <TargetFramework>net10.0</TargetFramework>
                    <ImplicitUsings>enable</ImplicitUsings>
                    <Nullable>enable</Nullable>
                    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
                    <GenerateDocumentationFile>true</GenerateDocumentationFile>
                    <NoWarn>1591</NoWarn>
                    <DefineConstants>{{(detailed ? "DETAILED" : "BASIC")}}</DefineConstants>
                  </PropertyGroup>
                </Project>
                """);
            await File.WriteAllTextAsync(Path.Combine(directory, "NuGet.Config"), "<configuration><packageSources><clear /></packageSources></configuration>");
            File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "MixedPrimitiveChecks.cs.txt"), Path.Combine(directory, "Program.cs"));
            var result = await RunGeneratedProject(directory);
            result.ExitCode.Should().Be(0, "C# must only accept declared JSON primitive branches: {0}", result.Output);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>Compiles model-only output beside schemas named like the converter's BCL dependencies.</summary>
    /// <param name="directory">The isolated SDK project for this test case.</param>
    /// <returns>Completion when all standalone model declarations have been written.</returns>
    private static async Task WriteShadowedPrimitiveModels(string directory)
    {
        string[] names =
        [
            "Type", "TypeCode", "JsonConverter", "JsonConverterAttribute", "JsonConverterFactory",
            "JsonElement", "JsonException", "JsonValueKind", "JsonSerializerOptions", "Activator",
            "IFormattable", "IFormatProvider", "Utf8JsonReader", "Utf8JsonWriter", "ValueTuple"
        ];
        var alternatives = new IrUnionType { Types = [Primitive(IrPrimitiveKind.String), Primitive(IrPrimitiveKind.Integer)] };
        var payload = new IrModel
        {
            Name = "Envelope",
            Properties = [new IrProperty { Name = "Token", OriginalName = "token", Type = alternatives, IsRequired = true }]
        };
        var models = names.Select(name => new IrModel { Name = name, Properties = [] }).Append(payload).ToArray();
        var shadow = new GenerationContext
        {
            IrDocument = CSharpDocumentFixture.Context(models, []).Document,
            Configuration = new GenerationConfiguration { Namespace = "Generated.Shadow", GenerateClients = false }
        };
        await new CSharpModelsStep(new CSharpNamingConverter(), new CSharpAstRenderer()).ExecuteAsync(shadow);
        foreach (var file in shadow.GeneratedFiles)
            await File.WriteAllTextAsync(Path.Combine(directory, "Shadow_" + Path.GetFileName(file.RelativePath)), file.Content);
    }
}
