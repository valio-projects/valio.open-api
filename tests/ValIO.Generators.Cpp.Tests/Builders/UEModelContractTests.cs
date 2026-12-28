using FluentAssertions;
using NUnit.Framework;
using ValIO.Core.IR;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Generators.Cpp.Ast.Builders;
using ValIO.Generators.Cpp.Ast.Renderers;
using ValIO.Generators.Cpp.Models;

namespace ValIO.Generators.Cpp.Tests.Builders;

/// <summary>Checks that Unreal reflection, validation and Blueprint defaults share the same byte-string contract.</summary>
[TestFixture]
public sealed class UEModelContractTests
{
    /// <summary>The source schema shared across JSON fields and raw transport operations.</summary>
    private static readonly IrPrimitiveType Bytes = new() { PrimitiveKind = IrPrimitiveKind.ByteArray, Format = "byte" };

    /// <summary>Verifies JSON projection without any named declarations to trigger alias resolution.</summary>
    /// <param name="media">The selected JSON representation or the historical unspecified type.</param>
    [TestCase(null)]
    [TestCase("application/json")]
    [TestCase("Application/Vnd.Payload+JSON; charset=utf-8")]
    public void OptionalNullableRootPreservesMissingNullAndEmptyText(string? media)
    {
        var type = new IrOptionalType
        {
            InnerType = new IrNullableType { InnerType = Bytes.WithConstraints(new() { MaxLength = 8 }) }
        };
        var operation = Exchange(type, media);
        var files = Render([], operation);
        files["Public/Endpoints/Exchange/ExchangeParams.h"].Should().Contain("FString Body;")
            .And.Contain("UPROPERTY(Transient, EditAnywhere, BlueprintReadWrite")
            .And.Contain("ValIOOptionalNullablePresence_Body = EValIOFieldPresence::Auto;");
        files["Public/Endpoints/Exchange/ExchangeResult.h"].Should().Contain("FString SuccessBody;")
            .And.Contain("ValIOOptionalNullablePresence_SuccessBody = EValIOFieldPresence::Missing;");
        var source = files["Private/Endpoints/Exchange.cpp"];
        source.Should().Contain("Params.ValIOOptionalNullablePresence_Body != EValIOFieldPresence::Missing")
            .And.Contain("Params.ValIOOptionalNullablePresence_Body != EValIOFieldPresence::Null")
            .And.Contain("FValIOJsonSerializer::IsBase64(Params.Body)")
            .And.Contain("FValIOJsonSerializer::CountCodePoints(Params.Body)")
            .And.Contain("request.body.invalid_base64").And.Contain("Invalid.MarkInvalidRequest(InputError);")
            .And.Contain("Out.ValidationError = Response.ValidationError;").And.NotContain("Request.BodyBytes.IsEmpty()")
            .And.Contain("SetJsonBodyFromProperty").And.Contain("SetJsonBody(TEXT(\"null\"))")
            .And.Contain("Response.GetBodyAsJsonValue()")
            .And.Contain("Out.ValIOOptionalNullablePresence_SuccessBody = EValIOFieldPresence::Null;")
            .And.Contain("response.SuccessBody.expected_string")
            .And.Contain("FValIOJsonSerializer::IsBase64(JsonValue->AsString())")
            .And.Contain("response.SuccessBody.invalid_base64")
            .And.Contain("Out.ValIOOptionalNullablePresence_SuccessBody = EValIOFieldPresence::Value;")
            .And.NotContain("Params.Body.IsEmpty()").And.NotContain("SetBinaryBody")
            .And.NotContain("Out.SuccessBody = Response.BodyBytes").And.NotContain("response.SuccessBody.empty");
        source.IndexOf("request.body.invalid_base64", StringComparison.Ordinal).Should()
            .BeLessThan(source.IndexOf("SetJsonBodyFromProperty", StringComparison.Ordinal));
        source.IndexOf("response.SuccessBody.invalid_base64", StringComparison.Ordinal).Should()
            .BeLessThan(source.IndexOf("JsonValueToProperty", StringComparison.Ordinal));
        operation.RequestBody!.Type.Should().BeSameAs(type);
    }

