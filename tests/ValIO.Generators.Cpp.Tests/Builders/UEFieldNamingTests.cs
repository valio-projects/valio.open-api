using System.Text.RegularExpressions;
using FluentAssertions;
using NUnit.Framework;
using ValIO.Core.IR;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Generators.Cpp.Ast.Builders;
using ValIO.Generators.Cpp.Ast.Renderers;
using ValIO.Generators.Cpp.Models;

namespace ValIO.Generators.Cpp.Tests.Builders;

/// <summary>Exercises the names visible to a debugger while validating a generated Unreal response.</summary>
[TestFixture]
public sealed class UEFieldNamingTests
{
    /// <summary>A text property requires no extra conversion local.</summary>
    private static readonly IrPrimitiveType Text = new() { PrimitiveKind = IrPrimitiveKind.String };

    /// <summary>A parsed integer requires storage distinct from its JSON field.</summary>
    private static readonly IrPrimitiveType Integer = new() { PrimitiveKind = IrPrimitiveKind.Integer };

    /// <summary>Checks an optional map of arrays of nullable objects while retaining exact wire names and paths.</summary>
    [Test]
    public void NestedFieldsIdentifyTheirParentsAndCollectionRoles()
    {
        var entry = new IrModel { Name = "Entry", Properties = [Property("Id", Integer, "item-id")] };
        var list = new IrArrayType
        {
            ElementType = new IrNullableType { InnerType = new IrModelReference { ModelName = entry.Name } }
        };
        var groups = new IrDictionaryType { KeyType = Text, ValueType = list };
        var source = Render([Property("Groups", new IrOptionalType { InnerType = groups }, "groups.by-name")], entry);
        source.Should().Contain("JsonFieldGroups = FValIOJsonSerializer::TryGetExactField(JsonObject, TEXT(\"groups.by-name\"))")
            .And.Contain("JsonFieldGroupsObject = JsonFieldGroups->AsObject()")
            .And.Contain("for (const auto& JsonFieldGroupsPair : JsonFieldGroupsObject->Values)")
            .And.Contain("JsonFieldGroupsValue = JsonFieldGroupsPair.Value;")
            .And.Contain("for (const auto& JsonFieldGroupsValueItem : JsonFieldGroupsValue->AsArray())")
            .And.Contain("JsonFieldGroupsValueItem->IsNull()")
            .And.Contain("JsonFieldGroupsValueItemObject = JsonFieldGroupsValueItem->AsObject()")
            .And.Contain("JsonFieldGroupsValueItemId = FValIOJsonSerializer::TryGetExactField(JsonFieldGroupsValueItemObject, TEXT(\"item-id\"))")
            .And.Contain("TryGetInt32(JsonFieldGroupsValueItemId, JsonFieldGroupsValueItemIdInteger)")
            .And.Contain("response.SuccessBody.groups.by-name{}[].item-id.invalid_integer")
            .And.NotContain("response.SuccessBody.groups.by-name.missing").And.NotContain("JsonObjectField");
    }

