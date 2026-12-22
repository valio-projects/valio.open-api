using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using ValIO.Core.IR;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Core.Models;
using ValIO.Core.Plugins;
using ValIO.Generators.TypeScript.Options;
using ValIO.Generators.TypeScript.Steps;

namespace ValIO.Generators.TypeScript.Tests.Configuration;

/// <summary>Validates opt-in read-only and opaque cursor semantics independently from generated hook implementations.</summary>
[TestFixture]
public sealed class TypeScriptQueryPolicyTests
{
    /// <summary>Rejects malformed JSON policy shapes rather than silently falling back to verb heuristics.</summary>
    /// <param name="json">The malformed language-option fragment.</param>
    [TestCase("{\"readOnlyOperations\":\"readPage\"}")]
    [TestCase("{\"readOnlyOperations\":[\"readPage\",42]}")]
    [TestCase("{\"readOnlyOperations\":[\"readPage\",\"readPage\"]}")]
    [TestCase("{\"readOnlyOperations\":[\"\"]}")]
    [TestCase("{\"cursorPagination\":[]}")]
    [TestCase("{\"cursorPagination\":{\"readPage\":null}}")]
    [TestCase("{\"cursorPagination\":{\"readPage\":{\"cursorParameter\":\"afterId\"}}}")]
    [TestCase("{\"cursorPagination\":{\"readPage\":{\"cursorParameter\":\"afterId\",\"nextCursorPath\":\"nextCursor\",\"hasMorePath\":false}}}")]
    [TestCase("{\"cursorPagination\":{\"readPage\":{\"cursorParameter\":\"afterId\",\"nextCursorPath\":\"nextCursor\",\"unknown\":\"data\"}}}")]
    [TestCase("{\"cursorPagination\":{\"readPage\":{\"cursorParameter\":\"afterId\",\"nextCursorPath\":\"__proto__.nextCursor\"}}}")]
    [TestCase("{\"cursorPagination\":{\"readPage\":{\"cursorParameter\":\"afterId\",\"nextCursorPath\":\"paging[nextCursor]\"}}}")]
    [TestCase("{\"queryErrorMessages\":[]}")]
    [TestCase("{\"queryErrorMessages\":{\"readPage\":42}}")]
    [TestCase("{\"queryErrorMessages\":{\"readPage\":\" \"}}")]
    public void ParseOptions_RejectsMalformedPolicyShape(string json)
    {
        var raw = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!;
        new TypeScriptOptionsDescriptor().ParseOptions(raw, out var errors);
        errors.Should().NotBeEmpty();
    }

