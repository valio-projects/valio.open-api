using System.Collections.Immutable;
using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.Ast.Nodes.Types;
using ValIO.Core.IR;
using ValIO.Core.IR.Types;
using ValIO.Generators.TypeScript.Valibot.Ast.Builders;
using static ValIO.Generators.TypeScript.Validation.ValidationAst;

namespace ValIO.Generators.TypeScript.Validation;

/// <summary>Parses requests and responses with the same Valibot schemas used for generated models.</summary>
internal sealed class ValibotValidationStrategy : IClientValidationStrategy
{
    /// <summary>Builds inline and named schemas with shared validation semantics.</summary>
    private readonly ValibotAstBuilder _builder;

    /// <summary>Creates a strategy bound to a single configured schema builder.</summary>
    /// <param name="builder">The schema builder for this generation.</param>
    public ValibotValidationStrategy(ValibotAstBuilder builder)
    {
        _builder = builder;
    }

    /// <inheritdoc />
    public bool DetailedValidation { get; init; }

    /// <inheritdoc />
    public bool IsEnabled => true;

    /// <inheritdoc />
    public bool UsesConstraintConstants => false;

    /// <inheritdoc />
    public string? UuidConstName => Options.TypeScriptOptionIds.UuidFormat.RegexConstName;

    /// <inheritdoc />
    public ExpressionNode Validate(IrType type, ExpressionNode input) =>
        Call(Member(Id("v"), "parse"), _builder.BuildSchemaFromIrType(type), input);

    /// <inheritdoc />
    public ExpressionNode BuildSchema(IrType type) => _builder.BuildSchemaFromIrType(type);

    /// <inheritdoc />
    public ExpressionNode BuildParamsSchema(IReadOnlyList<IrParameter> parameters, string? constraintsRefPrefix = null) =>
        _builder.BuildObjectFromParameters(parameters);

    /// <inheritdoc />
    public ExpressionNode ValidateNamed(string schemaName, ExpressionNode input) =>
        Call(Member(Id("v"), "parse"), Id(schemaName), input);

    /// <inheritdoc />
    public IReadOnlyList<ImportNode> RuntimeImports(IReadOnlyCollection<IrType> inlineConstructedTypes, bool hasParams, bool hasNamedSchemaParse) =>
        inlineConstructedTypes.Count > 0 || hasParams || hasNamedSchemaParse
            ? [ValibotImport()]
            : [];

    /// <inheritdoc />
    public IReadOnlyList<ImportNode> SchemaDefinitionImports(IReadOnlyCollection<IrType> definedTypes) =>
        definedTypes.Count > 0 ? [ValibotImport()] : [];

    /// <inheritdoc/>
    public TypeNode? SchemaTypeAnnotation(string validatedTypeName) => OutputSchema(validatedTypeName);

    /// <summary>Types parsed values independently from the unknown inputs inspected by raw object and uniqueness checks.</summary>
    /// <param name="name">The generated declaration matching the schema's output.</param>
    /// <returns>A Valibot schema with a checked, strongly typed output.</returns>
    internal static TypeNode OutputSchema(string name) =>
        new GenericTypeNode(new IdentifierNode("v.GenericSchema"), [
            new SimpleTypeNode(new("unknown"), isPrimitive: true), new SimpleTypeNode(new(name))
        ]);

    /// <summary>Imports the namespace used for Valibot schema declarations and parse calls.</summary>
    /// <returns>The runtime namespace import.</returns>
    private static ImportNode ValibotImport() =>
        new(ImmutableList.Create(new IdentifierNode("v")), "valibot", ImportKind.Namespace);
}
