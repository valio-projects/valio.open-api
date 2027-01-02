using FluentAssertions;
using NUnit.Framework;
using ValIO.Core.IR;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Core.Services;
using ValIO.Generators.Rust.Ast.Builders;
using ValIO.Generators.Rust.Ast.Nodes;
using ValIO.Generators.Rust.Ast.Renderers;
using ValIO.Generators.Rust.Options;
using ValIO.Generators.Rust.Tests.TestHelpers;
using ValIO.Tests.Fixtures;

namespace ValIO.Generators.Rust.Tests.Integration;

/// <summary>Checks path escaping in both ordinary and observed Reqwest functions.</summary>
[TestFixture]
public sealed class ReqwestPathTests
{
    /// <summary>Ensures that the generated module is self-contained with either diagnostic setting.</summary>
    /// <param name="enabled">Whether to generate the diagnostic overloads.</param>
    /// <returns>A task completed after inspecting the generated files.</returns>
    [TestCase(true)]
    [TestCase(false)]
    public async Task DynamicRoutesUseOnePrivatePathRuntime(bool enabled)
    {
        using var harness = new RustPipelineTestHarness();
        var spec = await OpenApiFixture.LoadAsync("Examples/simple-schema.json");
        var result = await harness.RunAsync(spec, new RustGenerationOptions { TransportDiagnostics = enabled });

        result.GeneratedFiles.Should().ContainSingle(file => file.RelativePath == "generated/src/valio_path.rs");
        var api = result.GeneratedFiles.Single(file => file.Content.Contains("pub async fn get_user_by_id(", StringComparison.Ordinal));
        api.Content.Should().Contain("#[path = \"../valio_path.rs\"]", Exactly.Once())
            .And.Contain("mod __valio_path;", Exactly.Once())
            .And.Contain("__valio_path::segment(std::iter::once(&id)");
    }

    /// <summary>Preserves template octets and punctuation while encoding each raw parameter once per operation.</summary>
    [Test]
    public void RepeatedPathReferencesReuseTypedBindingsAndKeepDiagnosticTemplate()
    {
        var text = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.String };
        var operation = new IrOperation
        {
            MethodName = "Fetch", HttpMethod = "GET", Path = "/assets/%2F/{key}/{key}/{tags}/{ids}",
            PathParameters = [
                new() { Name = "key", OriginalName = "key", Type = text, IsRequired = true },
                new() { Name = "tags", OriginalName = "tags", Type = new IrArrayType { ElementType = text },
                    IsRequired = true, Style = IrParameterStyle.Label, Explode = true },
                new() { Name = "ids", OriginalName = "ids", Type = new IrArrayType { ElementType = text },
                    IsRequired = true, Style = IrParameterStyle.Matrix, Explode = true }
            ],
            QueryParameters = [], HeaderParameters = [], Responses = [new() { StatusCode = "204" }]
        };
        var client = new IrClient { Name = "Assets", Operations = [operation] };
        var context = new IrDocumentContext(new IrDocument
        {
            Metadata = new(), Models = [], Enums = [], Clients = [client],
            TypeDependencies = new() { Dependencies = new Dictionary<string, IReadOnlyList<string>>(), TopologicalOrder = [] }
        });
        var file = new ReqwestClientAstBuilder(new NamingConverter(), new RustIrTypeMapper())
            .BuildFile(client, context, transportDiagnostics: true);
        file.Declarations.OfType<RustExternalModuleNode>().Should().ContainSingle();
        var rendered = new RustAstRenderer().Render((RustFileNode)file.Clone());
        rendered.Should().Contain("__valio_path::segment(std::iter::once(&key), \"\", \",\")", Exactly.Twice())
            .And.Contain("__valio_path::segment(&tags, \".\", \".\")", Exactly.Twice())
            .And.Contain("__valio_path::segment(&ids, \";ids=\", \";ids=\")", Exactly.Twice())
            .And.Contain("format!(\"assets/%2F/{}/{}/{}/{}\", __valio_segment0, __valio_segment0, __valio_segment1, __valio_segment2)", Exactly.Twice())
            .And.Contain("Call::new(\"Fetch\", \"GET\", \"/assets/%2F/{key}/{key}/{tags}/{ids}\", __valio_observer)");
    }
}