    /// <summary>Preserves an omitted continuation flag and rejects messages by UTF-8 byte count rather than character count.</summary>
    [Test]
    public void ParseOptions_PreservesOpaqueCursorAndBoundsSafeMessages()
    {
        var raw = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""
            {"readOnlyOperations":["readPage"],"cursorPagination":{"readPage":{"cursorParameter":"afterId","nextCursorPath":"paging.nextCursor"}},"queryErrorMessages":{"readPage":"Unable to read metadata."}}
            """)!;
        var options = (TypeScriptGenerationOptions)new TypeScriptOptionsDescriptor().ParseOptions(raw, out var errors)!;
        errors.Should().BeEmpty();
        options.CursorPagination["readPage"].HasMorePath.Should().BeNull();
        options.QueryErrorMessages["readPage"].Should().Be("Unable to read metadata.");
        raw["queryErrorMessages"] = JsonSerializer.SerializeToElement(new Dictionary<string, string> { ["readPage"] = new('я', 257) });
        new TypeScriptOptionsDescriptor().ParseOptions(raw, out errors);
        errors.Should().Contain(error => error.Contains("512 UTF-8 bytes", StringComparison.Ordinal));
    }

    /// <summary>Accepts an explicitly read-only POST and optional continuation flag after validating exact response paths.</summary>
    /// <param name="hasMore">Whether a boolean continuation path is configured.</param>
    /// <returns>The completed validation task.</returns>
    [TestCase(false)]
    [TestCase(true)]
    public async Task Policy_ValidatesExplicitReadOnlyPostAndCursor(bool hasMore)
    {
        var context = Fixture();
        var options = (TypeScriptGenerationOptions)context.PluginOptions!;
        options.ReadOnlyOperations.Add("readPage");
        options.CursorPagination.Add("readPage", new TypeScriptCursorPaginationOptions { CursorParameter = "afterId", NextCursorPath = "nextCursor", HasMorePath = hasMore ? "hasMore" : null });
        options.QueryErrorMessages.Add("readPage", "Unable to read page.");
        await new TypeScriptQueryPolicyStep().ExecuteAsync(context);
        TypeScriptQueryPolicy.IsMutation(context.IrDocument.Clients[0].Operations[0], options).Should().BeFalse();
        TypeScriptQueryPolicy.ErrorMessageFor(context.IrDocument.Clients[0].Operations[0], options).Should().Be("Unable to read page.");
        context.GeneratedFiles.Should().BeEmpty();
    }

    /// <summary>Rejects unknown IDs, unsupported operations, incorrect query types and unproven response paths.</summary>
    /// <param name="scenario">The independent invalid policy condition.</param>
    [TestCase("unknown-read")]
    [TestCase("unknown-cursor")]
    [TestCase("unknown-error")]
    [TestCase("readonly-put")]
    [TestCase("cursor-mutation")]
    [TestCase("cursor-required")]
    [TestCase("cursor-number")]
    [TestCase("missing-path")]
    [TestCase("wrong-cursor-type")]
    [TestCase("wrong-continuation-type")]
    [TestCase("missing-success-body")]
    [TestCase("second-success-missing-path")]
    [TestCase("unsupported-wrapper")]
    [TestCase("error-mutation")]
    public void Policy_RejectsUnprovenDocumentContract(string scenario)
    {
        var context = Fixture();
        var options = (TypeScriptGenerationOptions)context.PluginOptions!;
        options.ReadOnlyOperations.Add("readPage");
        var pagination = new TypeScriptCursorPaginationOptions { CursorParameter = "afterId", NextCursorPath = "nextCursor", HasMorePath = "hasMore" };
        options.CursorPagination.Add("readPage", pagination);
        var operation = context.IrDocument.Clients[0].Operations[0];
        switch (scenario)
        {
            case "unknown-read": options.ReadOnlyOperations[0] = "missing"; break;
            case "unknown-cursor": options.CursorPagination.Clear(); options.CursorPagination.Add("missing", pagination); break;
            case "unknown-error": options.QueryErrorMessages.Add("missing", "Not available."); break;
            case "readonly-put": operation = new IrOperation(operation) { HttpMethod = "PUT" }; break;
            case "cursor-mutation": options.ReadOnlyOperations.Clear(); break;
            case "cursor-required": operation = new IrOperation(operation) { QueryParameters = [new IrParameter(operation.QueryParameters[0]) { IsRequired = true }] }; break;
            case "cursor-number": operation = new IrOperation(operation) { QueryParameters = [new IrParameter(operation.QueryParameters[0]) { Type = Primitive(IrPrimitiveKind.Number) }] }; break;
            case "missing-path": pagination.NextCursorPath = "missing"; break;
            case "wrong-cursor-type": pagination.NextCursorPath = "hasMore"; break;
            case "wrong-continuation-type": pagination.HasMorePath = "nextCursor"; break;
            case "missing-success-body": operation = new IrOperation(operation) { Responses = [new IrResponse { StatusCode = "204" }] }; break;
            case "second-success-missing-path": operation = new IrOperation(operation) { Responses = [.. operation.Responses, new IrResponse { StatusCode = "201", Type = Primitive(IrPrimitiveKind.String) }] }; break;
            case "unsupported-wrapper": options.QueryWrapper = "tanstack-vue"; break;
            case "error-mutation": options.ReadOnlyOperations.Clear(); options.CursorPagination.Clear(); options.QueryErrorMessages.Add("readPage", "Not available."); break;
        }
        context = WithOperation(context, operation);
        var action = async () => await new TypeScriptQueryPolicyStep().ExecuteAsync(context);
        action.Should().ThrowAsync<InvalidOperationException>().GetAwaiter().GetResult();
        context.GeneratedFiles.Should().BeEmpty();
    }

    /// <summary>Leaves default HTTP classification untouched when no explicit policy is configured.</summary>
    [Test]
    public void DefaultPolicy_DoesNotGuessReadOnlySemantics()
    {
        var context = Fixture();
        new TypeScriptQueryPolicyStep().ShouldExecute(context).Should().BeFalse();
        TypeScriptQueryPolicy.IsMutation(context.IrDocument.Clients[0].Operations[0], (TypeScriptGenerationOptions)context.PluginOptions!).Should().BeTrue();
    }

    /// <summary>Rejects form and binary bodies whose native payloads can collide under stable JSON query-key hashing.</summary>
    /// <param name="contentType">The request media type.</param>
    /// <param name="binary">Whether the declared value is native binary even under a JSON media type.</param>
    /// <returns>The completed rejection assertion.</returns>
    [TestCase("multipart/form-data", false)]
    [TestCase("application/x-www-form-urlencoded", false)]
    [TestCase("application/octet-stream", true)]
    [TestCase("text/plain", false)]
    [TestCase("application/json", true)]
    public async Task ReadOnlyPost_RejectsBodiesWithoutJsonContentIdentity(string contentType, bool binary)
    {
        var context = Fixture();
        ((TypeScriptGenerationOptions)context.PluginOptions!).ReadOnlyOperations.Add("readPage");
        var original = context.IrDocument.Clients[0].Operations[0];
        context = WithOperation(context, new IrOperation(original) { RequestBody = new IrRequestBody { ContentType = contentType, IsRequired = true, Type = Primitive(binary ? IrPrimitiveKind.Binary : IrPrimitiveKind.String) } });
        var action = async () => await new TypeScriptQueryPolicyStep().ExecuteAsync(context);
        await action.Should().ThrowAsync<InvalidOperationException>().WithMessage("*JSON bodies only*");
    }

    /// <summary>Preserves normal and structured-suffix JSON requests when the operator explicitly selects read-only POST semantics.</summary>
    /// <param name="contentType">The supported JSON media type or omitted default.</param>
    /// <returns>The completed policy acceptance assertion.</returns>
    [TestCase(null)]
    [TestCase("application/json")]
    [TestCase("application/vnd.example.query+json")]
    [TestCase("application/json; charset=utf-8")]
    public async Task ReadOnlyPost_AcceptsJsonBodyFamilies(string? contentType)
    {
        var context = Fixture();
        ((TypeScriptGenerationOptions)context.PluginOptions!).ReadOnlyOperations.Add("readPage");
        var original = context.IrDocument.Clients[0].Operations[0];
        context = WithOperation(context, new IrOperation(original) { RequestBody = new IrRequestBody { ContentType = contentType, IsRequired = false, Type = new IrNullableType { InnerType = Primitive(IrPrimitiveKind.String) } } });
        await new TypeScriptQueryPolicyStep().ExecuteAsync(context);
    }

    /// <summary>Rejects a safe-error override when the transport returns void instead of a discriminated result.</summary>
    /// <returns>The completed rejection assertion.</returns>
    [Test]
    public async Task QueryErrors_RejectBodylessOperations()
    {
        var context = Fixture();
        var options = (TypeScriptGenerationOptions)context.PluginOptions!;
        options.QueryErrorMessages.Add("readPage", "Unable to read page.");
        var original = context.IrDocument.Clients[0].Operations[0];
        context = WithOperation(context, new IrOperation(original) { HttpMethod = "GET", Responses = [new IrResponse { StatusCode = "204" }] });
        var action = async () => await new TypeScriptQueryPolicyStep().ExecuteAsync(context);
        await action.Should().ThrowAsync<InvalidOperationException>().WithMessage("*discriminated response*");
    }

    /// <summary>Allows a mixed bodyless success and typed error contract because the generator emits a result union.</summary>
    /// <returns>The completed policy acceptance assertion.</returns>
    [Test]
    public async Task QueryErrors_AcceptMixedBodylessAndTypedResponses()
    {
        var context = Fixture();
        ((TypeScriptGenerationOptions)context.PluginOptions!).QueryErrorMessages.Add("readPage", "Unable to read page.");
        var original = context.IrDocument.Clients[0].Operations[0];
        context = WithOperation(context, new IrOperation(original) { HttpMethod = "GET", Responses = [new IrResponse { StatusCode = "204" }, new IrResponse { StatusCode = "400", Type = Primitive(IrPrimitiveKind.String) }] });
        await new TypeScriptQueryPolicyStep().ExecuteAsync(context);
    }

    /// <summary>Constructs a minimal independent finalized document with an optional cursor and typed page fields.</summary>
    /// <returns>The request context used by policy tests.</returns>
    private static GenerationContext Fixture()
    {
        var operation = new IrOperation { MethodName = "ReadPage", OriginalMethodName = "readPage", HttpMethod = "POST", Path = "/page", QueryParameters = [new IrParameter { Name = "afterId", OriginalName = "afterId", Type = Primitive(IrPrimitiveKind.String), IsRequired = false }], PathParameters = [], HeaderParameters = [], Responses = [new IrResponse { StatusCode = "200", Type = new IrModelReference { ModelName = "Page" } }] };
        var model = new IrModel { Name = "Page", Properties = [new IrProperty { Name = "nextCursor", OriginalName = "nextCursor", IsRequired = false, Type = new IrNullableType { InnerType = Primitive(IrPrimitiveKind.String) } }, new IrProperty { Name = "hasMore", OriginalName = "hasMore", IsRequired = true, Type = Primitive(IrPrimitiveKind.Boolean) }] };
        return new GenerationContext { IrDocument = new IrDocument { Metadata = new IrDocumentMetadata(), Models = [model], Enums = [], Clients = [new IrClient { Name = "Pages", Operations = [operation] }], TypeDependencies = new IrTypeDependencyGraph { Dependencies = new Dictionary<string, IReadOnlyList<string>>(), TopologicalOrder = [] } }, Configuration = new GenerationConfiguration(), PluginOptions = new TypeScriptGenerationOptions { QueryWrapper = "tanstack-react" } };
    }

    /// <summary>Replaces only an operation while preserving the options and model context under test.</summary>
    /// <param name="context">The original request context.</param>
    /// <param name="operation">The replacement finalized operation.</param>
    /// <returns>A context with the original schema and replaced operation.</returns>
    private static GenerationContext WithOperation(GenerationContext context, IrOperation operation) => new() { IrDocument = new IrDocument(context.IrDocument) { Clients = [new IrClient { Name = "Pages", Operations = [operation] }] }, Configuration = context.Configuration, PluginOptions = context.PluginOptions };

    /// <summary>Constructs a scalar type independently from generator metadata.</summary>
    /// <param name="kind">The scalar kind required by the fixture.</param>
    /// <returns>The finalized primitive type.</returns>
    private static IrPrimitiveType Primitive(IrPrimitiveKind kind) => new() { PrimitiveKind = kind };
}
