using FluentAssertions;
using NUnit.Framework;
using ValIO.Core.IR;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Generators.Cpp.Ast.Builders;
using ValIO.Generators.Cpp.Ast.Renderers;
using ValIO.Generators.Cpp.Models;

namespace ValIO.Generators.Cpp.Tests.Builders;

/// <summary>Verifies the calls that bind Unreal endpoints to the native HTTP plugin.</summary>
[TestFixture]
public sealed class UERequestWireTests
{
    /// <summary>A raw string that the runtime must encode only at the destination boundary.</summary>
    private static readonly IrPrimitiveType Text = new() { PrimitiveKind = IrPrimitiveKind.String };

    /// <summary>A reflected UUID with a canonical HTTP spelling.</summary>
    private static readonly IrPrimitiveType Uuid = new() { PrimitiveKind = IrPrimitiveKind.Uuid };

    /// <summary>A raw file buffer with no text conversion.</summary>
    private static readonly IrPrimitiveType Bytes = new() { PrimitiveKind = IrPrimitiveKind.Binary };

    /// <summary>Checks escaped path literals and a reused string slot that may contain /, ?, #, % or Unicode.</summary>
    [Test]
    public void PathSubstitutionsAreEncodedOnceAndNeverUsedAsFormatStrings()
    {
        var source = Render("/assets/100%/%2F/{asset.key}/{asset.key}.raw",
            path: [new() { Name = "key", OriginalName = "asset.key", Type = Text, IsRequired = true }]).Source;
        source.Should().Contain("#include \"Serialization/ValIOQueryStringBuilder.h\"")
            .And.Contain("FValIOQueryStringBuilder::EncodeComponent(Params.Key)", Exactly.Once())
            .And.Contain("FString(TEXT(\"/assets/100%25/%2F/\")) + Segment0 + TEXT(\"/\") + Segment0 + TEXT(\".raw\")")
            .And.NotContain("FString::Printf").And.NotContain("SetPathParam(").And.NotContain("SetTraceOperation(");
        Render("/assets/10%").Source.Should().Contain("FString(TEXT(\"/assets/10%25\"))");
        Render("/assets/я ?#").Source.Should().Contain("FString(TEXT(\"/assets/%D1%8F%20%3F%23\"))");
        Action undeclared = () => Render("/assets/{missing}");
        undeclared.Should().Throw<NotSupportedException>();
    }

    /// <summary>Escapes simple arrays once per element before reusing the joined value for each placeholder.</summary>
    [Test]
    public void RepeatedSimpleArrayPreservesDelimitersOutsideTheEncodedItems()
    {
        var source = Render("/assets/{keys}/{keys}", path: [new()
        {
            Name = "keys", OriginalName = "keys", Type = new IrArrayType { ElementType = Text },
            IsRequired = true, Style = IrParameterStyle.Simple, Explode = true
        }]).Source;

        source.Should().Contain("Parts0.Add(FValIOQueryStringBuilder::EncodeComponent(Item))", Exactly.Once())
            .And.Contain("const FString Segment0 = FString::Join(Parts0, TEXT(\",\"));", Exactly.Once())
            .And.Contain("FString(TEXT(\"/assets/\")) + Segment0 + TEXT(\"/\") + Segment0")
            .And.NotContain("EncodeComponent(Segment0)");
    }

    /// <summary>Separates the punctuation of an OpenAPI path style from the raw values it delimits.</summary>
    /// <param name="style">The serialization style on the path declaration.</param>
    /// <param name="explode">Whether a collection repeats the prefix between elements.</param>
    /// <param name="prefix">The static, escaped prefix preceding the first element.</param>
    /// <param name="separator">The delimiter between encoded elements.</param>
    [TestCase(IrParameterStyle.Label, false, ".", ",")]
    [TestCase(IrParameterStyle.Label, true, ".", ".")]
    [TestCase(IrParameterStyle.Matrix, false, ";asset%20key=", ",")]
    [TestCase(IrParameterStyle.Matrix, true, ";asset%20key=", ";asset%20key=")]
    public void PathCollectionsEscapeValuesBeforeAddingStyleDelimiters(IrParameterStyle style, bool explode,
        string prefix, string separator)
    {
        var source = Render("/assets/{asset key}/{asset key}", path: [new()
        {
            Name = "keys", OriginalName = "asset key", Type = new IrArrayType { ElementType = Text },
            IsRequired = true, Style = style, Explode = explode
        }]).Source;

        source.Should().Contain("FValIOQueryStringBuilder::EncodeComponent(Item)", Exactly.Once())
            .And.Contain($"FString(TEXT(\"{prefix}\")) + FString::Join(Parts0, TEXT(\"{separator}\"))")
            .And.Contain("FString(TEXT(\"/assets/\")) + Segment0 + TEXT(\"/\") + Segment0");
        if (separator == ".")
            source.Should().Contain("EncodeComponent(Item).Replace(TEXT(\".\"), TEXT(\"%2E\"))");
        else
            source.Should().NotContain("EncodeComponent(Item).Replace(");
    }

