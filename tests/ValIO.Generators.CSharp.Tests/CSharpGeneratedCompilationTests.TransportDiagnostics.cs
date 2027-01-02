using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.Ast.Nodes.Statements;
using ValIO.Core.IR;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Core.Models;
using ValIO.Core.Plugins;
using ValIO.Generators.CSharp.Ast.Builders;
using ValIO.Generators.CSharp.Ast.Renderers;
using ValIO.Generators.CSharp.Options;
using ValIO.Generators.CSharp.Services;
using ValIO.Generators.CSharp.Steps;

namespace ValIO.Generators.CSharp.Tests;

/// <summary>Verifies transport instrumentation in the AST and in an independently compiled client.</summary>
public sealed partial class CSharpGeneratedCompilationTests
{
    /// <summary>Keeps diagnostics opt-in, rejects non-booleans and leaves disabled client signatures intact.</summary>
    /// <returns>The generation and assertions for an uninstrumented client.</returns>
    [Test]
    public async Task TransportDiagnostics_DisabledByDefault()
    {
        var descriptor = new CSharpOptionsDescriptor();
        descriptor.GetOptionDescriptions().Should().ContainSingle(option => option.Name == "transportDiagnostics" &&
            option.Kind == OptionKind.Bool && option.DefaultValue == "false");
        descriptor.ParseOptions(new() { ["transportDiagnostics"] = JsonSerializer.SerializeToElement("true") },
            out var invalid).Should().BeNull();
        invalid.Should().NotBeEmpty();
        var options = descriptor.ParseOptions([], out var errors).Should().BeOfType<CSharpGenerationOptions>().Subject;
        errors.Should().BeEmpty();
        options.TransportDiagnostics.Should().BeFalse();
        var context = DiagnosticsContext(options);
        await new CSharpClientStep(new CSharpNamingConverter(), new CSharpAstRenderer()).ExecuteAsync(context);
        context.GeneratedFiles.Should().NotContain(file => file.RelativePath == "Api/ValioCall.cs");
        context.GeneratedFiles.Single(file => file.RelativePath == "Api/OrdersClient.cs").Content.Should()
            .Contain("this._httpClient.SendAsync").And.NotContain("Action<ValioCallDiagnostic>").And.NotContain("new ValioCall(");
    }

    /// <summary>Rejects client names that would produce a duplicate generated diagnostic or response declaration.</summary>
    /// <param name="name">The occupied runtime type name.</param>
    /// <returns>The generation failure assertion.</returns>
    [TestCase("ValioCallDiagnostic")]
    [TestCase("ValioCallException")]
    [TestCase("ApiResponseBodyException")]
    public async Task TransportDiagnostics_RejectsRuntimeTypeCollisions(string name)
    {
        var options = new CSharpGenerationOptions { TransportDiagnostics = true, GenerateResponseMetadata = true };
        var original = DiagnosticsContext(options);
        var context = new GenerationContext
        {
            Configuration = original.Configuration,
            PluginOptions = options,
            IrDocument = new IrDocument(original.IrDocument)
            {
                Clients = [new IrClient(original.IrDocument.Clients.Single()) { Name = name }]
            }
        };
        var step = new CSharpClientStep(new CSharpNamingConverter(), new CSharpAstRenderer());
        Func<Task> generate = () => step.ExecuteAsync(context);
        await generate.Should().ThrowAsync<InvalidOperationException>().WithMessage("*conflicts*");
    }

    /// <summary>Checks that instrumentation is represented in the tree before C# rendering.</summary>
    [Test]
    public void TransportDiagnostics_GuardsTheActualMethodBody()
    {
        var options = new CSharpGenerationOptions { TransportDiagnostics = true };
        var method = new CSharpAstBuilder(new CSharpNamingConverter(), CSharpDocumentFixture.Context([], []), options)
            .BuildMethod(DiagnosticsContext(options).IrDocument.Clients.Single().Operations.First());
        var declarations = method.Body!.Statements;
        declarations[0].Should().BeOfType<VariableDeclarationStatementNode>().Subject.Name.Name.Should().Be("valioCall_");
        var guarded = declarations[1].Should().BeOfType<TryCatchStatementNode>().Subject;
        var methods = DescendantNodes(guarded).OfType<CallExpressionNode>()
            .Select(call => call.Target).OfType<MemberAccessExpressionNode>().Select(member => member.Member.Name).ToArray();
        methods.Should().Contain(["Serializing", "Sending", "SendAsync", "Received", "Decoding", "Validating", "Failure"]);
        guarded.CatchClauses.Single().ExceptionVariable!.Name.Should().Be("valioError_");
    }

    /// <summary>Walks nested request scopes without relying on the renderer's whitespace.</summary>
    /// <param name="node">The current AST node.</param>
    /// <returns>All nested executable and declaration nodes.</returns>
    private static IEnumerable<AstNode> DescendantNodes(AstNode node) =>
        node.Children.SelectMany(child => DescendantNodes(child).Prepend(child));

