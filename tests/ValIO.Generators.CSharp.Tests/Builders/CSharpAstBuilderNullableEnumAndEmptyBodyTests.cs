using System.Collections.Generic;
using FluentAssertions;
using NUnit.Framework;
using ValIO.Core.IR;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Generators.CSharp.Ast.Builders;
using ValIO.Generators.CSharp.Ast.Renderers;
using ValIO.Generators.CSharp.Options;
using ValIO.Generators.CSharp.Services;

namespace ValIO.Generators.CSharp.Tests.Builders;

/// <summary>
/// Regression tests for two runtime-crash classes on real PIN responses:
/// - an optional (<c>required</c>-less) property whose type is a <c>$ref</c> to an enum must be
///   nullable (<c>T?</c>): the server may send <c>null</c> for it, and OpenAPI 3.0 cannot put
///   <c>nullable</c> next to a <c>$ref</c>, so without this the generated value-type field throws
///   <c>JsonException</c> ("The JSON value could not be converted to …");
/// - an absent or malformed required success body must produce a safe <c>ApiException</c>.
///   An explicitly nullable value and a declared bodyless response can still succeed.
/// </summary>
[TestFixture]
public class CSharpAstBuilderNullableEnumAndEmptyBodyTests
{
    private CSharpAstBuilder _builder = null!;
    private CSharpAstRenderer _renderer = null!;

    /// <summary>Creates a renderer and a builder with the explicit fragment document context.</summary>
    [SetUp]
    public void Setup()
    {
        _builder = new CSharpAstBuilder(new CSharpNamingConverter(), CSharpDocumentFixture.Context(
            [new IrModel { Name = "PropertyObjectPaybackModel", Properties = [] }],
            [new IrEnum
            {
                Name = "PropertyObjectAvailabilityStatus", BaseType = IrEnumBaseType.String,
                Values = [new IrEnumValue { Name = "Available", Value = "available" }]
            }]));
        _renderer = new CSharpAstRenderer();
    }

    private static IrProperty EnumProperty(bool isRequired) => new()
    {
        OriginalName = "propertyObjectStatus",
        Name = "propertyObjectStatus",
        Type = new IrModelReference { ModelName = "PropertyObjectAvailabilityStatus" },
        IsRequired = isRequired,
    };

    [Test]
    public void OptionalEnumRefProperty_IsNullable()
    {
        var code = _renderer.Render(_builder.BuildProperty(EnumProperty(isRequired: false)));

        code.Should().Contain("public PropertyObjectAvailabilityStatus? propertyObjectStatus { get; set; }");
        // Value-type nullable — не нужен = default!; и не должно остаться non-nullable объявление.
        code.Should().NotContain("public PropertyObjectAvailabilityStatus propertyObjectStatus");
    }

    [Test]
    public void RequiredEnumRefProperty_StaysNonNullable()
    {
        var code = _renderer.Render(_builder.BuildProperty(EnumProperty(isRequired: true)));

        code.Should().Contain("public PropertyObjectAvailabilityStatus propertyObjectStatus");
        code.Should().NotContain("PropertyObjectAvailabilityStatus? propertyObjectStatus");
    }

    [Test]
    public void OptionalModelRefProperty_StaysNonNullable_NotAnEnum()
    {
        // $ref на МОДЕЛЬ (reference-type) — не enum: null присваивается штатно, поэтому обёртку в
        // nullable не навязываем (это изменило бы контракт множества клиентов без необходимости).
        var property = new IrProperty
        {
            OriginalName = "payback",
            Name = "payback",
            Type = new IrModelReference { ModelName = "PropertyObjectPaybackModel" },
            IsRequired = false,
        };

        var code = _renderer.Render(_builder.BuildProperty(property));

        code.Should().Contain("public PropertyObjectPaybackModel payback { get; set; } = default!;");
        code.Should().NotContain("PropertyObjectPaybackModel? payback");
    }

    private static IrOperation OperationWith(params IrResponse[] responses) => new()
    {
        MethodName = "GetItem",
        HttpMethod = "GET",
        Path = "/item",
        PathParameters = [],
        QueryParameters = [],
        HeaderParameters = [],
        Responses = responses,
    };

    /// <summary>Reports a missing required HTTP 200 payload in the default client configuration.</summary>
    /// <remarks>The successful status is preserved and the invalid payload is omitted.</remarks>
    [Test]
    public void DefaultSuccessBranch_RejectsEmptyTypedBody()
    {
        // Arrange
        var op = OperationWith(new IrResponse
        {
            StatusCode = "200",
            Type = new IrModelReference { ModelName = "GetItemResponse" },
        });

        // Act
        var code = _renderer.Render(_builder.BuildMethod(op));

        // Assert
        code.Should().Contain("if (string.IsNullOrWhiteSpace(responseContent))")
            .And.Contain("statusCodeInt == 200")
            .And.Contain("throw new ApiException(requestUri, httpMethod, statusCode, reasonPhrase, version, null, \"Successful response body is required\", null)");
    }

