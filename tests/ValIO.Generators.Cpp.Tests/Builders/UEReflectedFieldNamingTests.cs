using FluentAssertions;
using NUnit.Framework;
using ValIO.Core.IR;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Generators.Cpp.Ast.Builders;
using ValIO.Generators.Cpp.Ast.Renderers;
using ValIO.Generators.Cpp.Models;

namespace ValIO.Generators.Cpp.Tests.Builders;

/// <summary>Checks that Unreal field naming keeps native declarations and HTTP wire keys consistent.</summary>
[TestFixture]
public sealed class UEReflectedFieldNamingTests
{
    /// <summary>Checks native fields and endpoint references for leading digits and object-like macros.</summary>
    /// <param name="wireName">The original JSON and query parameter key.</param>
    /// <param name="irName">The key after language-independent identifier sanitization.</param>
    /// <param name="fieldName">The reflected C++ member used in all declarations and references.</param>
    /// <param name="encodedWireName">The exact key encoded in the model's reflected presence marker.</param>
    [TestCase("3d", "_3d", "Field_3d", "3364")]
    [TestCase("PI", "PI", "Field_PI", "5049")]
    [TestCase("NULL", "NULL", "Field_NULL", "4E554C4C")]
    [TestCase("page_size", "page_size", "PageSize", "706167655F73697A65")]
    public void ReflectedFieldsKeepTheirWireNames(string wireName, string irName, string fieldName, string encodedWireName)
    {
        var integer = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Integer, Constraints = new() { Min = 1 } };
        var model = new IrModel
        {
            Name = "Record", Properties = [new()
            {
                Name = irName, OriginalName = wireName, Type = integer, IsRequired = true,
            }, new() { Name = "Field3d", OriginalName = "field3d", Type = integer, IsRequired = true }],
        };
        var operation = new IrOperation
        {
            MethodName = "Save", HttpMethod = "POST", Path = "/records", PathParameters = [], HeaderParameters = [],
            QueryParameters = [new() { Name = irName, OriginalName = wireName, Type = integer, IsRequired = true }],
            RequestBody = new() { Type = new IrModelReference { ModelName = model.Name }, IsRequired = true },
            Responses = [new() { StatusCode = "204" }],
        };
        var client = new IrClient { Name = "Records", Operations = [operation] };
        var context = new IrDocumentContext(new IrDocument
        {
            Metadata = new(), Clients = [client], Models = [model], Enums = [],
            TypeDependencies = new() { Dependencies = new Dictionary<string, IReadOnlyList<string>>(), TopologicalOrder = [model.Name] },
        });
        var builder = new CppAstBuilder(new CppGenerationOptions(), context);
        var renderer = new CppAstRenderer();
        var modelHeader = renderer.Render(builder.BuildModelHeader(model));
        var paramsHeader = renderer.Render(builder.BuildParamsHeader(operation, client.Name));
        var source = renderer.Render(builder.BuildEndpointFiles(client, operation).Source);

        modelHeader.Should().Contain($"int32 {fieldName}")
            .And.Contain("int32 Field3d", Exactly.Once())
            .And.Contain($"ValIORequiredPresenceX_{encodedWireName}_{fieldName}");
        paramsHeader.Should().Contain($"int32 {fieldName}");
        source.Should().Contain($"RequestBuilder.AddQueryParam(TEXT(\"{wireName}\"), Params.Query.{fieldName});")
            .And.Contain($"Params.Body.{fieldName}");
    }
}
