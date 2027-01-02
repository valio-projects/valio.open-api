using FluentAssertions;
using NUnit.Framework;
using ValIO.Core.IR;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Generators.Cpp.Ast.Builders;
using ValIO.Generators.Cpp.Ast.Renderers;
using ValIO.Generators.Cpp.Models;
using ValIO.Generators.Cpp.Tests.TestHelpers;

namespace ValIO.Generators.Cpp.Tests.Builders;

/// <summary>Exercises the shared C++ and Unreal reflection namespace used by generated rule symbols.</summary>
[TestFixture]
public sealed class UEContractRuleNamingTests
{
    /// <summary>Creates a DTO with a native initializer that must reference its own rule group.</summary>
    /// <param name="name">The transformed declaration name.</param>
    /// <param name="original">The original component name used in filenames.</param>
    /// <returns>A model that forces emission of both rule headers.</returns>
    private static IrModel Model(string name, string original) => new()
    {
        Name = name, OriginalName = original,
        Properties = [new()
        {
            Name = "Code", OriginalName = "code", IsRequired = true,
            Type = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.String },
            Constraints = new() { MinLength = 1, DefaultValue = "a" }
        }]
    };

    /// <summary>Creates an operation whose query default and status-specific limit use different owners.</summary>
    /// <param name="name">The transformed operation name.</param>
    /// <param name="original">The operation identifier used in filenames.</param>
    /// <returns>An endpoint on the RC client.</returns>
    private static IrOperation Operation(string name, string original) => new()
    {
        MethodName = name, OriginalMethodName = original, HttpMethod = "GET", Path = "/items",
        PathParameters = [], HeaderParameters = [],
        QueryParameters = [new()
        {
            Name = "Limit", IsRequired = false, DefaultValue = 2,
            Type = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Integer }
        }],
        Responses = [new()
        {
            StatusCode = "200", ContentTypes = ["application/json"],
            Type = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Integer, Constraints = new() { Min = 0 } }
        }]
    };

    /// <summary>Builds a complete module so includes, Blueprint methods and native definitions stay in sync.</summary>
    /// <param name="models">The component models to register.</param>
    /// <param name="operations">The endpoint identifiers sharing the generated module.</param>
    /// <param name="enums">Optional enum dependencies with pre-affix filenames.</param>
    /// <returns>The rendered module-relative outputs.</returns>
    private static IReadOnlyDictionary<string, string> Render(IReadOnlyList<IrModel> models,
        IReadOnlyList<IrOperation>? operations = null, IReadOnlyList<IrEnum>? enums = null)
    {
        var source = CppDocumentContextFactory.Create(models, enums);
        var document = new IrDocument(source.Document)
        {
            Clients = operations is null ? [] : [new IrClient { Name = "RC", Operations = operations }]
        };
        var builder = new CppAstBuilder(new CppGenerationOptions { ModuleApiMacro = "RC_API" }, new(document));
        var renderer = new CppAstRenderer();
        return builder.Build(document).Files.ToDictionary(pair => pair.Key, pair => renderer.Render(pair.Value));
    }

    /// <summary>Rejects distinct component names that produce the same Unreal struct after prefix normalization.</summary>
    [Test]
    public void ModelPrefixCannotHideAnExistingStruct()
    {
        Action render = () => Render([Model("Book", "Book"), Model("FBook", "FBook")]);

        render.Should().Throw<NotSupportedException>().WithMessage("*Unreal type 'FBook'*");
    }

    /// <summary>Checks operation declarations and their pre-affix filenames independently before output can be overwritten.</summary>
    /// <param name="secondName">The second operation's transformed name.</param>
    /// <param name="secondOriginal">The second operation's initial name controlling the output path.</param>
    /// <param name="expected">The conflicting generated declaration or path.</param>
    [TestCase("ReadBooks", "ReadBooks", "Unreal type 'FReadBooksResult'")]
    [TestCase("FetchBooks", "ReadBooks", "Unreal header 'Public/Endpoints/ReadBooks/ReadBooksResult.h'")]
    public void ConflictingOperationsFailBeforeEitherEndpointIsWritten(string secondName, string secondOriginal, string expected)
    {
        Action render = () => Render([], [Operation("readBooks", "readBooks"), Operation(secondName, secondOriginal)]);

        render.Should().Throw<NotSupportedException>().WithMessage($"*{expected}*");
    }

    /// <summary>Fixes a leading digit before testing uniqueness and preserves numeric status code suffixes.</summary>
    [Test]
    public void DigitLeadingOwnersKeepDistinctValidNativeNames()
    {
        var files = Render([Model("_3DS", "3DS"), Model("Field3DS", "Field3DS")],
            [Operation("__7__Read", "Read")]);
        var constants = files["Public/Rules/RCRules.h"];
        constants.Should().Contain("Field3DS_Code_DefaultValue = TEXT(\"a\");")
            .And.Contain("Field3DS_Code_2_DefaultValue = TEXT(\"a\");")
            .And.Contain("Field7Read_Query_Limit_DefaultValue = 2;")
            .And.Contain("Field7Read_Response200_Body_IntegerMin = 0;")
            .And.NotContain("__").And.NotContain(" 3DS_Code_");
        files["Public/Models/3DS.h"].Should().Contain("FRCRules::Field3DS_Code_DefaultValue;");
        files["Public/Models/Field3DS.h"].Should().Contain("FRCRules::Field3DS_Code_2_DefaultValue;");
        files["Public/Rules/RCRulesLibrary.h"].Should().Contain("GetField3DS_Code_2Rules()")
            .And.Contain("GetField7Read_Query_LimitDefaultValue()");
    }

    /// <summary>Protects the original header basename and transformed reflected name independently of casing.</summary>
    /// <param name="name">The generated declaration identifier.</param>
    /// <param name="original">The schema name controlling the model header.</param>
    [TestCase("RCRules", "RCRules")]
    [TestCase("RCRules", "Payload")]
    [TestCase("Payload", "rcRULES")]
    [TestCase("FRCRulesLibrary", "Payload")]
    [TestCase("Payload", "RcRulesLibrary")]
    public void EitherOccupiedModelNameMovesTheEntireRulePair(string name, string original)
    {
        var files = Render([Model(name, original)]);
        files.Keys.Should().NotContain("Public/Rules/RCRules.h").And.NotContain("Public/Rules/RCRulesLibrary.h");
        files["Public/Rules/RCRules2.h"].Should().Contain("struct FRCRules2");
        files["Public/Rules/RCRules2Library.h"].Should().Contain("URCRules2Library")
            .And.Contain("#include \"RCRules2Library.generated.h\"");
        files["Private/Rules/RCRules2Library.cpp"].Should().Contain("#include \"Rules/RCRules2.h\"")
            .And.Contain("URCRules2Library::");
        files.Single(file => file.Key.StartsWith("Public/Models/", StringComparison.Ordinal)).Value.Should()
            .Contain("#include \"../Rules/RCRules2.h\"").And.Contain("FRCRules2::");
    }

    /// <summary>Reserves headers and endpoint classes together before selecting the lowest free suffix.</summary>
    [Test]
    public void EnumHeaderEndpointLibraryAndEndpointFilenameReserveSuccessiveNames()
    {
        var mode = new IrEnum
        {
            Name = "State", OriginalName = "RCRules", BaseType = IrEnumBaseType.String,
            Values = [new() { Name = "Ready", Value = "Ready" }]
        };
        var files = Render([Model("Envelope", "Envelope")],
            [Operation("Rules2", "List"), Operation("Read", "RCRules3Library")], [mode]);
        files["Public/Rules/RCRules4.h"].Should().Contain("struct FRCRules4");
        files["Public/Rules/RCRules4Library.h"].Should().Contain("URCRules4Library");
        files["Public/Models/Envelope.h"].Should().Contain("FRCRules4::Envelope_Code_DefaultValue;");
    }

    /// <summary>Keeps the nullable root's default and registers each constrained alternative under just one name.</summary>
    /// <param name="kind">The composition whose explicit null branch permits a null default.</param>
    [TestCase(IrCompositionKind.OneOf)]
    [TestCase(IrCompositionKind.AnyOf)]
    public void NamedCompositionUsesTheResolvedRootAndOneSetOfBranchRules(IrCompositionKind kind)
    {
        var maybe = new IrModel
        {
            Name = "MaybeText", Properties = [], Constraints = new() { IsExplicitNullDefault = true },
            Composition = new()
            {
                Kind = kind, Types =
                [
                    new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.String, Constraints = new() { MinLength = 1 } },
                    new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Null }
                ]
            }
        };
        var files = Render([maybe]);
        files["Public/Rules/RCRules.h"].Should().Contain("MaybeText_Value_Nullable = true;")
            .And.Contain("MaybeText_Value_HasDefault = true;")
            .And.Contain("MaybeText_Value_DefaultJson = TEXT(\"null\");")
            .And.Contain("MaybeText_Branch1_MinLength = 1;")
            .And.Contain("_MinLength = 1;", Exactly.Once()).And.NotContain("MaybeText_Value_Branch");
        files["Private/Rules/RCRulesLibrary.cpp"].Should()
            .Contain("Result.bNullable = FRCRules::MaybeText_Value_Nullable;")
            .And.Contain("Result.SetDefaultJson(FRCRules::MaybeText_Value_DefaultJson);");
    }
}