    /// <summary>Emits an API exception for an empty acceptance receipt while allowing the documented bodyless 204.</summary>
    /// <remarks>An empty typed 202 fails even with permissive options. The client can finish a 204 without decoding JSON.</remarks>
    /// <param name="status">The typed contract is declared directly as 202 or applies to 202 through the 2XX range.</param>
    [TestCase("202")]
    [TestCase("2XX")]
    public void TypedAcceptedResponse_RejectsEmptyReceipt(string status)
    {
        // Arrange
        var operation = OperationWith(
            new IrResponse { StatusCode = status, Type = new IrModelReference { ModelName = "GetItemResponse" } },
            new IrResponse { StatusCode = "204" });

        var builder = new CSharpAstBuilder(new CSharpNamingConverter(), CSharpDocumentFixture.Context([], []),
            new CSharpGenerationOptions { RequireSuccessResponseBody = false });

        // Act
        var code = _renderer.Render(builder.BuildMethod(operation));

        // Assert
        code.Should().Contain("if (string.IsNullOrWhiteSpace(responseContent))")
            .And.Contain("statusCodeInt == 202")
            .And.Contain("throw new ApiException(requestUri, httpMethod, statusCode, reasonPhrase, version, null, \"Accepted response body is required\", null)")
            .And.Contain("return default!;");
    }

    /// <summary>Returns the default value for a declared bodyless 202 even when the 2XX range has a typed body.</summary>
    /// <remarks>The exact status takes precedence over the status family and the generated client permits an empty 202.</remarks>
    [Test]
    public void BodylessAcceptedResponse_OverridesTypedWildcard()
    {
        // Arrange
        var operation = OperationWith(
            new IrResponse { StatusCode = "2XX", Type = new IrModelReference { ModelName = "GetItemResponse" } },
            new IrResponse { StatusCode = "202" });

        // Act
        var code = _renderer.Render(_builder.BuildMethod(operation));

        // Assert
        code.Should().Contain("statusCodeInt != 202 && statusCodeInt != 204 && statusCodeInt != 205")
            .And.Contain("return default!;");
    }

    /// <summary>Allows a missing body only when the projected type declares optional presence.</summary>
    /// <remarks>The empty response returns the default value without requiring JSON bytes.</remarks>
    [Test]
    public void OptionalSuccessResponse_AllowsEmptyPayload()
    {
        // Arrange
        var operation = OperationWith(new IrResponse
        {
            StatusCode = "200",
            Type = new IrOptionalType { InnerType = new IrModelReference { ModelName = "GetItemResponse" } },
        });

        // Act
        var code = _renderer.Render(_builder.BuildMethod(operation));

        // Assert
        code.Should().Contain("Task<GetItemResponse?> GetItem(")
            .And.Contain("return default!;")
            .And.Contain("Response deserialization returned null")
            .And.NotContain("Successful response body is required");
    }

    /// <summary>Distinguishes a valid JSON null from an absent response body.</summary>
    /// <remarks>A nullable schema still requires JSON bytes and allows a deserialized null value.</remarks>
    [Test]
    public void NullableSuccessResponse_AcceptsJsonNull()
    {
        // Arrange
        var operation = OperationWith(new IrResponse
        {
            StatusCode = "200",
            Type = new IrNullableType { InnerType = new IrModelReference { ModelName = "GetItemResponse" } },
        });

        // Act
        var code = _renderer.Render(_builder.BuildMethod(operation));

        // Assert
        code.Should().Contain("Successful response body is required")
            .And.NotContain("Response deserialization returned null");
    }

    /// <summary>Preserves the bodyless protocol contract even when the response has a schema.</summary>
    /// <remarks>The generated method adds neither a JSON decoder nor a required-body check.</remarks>
    /// <param name="method">The HTTP request method.</param>
    /// <param name="status">The bodyless success status or a success status on HEAD.</param>
    [TestCase("HEAD", "200")]
    [TestCase("GET", "204")]
    [TestCase("GET", "205")]
    public void BodylessProtocolResponse_SkipsPayloadDecoding(string method, string status)
    {
        // Arrange
        var operation = new IrOperation(OperationWith(new IrResponse
        {
            StatusCode = status,
            Type = new IrModelReference { ModelName = "GetItemResponse" },
        })) { HttpMethod = method };

        // Act
        var code = _renderer.Render(_builder.BuildMethod(operation));

        // Assert
        code.Should().NotContain("ReadFromJsonAsync").And.NotContain("Successful response body is required");
    }

