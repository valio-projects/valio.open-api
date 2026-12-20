using System.Collections.Immutable;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Visitors;
using ValIO.Generators.GDScript.Ast.Visitors;

namespace ValIO.Generators.GDScript.Ast.Nodes;

/// <summary>Represents a dictionary literal and preserves key and value evaluation order.</summary>
/// <param name="entries">The key and value pairs, omitted for an empty dictionary.</param>
public sealed class GDScriptDictionaryExpressionNode(
    IReadOnlyList<(ExpressionNode Key, ExpressionNode Value)>? entries = null) : ExpressionNode
{
    /// <summary>Gets the dictionary entries in source order.</summary>
    /// <value>The immutable sequence of pairs.</value>
    public IReadOnlyList<(ExpressionNode Key, ExpressionNode Value)> Entries { get; } =
        entries?.ToImmutableArray() ?? [];

    /// <inheritdoc/>
    public override IReadOnlyList<AstNode> Children =>
        Entries.SelectMany(entry => new AstNode[] { entry.Key, entry.Value }).ToArray();

    /// <inheritdoc/>
    public override TResult Accept<TResult>(IAstVisitor<TResult> visitor) =>
        visitor is IGDScriptAstVisitor<TResult> gd ? gd.VisitDictionaryExpression(this) : visitor.DefaultVisit(this);

    /// <inheritdoc/>
    public override AstNode Clone() => new GDScriptDictionaryExpressionNode(
        Entries.Select(entry => ((ExpressionNode)entry.Key.Clone(), (ExpressionNode)entry.Value.Clone())).ToArray());
}
