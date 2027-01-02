using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.IR;
using ValIO.Core.Plugins;
using ValIO.Core.Services;
using ValIO.Generators.TypeScript.Ast.Builders;
using ValIO.Generators.TypeScript.Ast.Nodes;
using ValIO.Generators.TypeScript.Ast.Nodes.Expressions;
using ValIO.Generators.TypeScript.Options;
using ValIO.Generators.TypeScript.Tests.TestHelpers;
using ValIO.Tests.Fixtures;

namespace ValIO.Generators.TypeScript.Tests.Integration;

/// <summary>Checks every representation at the metadata, AST, emitted TypeScript and validator boundaries.</summary>
[TestFixture]
public sealed class EnumRepresentationTests
{
    /// <summary>Prevents an unsupported editor option from silently producing a union.</summary>
    [Test]
    public void NormalizesExplicitProfilesAndRejectsUnsupportedAlternatives()
    {
        // Arrange
        var descriptor = new TypeScriptOptionsDescriptor();
        var profile = new Dictionary<string, JsonElement> { ["enumFormat"] = JsonSerializer.SerializeToElement(" CONSTobject ") };

        // Act
        var options = (TypeScriptGenerationOptions)descriptor.ParseOptions(profile, out var accepted)!;
        profile["enumFormat"] = JsonSerializer.SerializeToElement(4);
        descriptor.ParseOptions(profile, out var invalid);
        var typed = descriptor.ValidateOptions(new TypeScriptGenerationOptions { EnumFormat = "literal" });

        // Assert
        accepted.Should().BeEmpty();
        options.EnumFormat.Should().Be(TypeScriptOptionIds.EnumFormat.ConstantObject);
        invalid.Should().Equal("Option 'enumFormat' must be a string");
        typed.Should().ContainSingle().Which.Should().Contain("enumFormat").And.Contain("literal");
    }

    /// <summary>Sanitized name collisions do not erase a member or expose an object prototype setter.</summary>
    [Test]
    public void DisambiguatesSanitizedNamesInTheTypedTree()
    {
        // Arrange
        var model = new IrEnum
        {
            Name = "Mode", BaseType = IrEnumBaseType.String,
            Values = [
                new IrEnumValue { Name = "mode-one", Value = "a" },
                new IrEnumValue { Name = "mode one", Value = "b" },
                new IrEnumValue { Name = "__proto__", Value = "literal" },
                new IrEnumValue { Name = "123", Value = "123" },
            ],
        };
        var builder = new TypeScriptEnumBuilder(new NamingConverter());

        // Act
        var native = builder.Build(model, "enum");
        var constants = builder.Build(model, "constObject");

        // Assert
        var members = native[0].Should().BeOfType<EnumDeclarationNode>().Which.Members;
        var names = members.Select(member => member.Name.Name).ToArray();
        names.Should().Equal("mode_one", "mode_one_2", "__proto___2", "_123");
        var variable = constants[0].Should().BeOfType<VariableDeclarationNode>().Which;
        var fields = variable.Initializer.Should().BeOfType<ObjectLiteralExpressionNode>().Which;
        fields.AsConstAssertion.Should().BeTrue();
        fields.Properties.Should().HaveCount(4);
        constants[1].Should().BeOfType<TypeAliasDeclarationNode>();
    }

    /// <summary>Compiles named values through both direct and barrel imports and exercises runtime schema membership.</summary>
    /// <param name="format">The representation requested from the generator.</param>
    /// <param name="validator">A supported validator for the same wire contract.</param>
    /// <returns>Completion after the generated client and its consumer have been compiled and executed.</returns>
    [TestCase("enum", "zod4")]
    [TestCase("enum", "zod3")]
    [TestCase("enum", "typebox")]
    [TestCase("enum", "valibot")]
    [TestCase("constObject", "zod4")]
    [TestCase("constObject", "zod3")]
    [Category("NodeIntegration")]
    public async Task NamedMembersPreserveLiteralValuesAndOrder(string format, string validator)
    {
        // Arrange
        using var harness = new PipelineTestHarness();
        var document = await OpenApiFixture.LoadAsync("TypeScript/enum-representations.json");
        var consumer = new GeneratedFile("consume-enums.ts", """
            import { Flavor, FlavorValues, Weight, WeightValues, SingleValues, type Item } from "./index";
            export const item: Item = { flavor: FlavorValues[0], weight: WeightValues[0], single: SingleValues[0] };
            export const value: Flavor = item.flavor;
            export const weight: Weight = item.weight;
            export const names: string[] = Object.keys(Flavor);
            export const numeric: string[] = Object.keys(Weight);
            // @ts-expect-error A number encoded as text is a different wire type.
            export const invalid: Weight = "-1";
            // @ts-expect-error An undeclared literal cannot pass as a wire value.
            export const stale: Flavor = "stale";
            """);

        // Act
        var context = await harness.RunAsync(document,
            new TypeScriptGenerationOptions { EnumFormat = format, ValidationLibrary = validator });

        // Assert
        var source = context.GeneratedFiles.Single(file => file.RelativePath == "models/flavor/flavor.ts").Content;
        source.Should().Contain(format == "enum" ? "export enum Flavor" : "export const Flavor");
        await GeneratedTypeScriptCompiler.Compile([.. context.GeneratedFiles, consumer],
            $"{format} wire contracts with {validator}", noUncheckedIndexedAccess: true);
        var output = await GeneratedTypeScriptRuntime.Run(context, $$"""
            const sdk = require(path.join(root, "index.js"));
            const values = ["fresh", "fresh field", "fresh-field", "2", " x ", "x"];
            assert.deepEqual(sdk.FlavorValues, values);
            assert.deepEqual(Object.values(sdk.Flavor), values);
            assert.deepEqual(sdk.WeightValues, [-1, 0, 3]);
            assert.deepEqual(sdk.SingleValues, ["only"]);
            assert.ok(sdk.isWeight(-1));
            assert.ok(!sdk.isWeight("-1"));
            assert.ok(!sdk.isWeight("Weight"));
            assert.ok(!sdk.isWeight(1));
            assert.ok(sdk.isFlavor(" x "));
            assert.ok(!sdk.isFlavor("x "));
            if ("{{validator}}".startsWith("zod")) {
              const { ItemSchema } = require(path.join(root, "models/item/item.schema.js"));
              const input = { flavor: "2", weight: -1, single: "only" };
              assert.deepEqual(ItemSchema.parse(input), input);
              assert.equal(ItemSchema.safeParse({ ...input, weight: "-1" }).success, false);
              assert.equal(ItemSchema.safeParse({ ...input, flavor: "stale" }).success, false);
            }
            console.log("Named enum values passed");
            """, validator == "typebox" ? "@sinclair/typebox" : validator);
        output.Should().Contain("Named enum values passed");
    }
}