    /// <summary>Exercises the generated client against a controlled HTTP handler, including real body and stream reads.</summary>
    /// <param name="detailed">Whether schema checks use the structured validation runtime.</param>
    /// <returns>The compilation and runtime assertions for this validation mode.</returns>
    [TestCase(false)]
    [TestCase(true)]
    public async Task TransportDiagnostics_CompilesAndPreservesResults(bool detailed)
    {
        var options = new CSharpOptionsDescriptor().ParseOptions(new()
        {
            ["transportDiagnostics"] = JsonSerializer.SerializeToElement(true),
            ["detailedValidation"] = JsonSerializer.SerializeToElement(detailed),
            ["generateResponseMetadata"] = JsonSerializer.SerializeToElement(true),
            ["generateInterfaces"] = JsonSerializer.SerializeToElement(true),
            ["generateTraces"] = JsonSerializer.SerializeToElement(true)
        }, out var errors);
        errors.Should().BeEmpty();
        var context = DiagnosticsContext(options.Should().BeOfType<CSharpGenerationOptions>().Subject);
        await new CSharpClientStep(new CSharpNamingConverter(), new CSharpAstRenderer()).ExecuteAsync(context);
        context.GeneratedFiles.Should().ContainSingle(file => file.RelativePath == "Api/ValioCall.cs");
        var directory = Path.Combine(Path.GetTempPath(), "ValIO.CSharp.Diagnostics", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            foreach (var file in context.GeneratedFiles)
                await File.WriteAllTextAsync(Path.Combine(directory, Path.GetFileName(file.RelativePath)), file.Content);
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
            File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "TransportDiagnosticsChecks.cs.txt"), Path.Combine(directory, "Program.cs"));
            var result = await RunGeneratedProject(directory);
            result.ExitCode.Should().Be(0, "safe diagnostics must preserve the generated HTTP contract: {0}", result.Output);
            result.Output.Should().Contain("Transport diagnostics passed");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>Creates ordinary, metadata and streaming operations that deliberately collide with instrumentation locals.</summary>
    /// <param name="options">The options under test.</param>
    /// <returns>A standalone client generation context.</returns>
    private static GenerationContext DiagnosticsContext(CSharpGenerationOptions options)
    {
        var text = Primitive(IrPrimitiveKind.String);
        var binary = Primitive(IrPrimitiveKind.Binary);
        var read = new IrOperation
        {
            MethodName = "Read", OriginalMethodName = "getOrder", HttpMethod = "GET", Path = "/orders/{id}",
            PathParameters = [new() { Name = "valioCall", OriginalName = "id", Type = text, IsRequired = true }],
            QueryParameters = [new() { Name = "valioError", OriginalName = "secret", Type = text, IsRequired = true }],
            HeaderParameters = [],
            Responses =
            [
                new() { StatusCode = "200", Type = text },
                new() { StatusCode = "409", Type = Primitive(IrPrimitiveKind.Integer) }
            ]
        };
        var download = new IrOperation
        {
            MethodName = "Download", HttpMethod = "GET", Path = "/download",
            PathParameters = [], QueryParameters = [], HeaderParameters = [],
            Responses = [new()
            {
                StatusCode = "200", Type = binary, MediaTypes = [new() { Name = "application/octet-stream", Type = binary }],
                Headers = [new IrResponseHeader { Name = "X-Receipt", IsRequired = true }]
            }]
        };
        var upload = new IrOperation
        {
            MethodName = "Upload", HttpMethod = "POST", Path = "/upload",
            PathParameters = [], QueryParameters = [], HeaderParameters = [],
            RequestBody = new IrRequestBody { Type = Primitive(IrPrimitiveKind.Any), IsRequired = true },
            Responses = [new() { StatusCode = "204" }]
        };
        var keyword = new IrOperation
        {
            MethodName = "event", HttpMethod = "GET", Path = "/keywords/{class}",
            PathParameters = [new() { Name = "class", Type = text, IsRequired = true }],
            QueryParameters = [new() { Name = "params", Type = text, IsRequired = true }],
            HeaderParameters = [new() { Name = "out", Type = text, IsRequired = true }],
            Responses = [new() { StatusCode = "204" }]
        };
        var observerName = new IrOperation(keyword) { MethodName = "OnValioDiagnostic", OriginalMethodName = "startWatch" };
        var prefixed = new IrOperation(keyword) { MethodName = "GetOnValioDiagnostic", OriginalMethodName = "watch" };
        return new GenerationContext
        {
            IrDocument = new IrDocument
            {
                Metadata = new IrDocumentMetadata(), Models = [], Enums = [],
                Clients = [new IrClient { Name = "Orders", Operations = [read, download, upload, keyword, observerName, prefixed] }],
                TypeDependencies = new IrTypeDependencyGraph
                {
                    Dependencies = new Dictionary<string, IReadOnlyList<string>>(), TopologicalOrder = []
                }
            },
            Configuration = new GenerationConfiguration { Namespace = "Generated.Contracts" },
            PluginOptions = options
        };
    }
}
