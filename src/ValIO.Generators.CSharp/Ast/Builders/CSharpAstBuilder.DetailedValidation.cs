using System.Globalization;
using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.Ast.Nodes.Statements;
using ValIO.Core.IR;
using ValIO.Core.IR.Constraints;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Generators.CSharp.Ast.Nodes;

namespace ValIO.Generators.CSharp.Ast.Builders;

/// <summary>Projects wire constraints into model attributes and per-operation validation calls.</summary>
public partial class CSharpAstBuilder
{
    /// <summary>Keeps standalone model output independent of HTTP runtime support.</summary>
    /// <value>True when the same generation includes a client.</value>
    internal bool EmitClientValidationRules { get; init; } = true;

    /// <summary>Enables status-specific response header checks only when a declaration requires them.</summary>
    /// <param name="operation">The normalized operation with exact and family responses.</param>
    /// <returns>True when a successful or error status requires at least one header.</returns>
    private bool ValidateResponseHeaders(IrOperation operation) => _options.DetailedValidation &&
        operation.Responses.Any(response => response.Headers.Any(header => header.IsRequired));

    /// <summary>Builds a string or null literal without interpolating schema data into source.</summary>
    /// <param name="value">The original schema text, when supplied.</param>
    /// <returns>The typed literal node.</returns>
    private static LiteralExpressionNode ValidationString(string? value) =>
        new(value, value is null ? LiteralKind.Null : LiteralKind.String);

