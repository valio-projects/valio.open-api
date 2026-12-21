using System.Globalization;
using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.Ast.Nodes.Statements;
using ValIO.Core.Ast.Nodes.Types;
using ValIO.Core.IR.Constraints;
using ValIO.Generators.TypeScript.Ast.Nodes;
using ValIO.Generators.TypeScript.Ast.Nodes.Expressions;
using ValIO.Generators.TypeScript.Validation;
using static ValIO.Generators.TypeScript.Validation.ValidationAst;

namespace ValIO.Generators.TypeScript.TypeBox.Ast.Builders;

/// <summary>Combines TypeBox's structural schema with OpenAPI predicates that need different JavaScript semantics.</summary>
/// <remarks>
/// TypeBox 0.34 uses UTF-16 lengths, expressions without Unicode mode and floating-point remainder.
/// The intersection retains the original keywords as metadata without also running those native checks.
/// Its extra member has static type <c>unknown</c>, preserving the inferred type of the structural schema.
/// </remarks>
internal sealed class TypeBoxRuleAst
{
    /// <summary>The callbacks for this particular schema, kept separate from the shared kind registration.</summary>
    private readonly List<ExpressionNode> _checks = [];

    /// <summary>The corresponding JSON Schema keywords for tools inspecting the generated schema.</summary>
    private readonly List<PropertyAssignmentNode> _metadata = [];

    /// <summary>Reports whether a rule requires the shared TypeBox custom-kind runtime.</summary>
    /// <param name="constraints">The constraints attached to one value.</param>
    /// <returns>True for non-native predicates, including decimal comparisons that cannot be rounded.</returns>
    internal static bool RequiresRegistry(IrPropertyConstraints? constraints) => constraints != null &&
        (constraints.MinLength.HasValue || constraints.MaxLength.HasValue || constraints.Pattern != null ||
         constraints.UniqueItems == true || constraints.MultipleOf.HasValue ||
         constraints.Min is { } min && ConstraintPredicates.NeedsExactBound(min) ||
         constraints.Max is { } max && ConstraintPredicates.NeedsExactBound(max) ||
         constraints.ExclusiveMin is { } lower && ConstraintPredicates.NeedsExactBound(lower) ||
         constraints.ExclusiveMax is { } upper && ConstraintPredicates.NeedsExactBound(upper));

    /// <summary>Attaches a shared predicate while retaining the original keyword for consumers.</summary>
    /// <param name="name">The OpenAPI keyword.</param>
    /// <param name="value">The public rule value.</param>
    /// <param name="bound">The value passed to the check, or null for a unary predicate.</param>
    internal void Add(string name, ExpressionNode value, ExpressionNode? bound)
    {
        _metadata.Add(new PropertyAssignmentNode(new IdentifierNode(name), value));
        _checks.Add(ConstraintPredicates.Predicate(name, bound));
    }

    /// <summary>Supplies the exact decimal text to the runtime to avoid a rounded JavaScript literal.</summary>
    /// <param name="name">The numeric keyword.</param>
    /// <param name="bound">The original decimal value from the contract.</param>
    internal void AddDecimal(string name, decimal bound)
    {
        var text = bound.ToString(CultureInfo.InvariantCulture);
        Add(name, new LiteralExpressionNode(text, ConstraintPredicates.NeedsExactBound(bound) ? LiteralKind.String : LiteralKind.Number),
            new LiteralExpressionNode(text, LiteralKind.String));
    }

    /// <summary>Intersects a schema with this value's predicates and keeps each predicate bound to its own schema.</summary>
    /// <param name="schema">The structural schema with native options.</param>
    /// <returns>The original schema when no additional checks are required, otherwise a checked intersection.</returns>
    internal ExpressionNode Apply(ExpressionNode schema)
    {
        if (_checks.Count == 0) return schema;
        var kind = new LiteralExpressionNode("ValIO.Rules.v1", LiteralKind.String);
        var unknown = new SimpleTypeNode(new IdentifierNode("unknown"), isPrimitive: true);
        var callback = new FunctionTypeNode([new ParameterDeclarationNode(new("input"), unknown, isRequired: true)],
            new SimpleTypeNode(new IdentifierNode("boolean"), isPrimitive: true));
        var shape = new TypeLiteralNode([new TypeLiteralMember("rules", new GenericTypeNode(new("Array"), [callback]))]);
        var every = Call(Member(Member(Id("schema"), "rules"), "every"),
            new ArrowFunctionExpressionNode([new ParameterDeclarationNode(new("check"), null, isRequired: true)],
                Call(Id("check"), Id("value"))));
        var register = new CallExpressionNode(Member(Id("TypeRegistry"), "Set"), [kind,
            new ArrowFunctionExpressionNode([
                new ParameterDeclarationNode(new("schema"), null, isRequired: true),
                new ParameterDeclarationNode(new("value"), null, isRequired: true)
            ], every)], genericTypeArgument: shape);
        var initialize = new IfStatementNode(
            new UnaryExpressionNode(UnaryOperator.LogicalNot, Call(Member(Id("TypeRegistry"), "Has"), kind)),
            new BlockNode([new ExpressionStatementNode(register)]));
        var options = Call(Member(Id("Object"), "fromEntries"), new ArrayLiteralExpressionNode([
            new ArrayLiteralExpressionNode([Id("Kind"), kind]),
            new ArrayLiteralExpressionNode([new LiteralExpressionNode("rules", LiteralKind.String), new ArrayLiteralExpressionNode(_checks)])
        ]));
        // TypeBox reports the failing member of an intersection as issue.schema.
        // Keep the original bounds there for detailed diagnostics.
        var annotated = Call(Member(Id("Object"), "assign"), options, new ObjectLiteralExpressionNode(_metadata));
        var rules = new CallExpressionNode(Member(Id("Type"), "Unsafe"), [annotated], genericTypeArgument: unknown);
        var guarded = Call(new ArrowFunctionExpressionNode([], new BlockNode([initialize, new ReturnStatementNode(rules)])));
        return Call(Member(Id("Type"), "Intersect"), new ArrayLiteralExpressionNode([schema, guarded]));
    }
}