    /// <summary>Retains the encoded matrix key while escaping the path value independently.</summary>
    [Test]
    public void MatrixScalarEncodesItsOriginalNameSeparately()
    {
        var source = Render("/assets/{asset%key}", path: [new()
        {
            Name = "key", OriginalName = "asset%key", Type = Text, IsRequired = true, Style = IrParameterStyle.Matrix
        }]).Source;

        source.Should().Contain("FString(TEXT(\";asset%25key=\")) + FValIOQueryStringBuilder::EncodeComponent(Params.Key)");
    }

    /// <summary>Verifies scalar wire values and independent escaping of members of a path collection.</summary>
    [Test, SetCulture("ru-RU")]
    public void GroupedPathUsesWireSpellingAndEncodesArrayElementsBeforeJoining()
    {
        var source = Render("/assets/{key}/{active}/{mode}/{ids}/{count}/{ratio}",
            path: [
                new() { Name = "key", Type = new IrNullableType { InnerType = Uuid }, IsRequired = true },
                new() { Name = "active", Type = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Boolean }, IsRequired = true },
                new() { Name = "mode", Type = new IrModelReference { ModelName = "Mode" }, IsRequired = true },
                new() { Name = "ids", Type = new IrArrayType { ElementType = Text }, IsRequired = true },
                new() { Name = "count", Type = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Long }, IsRequired = true },
                new() { Name = "ratio", Type = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Number }, IsRequired = true }
            ], body: Text).Source;
        source.Should().Contain("EncodeComponent(RouteParams.Key.ToString(EGuidFormats::DigitsWithHyphens))")
            .And.Contain("EncodeComponent((RouteParams.Active ? TEXT(\"true\") : TEXT(\"false\")))")
            .And.Contain("RouteParams.Mode == EMode::Raw ? TEXT(\"raw/v1?#%Москва\")")
            .And.Contain("for (const auto& Item : RouteParams.Ids)")
            .And.Contain("Parts3.Add(FValIOQueryStringBuilder::EncodeComponent(Item))")
            .And.Contain("FString::Join(Parts3, TEXT(\",\"))")
            .And.Contain("EncodeComponent(LexToString(RouteParams.Count))")
            .And.Contain("EncodeComponent(FValIOJsonSerializer::FormatNumber(RouteParams.Ratio))");
    }

    /// <summary>Checks the preserved native callable signature and the per-action cancellation handle.</summary>
    [Test]
    public void BlueprintUsesCancellableDispatchAndKeepsLocalFailureMetadata()
    {
        var (header, _, source) = Render("/assets", headers: [new() { Name = "note", Type = Text, IsRequired = true }], body: Text);
        header.Should().Contain("ExposedAsyncProxy = \"AsyncTask\"")
            .And.Contain("Send(FValIOClientRef Client, const FSaveParams& Params)")
            .And.Contain("FGuid RequestId, FValIOCancelHandle* OutCancel, FValIOStateObserver Observer = {}");
        source.Should().Contain("return SendWithRequestId(Client, Params, FGuid(), nullptr);")
            .And.Contain("SendWithRequestId(Client, State.Params, this->GetRequestId(), &this->GetCancelHandle(), this->GetStateObserver())")
            .And.Contain("Request.StateObserver = MoveTemp(Observer);").And.NotContain("FValIOStateObserver Observer = {}")
            .And.Contain("const bool bIsRequestIdValid = RequestId.IsValid();", Exactly.Once())
            .And.NotContain("FGuid::NewGuid()")
            .And.Contain("if (bIsRequestIdValid)").And.Contain("Request.Meta.RequestId = RequestId;")
            .And.Contain("OutCancel ? Client->SendCancellable(MoveTemp(Request), *OutCancel) : Client->Send(Request)")
            .And.Contain("SetRequestMetadata(Invalid);").And.Contain("Invalid.MarkInvalidRequest(InputError);")
            .And.Contain("SetRequestMetadata(RequestBuilder);").And.Contain("Out.ValidationError = Response.ValidationError;")
            .And.NotContain("FValIOResponse::LocalFailure(").And.NotContain("MakeFulfilledPromise")
            .And.NotContain("SetReadyToDestroy()");
    }

    /// <summary>Checks repeated query keys and simple-style header arrays with their original names.</summary>
    [Test]
    public void QueryAndHeaderCollectionsRetainWireNamesAndStyles()
    {
        var items = new IrArrayType { ElementType = Text };
        var source = Render("/assets",
            query: [
                new() { Name = "keys", OriginalName = "key", Type = items, IsRequired = true },
                new() { Name = "tags", OriginalName = "tag", Type = items, IsRequired = true, Explode = false }
            ],
            headers: [
                new() { Name = "trace", OriginalName = "X-Trace", Type = Uuid, IsRequired = true },
                new() { Name = "modes", OriginalName = "X-Modes", Type = new IrArrayType
                    { ElementType = new IrModelReference { ModelName = "Mode" } }, IsRequired = true },
                new() { Name = "notes", OriginalName = "X-Notes", Type = items, IsRequired = true }
            ]).Source;
        source.Should().Contain("RequestBuilder.AddRepeatedQueryParam(TEXT(\"key\"), QueryValues")
            .And.Contain("RequestBuilder.AddQueryParam(TEXT(\"tag\"), QueryValues")
            .And.Contain("SetHeader(TEXT(\"X-Trace\"), Params.Headers.Trace.ToString(EGuidFormats::DigitsWithHyphens))")
            .And.Contain("Item == EMode::Raw ? TEXT(\"raw/v1?#%Москва\")")
            .And.Contain("SetHeader(TEXT(\"X-Modes\"), FString::Join(HeaderValues")
            .And.Contain("request.header.X-Notes[].carriage_return").And.Contain("request.header.X-Notes[].line_feed");
    }

    /// <summary>Checks reflected JSON property serialization and delegates the resulting request to the client.</summary>
    [Test]
    public void JsonValuesUseReflectedPropertiesAndDelegateSerializationFailuresToTheClient()
    {
        foreach (var type in new IrType[] { Text, new IrArrayType { ElementType = Uuid },
                     new IrDictionaryType { KeyType = Text, ValueType = Text }, new IrModelReference { ModelName = "Mode" } })
        {
            var source = Render("/assets", body: type, contentType: "application/vnd.assets+json").Source;
            source.Should().Contain("SetJsonBodyFromProperty(FindFProperty<FProperty>(Params.StaticStruct(), TEXT(\"Body\")), &Params.Body)")
                .And.Contain("SetContentType(TEXT(\"application/vnd.assets+json\"))")
                .And.Contain("Request = RequestBuilder.Build();").And.Contain("ResponseFuture.Next(&Parse)")
                .And.Contain("Out.ValidationError = Response.ValidationError;")
                .And.NotContain("Request.BodyBytes.IsEmpty()").And.NotContain("SetJsonBodyFromStruct");
        }
        Render("/assets", body: new IrModelReference { ModelName = "Upload" }).Source.Should()
            .Contain("SetJsonBodyFromStruct<FUpload>(Params.Body)");
    }

    /// <summary>Preserves the specified vendor content type on both explicit null and ordinary JSON values.</summary>
    [Test]
    public void NullableJsonPreservesParameterizedMediaOnBothBranches()
    {
        var source = Render("/assets", body: new IrNullableType { InnerType = Text },
            contentType: "application/vnd.assets+json; charset=utf-8").Source;
        source.Should().Contain("SetContentType(TEXT(\"application/vnd.assets+json; charset=utf-8\"))", Exactly.Times(2))
            .And.Contain("SetJsonBody(TEXT(\"null\"))").And.Contain("SetJsonBodyFromProperty");
    }

    /// <summary>Verifies that grouped native byte buffers, text and XML have a real body field and native writer.</summary>
    /// <param name="mediaType">The selected request content type.</param>
    /// <param name="declaration">The expected UE property.</param>
    /// <param name="writer">The expected plugin method call.</param>
    [TestCase("image/png", "TArray<uint8> Body;", "SetBinaryBody(MakeArrayView(Params.Body), TEXT(\"image/png\"))")]
    [TestCase("application/octet-stream", "TArray<uint8> Body;", "SetBinaryBody(MakeArrayView(Params.Body), TEXT(\"application/octet-stream\"))")]
    [TestCase("application/xml", "FString Body;", "SetXmlBody(Params.Body)")]
    [TestCase("text/plain", "FString Body;", "SetPlainTextBody(Params.Body)")]
    [TestCase("text/csv", "FString Body;", "SetPlainTextBody(Params.Body)")]
    public void RawBodiesSurviveGroupingWithPathParameters(string mediaType, string declaration, string writer)
    {
        var (_, parameters, source) = Render("/assets/{key}", path: [new() { Name = "key", Type = Text, IsRequired = true }],
            body: declaration.StartsWith("TArray", StringComparison.Ordinal) ? Bytes : Text, contentType: mediaType);
        parameters.Should().Contain("FSaveRouteParams Route;").And.Contain(declaration);
        source.Should().Contain(writer).And.NotContain("request.body.serialization");
        if (mediaType == "text/csv")
            source.Should().Contain("SetContentType(TEXT(\"text/csv\"))");
    }

    /// <summary>Verifies the non-destructive copy of a multipart file and repeated fields in flat and grouped forms.</summary>
    [Test]
    public void FormPartsPreserveFileMetadataAndRepeatEachArrayValue()
    {
        var form = new IrModelReference { ModelName = "Upload" };
        var multipart = Render("/assets/{key}", path: [new() { Name = "key", Type = Text, IsRequired = true }],
            body: form, contentType: "multipart/form-data").Source;
        multipart.Should().Contain("TArray<uint8> BytesCopy_Payload = Params.Form.Payload;")
            .And.Contain("FormData.AddFile(TEXT(\"file\"), Params.Form.PayloadFileName, MoveTemp(BytesCopy_Payload), Params.Form.MimeType)")
            .And.Contain("for (const auto& Item : Params.Form.Tags)").And.Contain("FormData.AddField(TEXT(\"tag\"), Item)")
            .And.Contain("RequestBuilder.SetMultipartBody(FormData)").And.NotContain("MoveTemp(Params.Form");
        var encoded = Render("/assets", body: new IrModelReference { ModelName = "Fields" },
            contentType: "application/x-www-form-urlencoded").Source;
        encoded.Should().Contain("for (const auto& Item : Params.Body.Tags)")
            .And.Contain("FormFields.Emplace(TEXT(\"tag\"), Item)").And.Contain("RequestBuilder.SetFormFields(FormFields)");
        Action invalid = () => Render("/assets", body: form, contentType: "application/x-www-form-urlencoded");
        invalid.Should().Throw<NotSupportedException>();
    }

    /// <summary>Renders a self-contained synthetic operation and all request declarations used in assertions.</summary>
    /// <param name="route">The OpenAPI path template.</param>
    /// <param name="path">Path substitutions.</param>
    /// <param name="query">Query arguments.</param>
    /// <param name="headers">Header arguments.</param>
    /// <param name="body">The optional body schema.</param>
    /// <param name="contentType">The selected media type.</param>
    /// <returns>The reflected header, argument declarations and endpoint implementation.</returns>
    private static (string Header, string Parameters, string Source) Render(string route, IrParameter[]? path = null,
        IrParameter[]? query = null, IrParameter[]? headers = null, IrType? body = null, string contentType = "application/json")
    {
        var operation = new IrOperation
        {
            MethodName = "Save", Path = route, HttpMethod = "POST",
            PathParameters = path ?? [], QueryParameters = query ?? [], HeaderParameters = headers ?? [],
            RequestBody = body is null ? null : new() { Type = body, IsRequired = true, ContentType = contentType },
            Responses = [new() { StatusCode = "204" }]
        };
        var client = new IrClient { Name = "Assets", Operations = [operation] };
        var tags = new IrProperty { Name = "Tags", OriginalName = "tag", Type = new IrArrayType { ElementType = Text }, IsRequired = true };
        var document = new IrDocument
        {
            Metadata = new(), Clients = [client],
            Enums = [new() { Name = "Mode", BaseType = IrEnumBaseType.String, Values = [new() { Name = "Raw", Value = "raw/v1?#%Москва" }] }],
            Models = [
                new() { Name = "Fields", Properties = [tags] },
                new() { Name = "Upload", Properties = [
                    tags,
                    new() { Name = "Payload", OriginalName = "file", Type = Bytes, IsRequired = true },
                    new() { Name = "PayloadFileName", OriginalName = "fileName", Type = Text, IsRequired = true },
                    new() { Name = "MimeType", OriginalName = "mimeType", Type = Text, IsRequired = true }
                ] }
            ],
            TypeDependencies = new() { Dependencies = new Dictionary<string, IReadOnlyList<string>>(), TopologicalOrder = ["Fields", "Upload"] }
        };
        var builder = new CppAstBuilder(new CppGenerationOptions(), new IrDocumentContext(document));
        var renderer = new CppAstRenderer();
        var (header, source) = builder.BuildEndpointFiles(client, operation);
        return (renderer.Render(header), renderer.Render(builder.BuildParamsHeader(operation, client.Name)), renderer.Render(source));
    }
}
