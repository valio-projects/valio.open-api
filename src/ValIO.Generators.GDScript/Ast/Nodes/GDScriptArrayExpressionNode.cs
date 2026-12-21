using System.Collections.Immutable;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Visitors;
using ValIO.Generators.GDScript.Ast.Visitors;

namespace ValIO.Generators.GDScript.Ast.Nodes;

/// <summary>Represents an array literal with ordered expression children.</summary>
/// <param name="items">The elements, omitted for an empty array.</param>
public sealed class GDScriptArrayExpressionNode(IReadOnlyList<ExpressionNode>? items = null) : ExpressionNode
{
    /// <summary>Gets the array elements in evaluation order.</summary>
    /// <value>The immutable element sequence.</value>
    public IReadOnlyList<ExpressionNode> Items { get; } = items?.ToImmutableArray() ?? [];

    /// <inheritdoc/>
    public override IReadOnlyList<AstNode> Children => Items;

    /// <inheritdoc/>
    public override TResult Accept<TResult>(IAstVisitor<TResult> visitor) =>
        visitor is IGDScriptAstVisitor<TResult> gd ? gd.VisitArrayExpression(this) : visitor.DefaultVisit(this);

    /// <inheritdoc/>
    public override AstNode Clone() =>
        new GDScriptArrayExpressionNode(Items.Select(item => (ExpressionNode)item.Clone()).ToArray());
}