    /// <summary>Checks UHT-compatible storage and validation of strings at both native and dynamic depths.</summary>
    [Test]
    public void NestedByteAliasesRetainWireKeysAndContainerNullability()
    {
        var alias = new IrModel { Name = "Digest", ScalarType = Bytes, Properties = [] };
        var digest = new IrModelReference { ModelName = alias.Name };
        var nullable = new IrNullableType { InnerType = digest };
        var list = new IrArrayType { ElementType = digest };
        var text = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.String };
        var envelope = new IrModel
        {
            Name = "Envelope", Properties =
            [
                new() { Name = "Hash", OriginalName = "hash", IsRequired = false, Type = nullable },
                new() { Name = "Items", OriginalName = "items", IsRequired = true, Type = list },
                new() { Name = "Lookup", OriginalName = "lookup", IsRequired = true,
                    Type = new IrDictionaryType { KeyType = text, ValueType = digest } },
                new() { Name = "NullableItems", OriginalName = "nullable-items", IsRequired = true,
                    Type = new IrArrayType { ElementType = nullable } },
                new() { Name = "Groups", OriginalName = "groups", IsRequired = true,
                    Type = new IrDictionaryType { KeyType = text, ValueType = list } }
            ]
        };
        var files = Render([alias, envelope], Exchange(new IrModelReference { ModelName = envelope.Name }));
        files["Public/Models/Digest.h"].Should().Contain("using FDigest = FString;");
        files["Public/Models/Envelope.h"].Should().Contain("FString Hash;")
            .And.Contain("ValIOOptionalNullablePresenceX_68617368_Hash = EValIOFieldPresence::Auto;")
            .And.Contain("TArray<FString> Items;").And.Contain("TMap<FString, FString> Lookup;")
            .And.Contain("TArray<FValIOJsonValue> NullableItems;")
            .And.Contain("TMap<FString, FValIOJsonValue> Groups;").And.NotContain("TArray<uint8>");
        var source = files["Private/Endpoints/Exchange.cpp"];
        source.Should().Contain("SetJsonBodyFromStruct<FEnvelope>").And.Contain("JsonObjectToStruct")
            .And.Contain("FValIOJsonSerializer::IsBase64(Params.Body.Hash)").And.NotContain("request.body.hash.missing");
        foreach (var member in new[] { "hash", "items[]", "lookup{}", "nullable-items[]", "groups{}[]" })
        {
            source.Should().Contain($"request.body.{member}.invalid_base64")
                .And.Contain($"response.SuccessBody.{member}.expected_string")
                .And.Contain($"response.SuccessBody.{member}.invalid_base64");
        }
        alias.ScalarType.Should().BeSameAs(Bytes);
        list.ElementType.Should().BeSameAs(digest);
    }

    /// <summary>Proves that projecting a shared JSON alias cannot change an octet-stream writer or download.</summary>
    [Test]
    public void RawBodiesKeepByteStorageWhenTheAliasAlsoAppearsInJson()
    {
        var alias = new IrModel { Name = "Digest", ScalarType = Bytes, Properties = [] };
        var digest = new IrModelReference { ModelName = alias.Name };
        var files = Render([alias], Exchange(digest), Exchange(digest, "application/octet-stream", "Transfer"));
        files["Public/Endpoints/Exchange/ExchangeParams.h"].Should().Contain("FString Body;");
        files["Public/Endpoints/Exchange/ExchangeResult.h"].Should().Contain("FString SuccessBody;");
        files["Public/Endpoints/Transfer/TransferParams.h"].Should().Contain("TArray<uint8> Body;");
        files["Public/Endpoints/Transfer/TransferResult.h"].Should().Contain("TArray<uint8> SuccessBody;");
        files["Private/Endpoints/Transfer.cpp"].Should().Contain("SetBinaryBody(MakeArrayView(Params.Body)")
            .And.Contain("Out.SuccessBody = Response.BodyBytes;")
            .And.NotContain("IsBase64(").And.NotContain("SetJsonBodyFromProperty");
    }

    /// <summary>Prevents an earlier binary operation from owning a nonexistent string initializer.</summary>
    [Test]
    public void SharedDefaultsBindToTheRepresentationWithATypedInitializer()
    {
        var type = Bytes.WithConstraints(new() { DefaultValue = "YQ==" });
        var files = Render([], Exchange(type, "application/octet-stream", "Transfer"), Exchange(type));
        files["Public/Rules/PROBERules.h"].Should().Contain("Exchange_Body_DefaultValue = TEXT(\"YQ==\");")
            .And.NotContain("Transfer_Body_DefaultValue");
        files["Public/Endpoints/Transfer/TransferParams.h"].Should().Contain("TArray<uint8> Body;");
        files["Public/Endpoints/Exchange/ExchangeParams.h"].Should()
            .Contain("FString Body = FPROBERules::Exchange_Body_DefaultValue;");
    }

    /// <summary>Keeps the declared format available to Blueprint callers for all recognized byte-string aliases.</summary>
    /// <param name="format">The normalized format retained by the IR reader.</param>
    [TestCase("byte-array")]
    [TestCase("byte[]")]
    public void AlternateByteSpellingsKeepTheirFormatAndValidator(string format)
    {
        var files = Render([], Exchange(new IrPrimitiveType(Bytes) { Format = format }));
        files["Public/Rules/PROBERules.h"].Should().Contain($"Exchange_Body_Format = TEXT(\"{format}\")");
        files["Private/Endpoints/Exchange.cpp"].Should().Contain("request.body.invalid_base64")
            .And.Contain("response.SuccessBody.invalid_base64");
    }

    /// <summary>Preserves valid empty, padded and unpadded complete quanta as literal Blueprint defaults.</summary>
    /// <param name="value">Canonical Base64 text in the schema.</param>
    [TestCase("")]
    [TestCase("/w==")]
    [TestCase("+/8=")]
    [TestCase("AAEC")]
    public void ByteDefaultsRemainTextAndDoNotForceTransmission(string value)
    {
        var optional = new IrOptionalType { InnerType = Bytes, Constraints = new() { DefaultValue = value } };
        var files = Render([], Exchange(optional));
        files["Public/Rules/PROBERules.h"].Should().Contain("Exchange_Body_Format = TEXT(\"byte\")")
            .And.Contain($"Exchange_Body_DefaultValue = TEXT(\"{value}\");")
            .And.Contain("Exchange_Body_Required = false;").And.Contain("Exchange_Body_HasDefault = true;");
        files["Public/Rules/PROBERulesLibrary.h"].Should().Contain("static FString GetExchange_BodyDefaultValue();");
        files["Public/Endpoints/Exchange/ExchangeParams.h"].Should()
            .Contain("FString Body = FPROBERules::Exchange_Body_DefaultValue;")
            .And.Contain("ValIOOptionalPresence_Body = EValIOFieldPresence::Missing;");
    }

    /// <summary>Rejects malformed data before it can become a generated native or Blueprint initializer.</summary>
    /// <param name="value">Bad length, alphabet, padding, whitespace or nonzero unused bits.</param>
    [TestCase("YQ")]
    [TestCase("_w==")]
    [TestCase("YQ===")]
    [TestCase("Y Q==")]
    [TestCase("YR==")]
    [TestCase("YWJ=")]
    public void InvalidByteDefaultsFailGeneration(string value)
    {
        Action render = () => Render([], Exchange(Bytes.WithConstraints(new() { DefaultValue = value })));
        render.Should().Throw<NotSupportedException>().WithMessage("*canonical Base64*");
    }

    /// <summary>Builds a symmetric endpoint to compare the same schema on both sides of the transport.</summary>
    /// <param name="type">Schema for both the request body and successful response.</param>
    /// <param name="media">The exact declared media type, if any.</param>
    /// <param name="name">Name used in the generated paths and native symbols.</param>
    /// <returns>An operation with no unrelated validation or routing requirements.</returns>
    private static IrOperation Exchange(IrType type, string? media = "application/json", string name = "Exchange") => new()
    {
        MethodName = name, HttpMethod = "POST", Path = "/exchange",
        PathParameters = [], QueryParameters = [], HeaderParameters = [],
        RequestBody = new() { Type = type, IsRequired = true, ContentType = media },
        Responses = [new() { StatusCode = "200", Type = type, ContentTypes = media is null ? [] : [media] }]
    };

    /// <summary>Renders the shared document plan to catch mismatches between independently emitted headers and decoders.</summary>
    /// <param name="models">Declarations available to the schema resolver.</param>
    /// <param name="operations">Operations that share the document's schema and rule indexes.</param>
    /// <returns>Generated C++ text keyed by module-relative filename.</returns>
    private static Dictionary<string, string> Render(IReadOnlyList<IrModel> models, params IrOperation[] operations)
    {
        var document = new IrDocument
        {
            Metadata = new(), Enums = [], Models = models,
            Clients = [new IrClient { Name = "Assets", Operations = operations }],
            TypeDependencies = new()
            {
                Dependencies = new Dictionary<string, IReadOnlyList<string>>(),
                TopologicalOrder = models.Select(model => model.Name).ToArray()
            }
        };
        var builder = new CppAstBuilder(new CppGenerationOptions { ModuleApiMacro = "PROBE_API" }, new(document));
        var renderer = new CppAstRenderer();
        return builder.Build(document).Files.ToDictionary(pair => pair.Key, pair => renderer.Render(pair.Value));
    }
}
