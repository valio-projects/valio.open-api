using FluentAssertions;
using NUnit.Framework;
using ValIO.Core.IR;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Generators.Cpp.Ast.Builders;
using ValIO.Generators.Cpp.Ast.Renderers;
using ValIO.Generators.Cpp.Models;
using static ValIO.Generators.Cpp.Tests.Builders.UEClientLifecycleTests;

namespace ValIO.Generators.Cpp.Tests.Builders;

/// <summary>Protects the diagnostic carried by the original response during scalar-header validation.</summary>
[TestFixture]
public sealed class UEHeaderDiagnosticTests
{
    /// <summary>Two distinct generated operations that can share the same header reader.</summary>
    private static readonly string[] OperationNames = ["Read", "Fetch"];

    /// <summary>Keeps the header reader's resettable output local and uses it only on failure.</summary>
    /// <param name="share">Whether two endpoints share a native header reader.</param>
    [TestCase(false)]
    [TestCase(true)]
    public void HeaderReadDoesNotClearTheExistingResponseDiagnostic(bool share)
    {
        var header = new IrResponseHeader
        {
            Name = "X-Note",
            Type = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.String },
        };
        var operations = OperationNames.Select(name => new IrOperation
        {
            MethodName = name, HttpMethod = "GET", Path = "/" + name,
            PathParameters = [], QueryParameters = [], HeaderParameters = [],
            Responses = [new() { StatusCode = "409", Headers = [header] }],
        }).ToArray();
        var client = new IrClient { Name = "Records", Operations = operations };
        var context = new IrDocumentContext(new IrDocument
        {
            Metadata = new(), Clients = [client], Models = [], Enums = [],
            TypeDependencies = new() { Dependencies = new Dictionary<string, IReadOnlyList<string>>(), TopologicalOrder = [] },
        });
        var builder = new CppAstBuilder(new CppGenerationOptions
        {
            ModuleApiMacro = "PROBE_API", ShareResponseHeaderRules = share,
        }, context);
        var helperCall = share
            ? "PROBERulesCheckResponseHeader_XNote(Response, DiagnosticHeaderXNote);"
            : "Response.TryReadSingleHeader(TEXT(\"X-Note\"), false, WireHeaderXNote, DiagnosticHeaderXNote);";
        foreach (var operation in operations)
        {
            var source = new CppAstRenderer().Render(builder.BuildEndpointFiles(client, operation).Source);

            InOrder(source, "Out.ValidationError = Response.ValidationError;", "FString DiagnosticHeaderXNote;",
                "const bool bReadHeaderXNote = " + helperCall, "if (!bReadHeaderXNote)",
                "return ValIO::RejectResponse(Out, DiagnosticHeaderXNote);");
            source.Should().Contain("Out.ValidationError", Exactly.Once());
        }
    }
}
