using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Visitors;
using ValIO.Generators.Swift.Ast.Visitors;

namespace ValIO.Generators.Swift.Ast.Nodes;

/// <summary>Represents a Swift dictionary literal.</summary>
/// <param name="entries">The key and value expressions in source order.</param>
public sealed class SwiftDictionaryExpressionNode(IReadOnlyList<(ExpressionNode Key, ExpressionNode Value)> entries) : ExpressionNode
{
    /// <summary>Gets the dictionary entries.</summary>
    /// <value>The key and value expressions in source order.</value>
    public IReadOnlyList<(ExpressionNode Key, ExpressionNode Value)> Entries { get; } = entries.ToArray();

    /// <inheritdoc/>
    public override IReadOnlyList<AstNode> Children => [.. Entries.SelectMany(entry => new AstNode[] { entry.Key, entry.Value })];

    /// <inheritdoc/>
    public override TResult Accept<TResult>(IAstVisitor<TResult> visitor) =>
        visitor is ISwiftAstVisitor<TResult> swift ? swift.VisitSwiftDictionaryExpression(this) : visitor.DefaultVisit(this);

    /// <inheritdoc/>
    public override AstNode Clone() => new SwiftDictionaryExpressionNode(
        Entries.Select(entry => ((ExpressionNode)entry.Key.Clone(), (ExpressionNode)entry.Value.Clone())).ToArray());
}
