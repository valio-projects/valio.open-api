using FluentAssertions;
using NUnit.Framework;
using ValIO.Core.IR;
using ValIO.Generators.Cpp.Ast.Builders;
using ValIO.Generators.Cpp.Ast.Renderers;
using ValIO.Generators.Cpp.Models;

namespace ValIO.Generators.Cpp.Tests.Renderers;

/// <summary>Checks whitespace at the boundaries between Unreal declarations, blocks and callback expressions.</summary>
[TestFixture]
public sealed class UEEndpointFormattingTests
{
    /// <summary>Keeps the callback's closing brace attached to its call and the method brace on its own line.</summary>
    [Test]
    public void ActivationIndentsTheCallAndItsLambdaBody()
    {
        var (_, source) = RenderEndpoint();
        source.Should().Contain(
            "void URecordsSaveAsync::Activate()\n" +
            "{\n" +
            "\tthis->RunWithClientAndComplete<URecordsSaveAsync, FSaveResult>([this](FValIOClientRef Client)\n" +
            "\t{\n" +
            "\t\treturn URecordsSaveLibrary::SendWithRequestId(Client, State.Params, this->GetRequestId(), " +
            "&this->GetCancelHandle(), this->GetStateObserver());\n" +
            "\t});\n" +
            "}\n");
    }

    /// <summary>Aligns method and field comments and avoids extra comment markers or whitespace in examples.</summary>
    [Test]
    public void HeaderAlignsDocumentationAndInlineMethodBodies()
    {
        var (header, _) = RenderEndpoint();
        header.Should().Contain("\n\t/**\n\t * @brief Builds the URL path for this operation.\n\t *\n\t * @details")
            .And.Contain("\n\t/**\n\t * @brief Internal state for NewAsyncObject.\n\t * @details")
            .And.Contain("\n\t * @code\n\t * C++ usage:\n\t * Library::Send(")
            .And.Contain("\n\t * @endcode\n\t */\n")
            .And.Contain("\n\tvirtual FString GetClientName() const override\n\t{\n\t\treturn State.ClientName;\n\t}\n")
            .And.NotContain("\t\t/**").And.NotContain(" * // ").And.NotContain(" \n").And.NotContain("\n\n\n");
    }

    /// <summary>Renders both files from one endpoint, normalizing platform line endings only.</summary>
    /// <returns>The reflected header and the native definitions.</returns>
    private static (string Header, string Source) RenderEndpoint()
    {
        var operation = new IrOperation
        {
            MethodName = "Save", Path = "/records", HttpMethod = "POST",
            PathParameters = [], QueryParameters = [], HeaderParameters = [], Responses = [new() { StatusCode = "204" }]
        };
        var client = new IrClient { Name = "Records", Operations = [operation] };
        var context = new IrDocumentContext(new IrDocument
        {
            Metadata = new(), Clients = [client], Models = [], Enums = [],
            TypeDependencies = new() { Dependencies = new Dictionary<string, IReadOnlyList<string>>(), TopologicalOrder = [] }
        });
        var files = new CppAstBuilder(new CppGenerationOptions(), context).BuildEndpointFiles(client, operation);
        var renderer = new CppAstRenderer();
        return (renderer.Render(files.Header).ReplaceLineEndings("\n"), renderer.Render(files.Source).ReplaceLineEndings("\n"));
    }
}
