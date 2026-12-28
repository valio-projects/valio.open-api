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

/// <summary>Checks the debugger-visible results of Unreal predicates in generated endpoints.</summary>
[TestFixture]
public sealed class UEConditionLocalsTests
{
    /// <summary>Verifies that a length range shares a single debugger-visible Unicode count.</summary>
    [Test]
    public void TextRangeMeasuresTheDecodedValueOnlyOnce()
    {
        var source = Render(new()
        {
            StatusCode = "200",
            ContentTypes = ["text/plain"],
            Type = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.String, Constraints = new() { MinLength = 1, MaxLength = 20 } }
        });
        source.Should().Contain("FValIOJsonSerializer::CountCodePoints(DecodedText)", Exactly.Once());
        InOrder(source, "const int32 DecodedTextCodePoints = FValIOJsonSerializer::CountCodePoints(DecodedText);",
            "if (DecodedTextCodePoints <", "response.SuccessBody.min_length",
            "if (DecodedTextCodePoints >", "response.SuccessBody.max_length");
    }

    /// <summary>Keeps a nested JSON field from hiding the length counter of a preceding required string.</summary>
    /// <param name="wireName">The field under the optional nameCode object.</param>
    /// <param name="counter">The expected outer identifier, disambiguated only when the field claims it.</param>
    [TestCase("points", "JsonFieldNameCodePoints2")]
    [TestCase("score", "JsonFieldNameCodePoints")]
    public void TextLengthReservesNestedFieldNames(string wireName, string counter)
    {
        var leaf = char.ToUpperInvariant(wireName[0]) + wireName[1..];
        var code = new IrModel
        {
            Name = "Code", Properties = [new()
            {
                Name = leaf, OriginalName = wireName, IsRequired = true,
                Type = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Integer }
            }]
        };
        var issue = new IrModel
        {
            Name = "Issue", Properties = [
                new() { Name = "Name", OriginalName = "name", IsRequired = true, Constraints = new() { MinLength = 1 },
                    Type = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.String } },
                new() { Name = "NameCode", OriginalName = "nameCode", IsRequired = false,
                    Type = new IrModelReference { ModelName = code.Name } }
            ]
        };
        var source = Render(new() { StatusCode = "200", Type = new IrModelReference { ModelName = issue.Name } }, code, issue);
        var field = "JsonFieldNameCode" + leaf;
        InOrder(source, $"const int32 {counter} = FValIOJsonSerializer::CountCodePoints(JsonFieldName->AsString());",
            $"if ({counter} <", "response.SuccessBody.name.min_length", "if (bIsJsonFieldNameCodeValid)",
            $"const TSharedPtr<FJsonValue> {field} = FValIOJsonSerializer::TryGetExactField(JsonFieldNameCodeObject, TEXT(\"{wireName}\"));",
            $"FValIOJsonSerializer::TryGetInt32({field}, {field}Integer)");
        source.Should().NotContain($"const int32 {field} =");
    }

    /// <summary>Verifies one evaluation per guard and keeps item access behind the validity check.</summary>
    [Test]
    public void ArrayGuardsAndStructConversionUseTheirOriginalResults()
    {
        var record = new IrModel
        {
            Name = "Record", Properties = [new()
            {
                Name = "Codes", OriginalName = "codes", IsRequired = true,
                Type = new IrArrayType { ElementType = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Integer } }
            }]
        };
        var source = Render(new() { StatusCode = "200", Type = new IrModelReference { ModelName = record.Name } }, record);
        InOrder(source, "const bool bIsResponseSuccess = Response.IsSuccess();", "if (bIsResponseSuccess)",
            "for (const auto& JsonFieldCodesItem : JsonFieldCodes->AsArray())",
            "const bool bIsJsonFieldCodesItemValid = JsonFieldCodesItem.IsValid();", "if (!bIsJsonFieldCodesItemValid)",
            "return ValIO::RejectResponse(Out, TEXT(\"response.SuccessBody.codes[].invalid_value\"));",
            "const bool bIsJsonFieldCodesItemNull = JsonFieldCodesItem->IsNull();", "if (bIsJsonFieldCodesItemNull)",
            "return ValIO::RejectResponse(Out, TEXT(\"response.SuccessBody.codes[].null\"));",
            "const bool bJsonFieldCodesItemReadAsInt32 = FValIOJsonSerializer::TryGetInt32(",
            "if (!bJsonFieldCodesItemReadAsInt32)", "response.SuccessBody.codes[].invalid_integer",
            "const bool bJsonObjectConverted = FValIOJsonSerializer::JsonObjectToStruct(",
            "if (!bJsonObjectConverted)", "response.SuccessBody.conversion", "Out.SuccessBody = MoveTemp(DecodedBody);");
        source.Should().Contain("JsonFieldCodesItem.IsValid()", Exactly.Once())
            .And.Contain("JsonFieldCodesItem->IsNull()", Exactly.Once())
            .And.Contain("FValIOJsonSerializer::TryGetInt32(", Exactly.Once())
            .And.Contain("FValIOJsonSerializer::JsonObjectToStruct(", Exactly.Once());
    }

    /// <summary>Distinguishes a valid JSON pointer from a valid date string in the debugger.</summary>
    [Test]
    public void TemporalFormatHasADifferentNameFromPointerValidity()
    {
        var source = Render(new() { StatusCode = "200", Type = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.DateTime } });
        InOrder(source, "const bool bIsJsonValueValid = JsonValue.IsValid();", "if (!bIsJsonValueValid)",
            "const bool bIsJsonValueFormatValid = FValIOTemporal::IsValid(JsonValue->AsString(), TEXT(\"date-time\"));",
            "if (!bIsJsonValueFormatValid)", "response.SuccessBody.invalid_date_time");
        source.Should().Contain("FValIOTemporal::IsValid(", Exactly.Once());
    }

    /// <summary>Evaluates ICU availability only when ICU is enabled and before invoking the regex matcher.</summary>
    [Test]
    public void PatternSupportKeepsTheShortCircuitInOneLocal()
    {
        var text = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.String, Constraints = new() { Pattern = "^abc" } };
        var source = Render(new() { StatusCode = "200", Type = text });
        InOrder(source, "const bool bPatternSupportUnavailable = !UE_ENABLE_ICU || !FInternationalization::IsAvailable();",
            "if (bPatternSupportUnavailable)", "response.SuccessBody.pattern_unavailable",
            "const bool bJsonValueMatchesPattern = FRegexMatcher(", "if (!bJsonValueMatchesPattern)");
        source.Should().Contain("FInternationalization::IsAvailable()", Exactly.Once()).And.Contain(".FindNext()", Exactly.Once());
    }

    /// <summary>Ensures alternate media predicates stay inside the else branch and cannot shadow outer names.</summary>
    [Test]
    public void MediaGuardsPreserveShortCircuitExpressionsAndPointerChecks()
    {
        var value = new IrOptionalType { InnerType = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Integer } };
        var source = Render(new()
        {
            StatusCode = "200", Type = value, ContentTypes = ["application/json", "text/json"],
            MediaTypes = [new() { Name = "application/json", Type = value }, new() { Name = "text/json", Type = value }]
        });
        InOrder(source, "const bool bResponseBodyOmitted = Response.GetContentType().IsEmpty() && Response.BodyBytes.IsEmpty();", "return Out;",
            "const bool bResponseMediaTypeMatches = Response.MatchesContentType(TEXT(\"application/json\")",
            "if (bResponseMediaTypeMatches)", "if (!BodyProperty)",
            "const bool bJsonValueConverted = FValIOJsonSerializer::JsonValueToProperty(", "if (!bJsonValueConverted)",
            "Out.SuccessBody = MoveTemp(DecodedBody);", "else",
            "const bool bResponseMediaTypeMatches2 = Response.MatchesContentType(TEXT(\"text/json\")",
            "if (bResponseMediaTypeMatches2)", "if (!BodyProperty)", "if (!bJsonValueConverted)");
        source.Should().Contain("Response.MatchesContentType(", Exactly.Times(2))
            .And.Contain("FValIOJsonSerializer::JsonValueToProperty(", Exactly.Times(2));
    }

    /// <summary>Generates the real endpoint so the assertions cover both AST construction and C++ rendering.</summary>
    /// <param name="response">The success response to decode.</param>
    /// <param name="models">The referenced models in dependency order.</param>
    /// <returns>The generated Unreal source for a single operation.</returns>
    private static string Render(IrResponse response, params IrModel[] models)
    {
        var operation = new IrOperation
        {
            MethodName = "Read", Path = "/records", HttpMethod = "GET",
            PathParameters = [], QueryParameters = [], HeaderParameters = [], Responses = [response]
        };
        var client = new IrClient { Name = "Records", Operations = [operation] };
        var context = new IrDocumentContext(new IrDocument
        {
            Metadata = new(), Clients = [client], Enums = [], Models = models,
            TypeDependencies = new()
            {
                Dependencies = new Dictionary<string, IReadOnlyList<string>>(),
                TopologicalOrder = models.Select(model => model.Name).ToArray()
            }
        });
        var builder = new CppAstBuilder(new CppGenerationOptions(), context);
        return new CppAstRenderer().Render(builder.BuildEndpointFiles(client, operation).Source);
    }
}