    /// <summary>Reports malformed successful JSON without hiding request cancellation.</summary>
    /// <remarks>The generated handler preserves the HTTP status and excludes the response body and parser details.</remarks>
    [Test]
    public void MalformedSuccessResponse_UsesSafeApiException()
    {
        // Arrange
        var operation = OperationWith(new IrResponse
        {
            StatusCode = "200",
            Type = new IrModelReference { ModelName = "GetItemResponse" },
        });

        // Act
        var code = _renderer.Render(_builder.BuildMethod(operation));

        // Assert
        code.Should().Contain("catch (JsonException)")
            .And.Contain("ReadFromJsonAsync<GetItemResponse>(JsonSerializerOptions.Default, cancellationToken)")
            .And.Contain("throw new ApiException(requestUri, httpMethod, statusCode, reasonPhrase, version, null, \"Successful response body is invalid JSON\", null)")
            .And.NotContain("catch (OperationCanceledException");
    }

    /// <summary>Requires a typed success body and preserves explicitly bodyless status responses.</summary>
    /// <remarks>The generated branch rejects an empty required body and retains the bodyless return path.</remarks>
    /// <param name="status">An exact or wildcard success with a declared JSON body.</param>
    /// <param name="condition">The expected comparison for that declaration.</param>
    [TestCase("200", "statusCodeInt == 200")]
    [TestCase("201", "statusCodeInt == 201")]
    [TestCase("2XX", "statusCodeInt != 202 && statusCodeInt != 204 && statusCodeInt != 205")]
    public void StrictSuccess_RejectsEmptyTypedResponse(string status, string condition)
    {
        // Arrange
        const string requiredBodyMessage = "Successful response body is required";
        const string emptyReturn = "return default!;";
        var builder = new CSharpAstBuilder(new CSharpNamingConverter(), CSharpDocumentFixture.Context([], []),
            new CSharpGenerationOptions { RequireSuccessResponseBody = true });
        var operation = OperationWith(
            new IrResponse { StatusCode = status, Type = new IrModelReference { ModelName = "GetItemResponse" } },
            new IrResponse { StatusCode = "202" },
            new IrResponse { StatusCode = "204" });

        // Act
        var method = builder.BuildMethod(operation);
        var code = _renderer.Render(method);

        // Assert
        code.Should().Contain(condition);
        code.Should().Contain(requiredBodyMessage);
        code.Should().Contain(emptyReturn);
    }

    [Test]
    public void ErrorBranch_GuardsEmptyBody_ThrowsApiExceptionInsteadOfDeserializing()
    {
        // Есть success (200) и объявленная ошибка (400): без guard пустое тело не-2xx улетело бы в
        // JsonSerializer.Deserialize<ErrorType>("") → JsonException. С guard — ApiException.
        var op = OperationWith(
            new IrResponse { StatusCode = "200", Type = new IrModelReference { ModelName = "GetItemResponse" } },
            new IrResponse { StatusCode = "400", Type = new IrModelReference { ModelName = "RestApiErrorResponse" } });

        var code = _renderer.Render(_builder.BuildMethod(op));

        // guard встречается в обеих ветках (успех + ошибка).
        System.Text.RegularExpressions.Regex
            .Matches(code, @"if \(string\.IsNullOrWhiteSpace\(responseContent\)\)")
            .Count.Should().BeGreaterThanOrEqualTo(2);
        code.Should().Contain("throw new ApiException");
    }

    /// <summary>
    /// Verifies that multipart operations delegate to the multipart content factory instead of emitting JSON.
    /// </summary>
    [Test]
    public void MultipartBody_UsesMultipartFactoryInsteadOfJsonSerialization()
    {
        var operation = new IrOperation(OperationWith(new IrResponse { StatusCode = "204" }))
        {
            HttpMethod = "POST",
            RequestBody = new IrRequestBody
            {
                Type = new IrModelReference { ModelName = "ReplaceLogoForm" },
                IsRequired = true,
                ContentType = "multipart/form-data",
            },
        };

        var code = _renderer.Render(_builder.BuildMethod(operation));

        code.Should().Contain("MultipartFormDataContentFactory.Create(request)");
        code.Should().NotContain("JsonSerializer.Serialize(request)");
        code.Should().NotContain("new StringContent(requestJsonContent");
    }
}