    /// <summary>Preserves nullability and constraints at each array or dictionary depth.</summary>
    /// <param name="type">The declared schema type before CLR projection.</param>
    /// <param name="required">Whether the outer value must be present.</param>
    /// <param name="constraints">Optional constraints declared directly on the parameter or member.</param>
    /// <returns>Constructor arguments for each rule, starting with the root value.</returns>
    private static IEnumerable<IReadOnlyList<ExpressionNode>> ValidationRuleArguments(
        IrType type, bool required, IrPropertyConstraints? constraints)
    {
        for (var depth = 0; ; depth++)
        {
            var nullable = false;
            while (type is IrNullableType or IrOptionalType)
            {
                constraints ??= type.Constraints;
                nullable |= type is IrNullableType;
                type = type is IrNullableType wrapped ? wrapped.InnerType : ((IrOptionalType)type).InnerType;
            }
            constraints ??= type.Constraints;
            var nullOnly = type is IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Null };
            var arguments = new List<ExpressionNode>
            {
                new LiteralExpressionNode(required, LiteralKind.Boolean),
                new LiteralExpressionNode(nullable || nullOnly, LiteralKind.Boolean),
                new LiteralExpressionNode(depth, LiteralKind.Number)
            };
            if (nullOnly || constraints is not null)
                arguments.Add(new LiteralExpressionNode(nullOnly, LiteralKind.Boolean));
            if (constraints is not null)
            {
                arguments.AddRange([
                    new LiteralExpressionNode(constraints.MinLength ?? -1, LiteralKind.Number),
                    new LiteralExpressionNode(constraints.MaxLength ?? -1, LiteralKind.Number),
                    ValidationString(constraints.Pattern),
                    ValidationString(constraints.Min?.ToString(CultureInfo.InvariantCulture)),
                    ValidationString(constraints.Max?.ToString(CultureInfo.InvariantCulture)),
                    ValidationString(constraints.ExclusiveMin?.ToString(CultureInfo.InvariantCulture)),
                    ValidationString(constraints.ExclusiveMax?.ToString(CultureInfo.InvariantCulture))
                ]);
            }
            yield return arguments;

            if (type is IrArrayType array)
                type = array.ElementType;
            else if (type is IrDictionaryType dictionary)
                type = dictionary.ValueType;
            else
                yield break;
            required = true;
            constraints = null;
        }
    }

    /// <summary>Builds operation rules using the same metadata as generated model properties.</summary>
    /// <param name="type">The parameter or body schema.</param>
    /// <param name="required">Whether the value must be supplied.</param>
    /// <param name="constraints">Optional constraints on a parameter.</param>
    /// <returns>Rule instances for the whole value and nested elements.</returns>
    private static IEnumerable<ExpressionNode> ValidationRules(
        IrType type, bool required, IrPropertyConstraints? constraints = null) =>
        ValidationRuleArguments(type, required, constraints).Select(arguments =>
            new CallExpressionNode(new IdentifierExpressionNode(new IdentifierNode("ApiValidationRuleAttribute")),
                arguments, isNewExpression: true));

    /// <summary>Erases nullable annotations that C# forbids on a typeof operand.</summary>
    /// <param name="type">The underlying OpenAPI type, including null-only schemas.</param>
    /// <returns>A legal runtime type operand for the generated validator.</returns>
    private TypeOfExpressionNode ValidationType(IrType type)
    {
        var target = BuildType(UnwrapNullableOrOptional(type));
        return new TypeOfExpressionNode(target is ValIO.Core.Ast.Nodes.Types.NullableTypeNode nullable
            ? nullable.InnerType : target);
    }

    /// <summary>Targets the validator allocated for just this invocation.</summary>
    /// <param name="local">The method's collision-safe name resolver.</param>
    /// <param name="method">The runtime method to invoke.</param>
    /// <param name="arguments">The AST arguments for this invocation.</param>
    /// <param name="result">The typed response for generic readers.</param>
    /// <returns>A call expression bound to the operation-local validator.</returns>
    private static CallExpressionNode ValidationCall(Func<string, string> local, string method,
        IReadOnlyList<ExpressionNode> arguments, TypeNode? result = null) =>
        new(new MemberAccessExpressionNode(new IdentifierExpressionNode(new IdentifierNode(local("validation"))),
            new IdentifierNode(method)), arguments, genericTypeArgument: result);

    /// <summary>Collects independent input failures before composing the URI or touching a stream.</summary>
    /// <param name="operation">The normalized operation with collision-free parameter names.</param>
    /// <param name="local">The method's collision-safe name resolver.</param>
    /// <returns>The context, checks in wire group order, and a single rejection point.</returns>
    private IEnumerable<StatementNode> BuildDetailedInputChecks(IrOperation operation, Func<string, string> local)
    {
        yield return new VariableDeclarationStatementNode(new IdentifierNode(local("validation")), BuildSimpleType("ApiValidation"),
            new CallExpressionNode(new IdentifierExpressionNode(new IdentifierNode("ApiValidation")), [
                ValidationString(operation.OriginalMethodName),
                new MemberAccessExpressionNode(new IdentifierExpressionNode(new IdentifierNode("this")),
                    new IdentifierNode("ValidationOptions"))
            ], isNewExpression: true));

        foreach (var (group, parameters) in new[]
        {
            ("path", operation.PathParameters), ("query", operation.QueryParameters), ("headers", operation.HeaderParameters)
        })
        {
            foreach (var parameter in parameters)
                yield return new ExpressionStatementNode(ValidationCall(local, "Check", [
                    ValidationString("request." + group), ValidationString(parameter.OriginalName),
                    new IdentifierExpressionNode(new IdentifierNode(parameter.Name)),
                    ValidationType(parameter.Type),
                    .. ValidationRules(parameter.Type, group == "path" || parameter.IsRequired, parameter.Constraints)
                ]));
        }

        if (operation.RequestBody is { } body)
            yield return new ExpressionStatementNode(ValidationCall(local, "Check", [
                ValidationString("request.body"), ValidationString(null),
                new IdentifierExpressionNode(new IdentifierNode("request")),
                ValidationType(body.Type),
                .. ValidationRules(body.Type, body.IsRequired)
            ]));
        yield return new ExpressionStatementNode(ValidationCall(local, "ThrowIfInvalid", []));

        if (ValidateResponseHeaders(operation))
        {
            // An explicit declaration with no required headers overrides a status family.
            foreach (var response in operation.Responses)
                yield return new ExpressionStatementNode(ValidationCall(local, "ExpectHeaders", [
                    ValidationString(response.StatusCode),
                    .. response.Headers.Where(header => header.IsRequired).Select(header => ValidationString(header.Name))
                ]));
        }
    }
}