    /// <summary>Protects outer references from same-spelling parsed scalars, collection helpers and nested fields.</summary>
    [Test, SetCulture("tr-TR")]
    public void PropertyNamesCannotShadowConversionsOrEnclosingFields()
    {
        var child = new IrModel { Name = "Child", Properties = [Property("ID", Integer, "id")] };
        var source = Render([
            Property("Count", Integer), Property("CountInteger", Text),
            Property("AmountNumber", Text), Property("Amount", new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Number }),
            Property("Key", new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Uuid }), Property("KeyGuid", Text),
            Property("TagsItem", Text), Property("Tags", new IrArrayType { ElementType = Text }),
            Property("LookupPair", Text), Property("LookupValue", Text),
            Property("Lookup", new IrDictionaryType { KeyType = Text, ValueType = Text }),
            Property("ChildObject", Text), Property("ChildId", Text),
            Property("Child", new IrModelReference { ModelName = child.Name })
        ], child);
        source.Should().Contain("TryGetInt32(JsonFieldCount, JsonFieldCountInteger)")
            .And.Contain("JsonFieldCountInteger_2 = FValIOJsonSerializer::TryGetExactField(")
            .And.Contain("TryGetDouble(JsonFieldAmount, JsonFieldAmountNumber_2)")
            .And.Contain("JsonFieldKeyGuid_2 = FValIOJsonSerializer::TryGetExactField(")
            .And.Contain("for (const auto& JsonFieldTagsItem_2 : JsonFieldTags->AsArray())")
            .And.Contain("JsonFieldLookupValue_2 = JsonFieldLookupPair_2.Value;")
            .And.Contain("JsonFieldChildID_2 = FValIOJsonSerializer::TryGetExactField(JsonFieldChildObject_2, TEXT(\"id\"))");
        Declarations(source).Select(name => name.ToUpperInvariant()).Should().OnlyHaveUniqueItems();
    }

    /// <summary>Ensures schema punctuation, macros and reserved words never enter the C++ identifier namespace verbatim.</summary>
    [Test]
    public void ReservedWordsAndNumericPrefixesStayBehindTheLocalPrefix()
    {
        var source = Render([
            Property("class", Text), Property("return", Text), Property("__FILE__", Text),
            Property("_3d", Text, "3d"), Property("trace_code", Text, "x.trace-code")
        ]);
        source.Should().Contain("JsonFieldClass = ").And.Contain("JsonFieldReturn = ")
            .And.Contain("JsonFieldFILE = ").And.Contain("JsonField3d = ")
            .And.Contain("JsonFieldTraceCode = FValIOJsonSerializer::TryGetExactField(JsonObject, TEXT(\"x.trace-code\"))");
        Declarations(source).Should().HaveCount(5).And.OnlyContain(name => !name.Contains("__"));
    }

    /// <summary>Bounds long paths, disambiguates equal shortened forms and keeps unrelated field order irrelevant.</summary>
    [Test]
    public void LongNamesRemainBoundedAndDeterministicAcrossEmissions()
    {
        var start = "Attachment" + new string('A', 100);
        var end = new string('B', 100) + "Digest";
        var one = Property(start + "One" + end, Integer, "first");
        var two = Property(start + "Two" + end, Integer, "second");
        var source = Render([one, two]);
        var locals = Declarations(source);
        locals.Should().HaveCount(4).And.OnlyHaveUniqueItems();
        locals.Should().OnlyContain(name => name.Length <= 80 && name.StartsWith("JsonFieldAttachment") &&
            name.Contains("Digest") && !name.Contains("__"));
        Declarations(Render([Property("Unrelated", Text), one, two])).Skip(1).Should().Equal(locals);
        Render([one, two]).Should().Be(source);
    }

    /// <summary>Collects declarations separately from uses and from Boolean guard variables.</summary>
    /// <param name="source">The generated endpoint implementation.</param>
    /// <returns>Schema-derived JSON locals in declaration order.</returns>
    private static string[] Declarations(string source) =>
        Regex.Matches(source, @"\b(?:TSharedPtr<FJson(?:Value|Object)>|auto|int32|double|FGuid)&?\s+(JsonField\w+)\b")
            .Select(match => match.Groups[1].Value).ToArray();

    /// <summary>Builds a property with independent native and wire identities.</summary>
    /// <param name="name">The IR name used for the native property.</param>
    /// <param name="type">Schema validated by the generated parser.</param>
    /// <param name="wire">The exact JSON key, defaulting to the native spelling.</param>
    /// <returns>The declared property with optionality controlled by its schema.</returns>
    private static IrProperty Property(string name, IrType type, string? wire = null) =>
        new() { Name = name, OriginalName = wire ?? name, Type = type, IsRequired = true };

    /// <summary>Renders only the parser's owning endpoint to isolate its function-local identifiers.</summary>
    /// <param name="fields">Top-level response properties in schema order.</param>
    /// <param name="nested">Other models referenced by those fields.</param>
    /// <returns>The generated Unreal implementation containing the response parser.</returns>
    private static string Render(IReadOnlyList<IrProperty> fields, params IrModel[] nested)
    {
        var model = new IrModel { Name = "Payload", Properties = fields };
        var operation = new IrOperation
        {
            MethodName = "ReadPayload", HttpMethod = "GET", Path = "/payload",
            PathParameters = [], QueryParameters = [], HeaderParameters = [],
            Responses = [new() { StatusCode = "200", Type = new IrModelReference { ModelName = model.Name } }]
        };
        var client = new IrClient { Name = "Records", Operations = [operation] };
        var document = new IrDocument
        {
            Metadata = new(), Models = [.. nested, model], Enums = [], Clients = [client],
            TypeDependencies = new()
            {
                Dependencies = new Dictionary<string, IReadOnlyList<string>>(),
                TopologicalOrder = [.. nested.Select(item => item.Name), model.Name]
            }
        };
        var builder = new CppAstBuilder(new CppGenerationOptions(), new(document));
        return new CppAstRenderer().Render(builder.BuildEndpointFiles(client, operation).Source);
    }
}
