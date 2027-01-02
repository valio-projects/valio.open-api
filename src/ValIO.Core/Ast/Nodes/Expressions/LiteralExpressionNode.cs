using System.Collections.Immutable;
using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Visitors;

namespace ValIO.Core.Ast.Nodes.Expressions;

/// <summary>A typed literal token retained until the target renderer chooses its spelling.</summary>
public sealed class LiteralExpressionNode : ExpressionNode
{
    /// <summary>Gets the literal data without conflating a null token with the empty string.</summary>
    /// <value>The scalar supplied by the builder, or null for a null literal.</value>
    public object? Value { get; }

    /// <summary>Gets the lexical category used for quoting and escaping.</summary>
    /// <value>The target-independent kind of the literal.</value>
    public LiteralKind LiteralKind { get; }

    /// <inheritdoc />
    public override IReadOnlyList<AstNode> Children => Type is null ? [] : [Type];

    /// <summary>Builds a literal, retaining the empty-text fallback for omitted non-null values.</summary>
    /// <param name="value">The raw token value before target-specific formatting.</param>
    /// <param name="kind">The literal's category. Only a null token retains a missing value.</param>
    /// <param name="type">Optional type annotation visited as a child node.</param>
    /// <param name="metadata">Source information preserved during cloning.</param>
    public LiteralExpressionNode(
        object? value,
        LiteralKind kind,
        TypeNode? type = null,
        IReadOnlyDictionary<string, object>? metadata = null)
        : base(type, metadata)
    {
        Value = kind == LiteralKind.Null ? value : value ?? string.Empty;
        LiteralKind = kind;
    }

    /// <inheritdoc />
    public override TResult Accept<TResult>(IAstVisitor<TResult> visitor) => visitor.VisitLiteralExpression(this);

    /// <inheritdoc />
    public override AstNode Clone() =>
        new LiteralExpressionNode(Value, LiteralKind, (TypeNode?)Type?.Clone(), Metadata.ToImmutableDictionary());
}
