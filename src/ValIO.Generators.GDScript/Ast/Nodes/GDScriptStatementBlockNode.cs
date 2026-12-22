using System.Collections.Immutable;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Visitors;
using ValIO.Generators.GDScript.Ast.Visitors;

namespace ValIO.Generators.GDScript.Ast.Nodes;

/// <summary>Groups consecutive statements in the enclosing scope without introducing extra indentation.</summary>
/// <param name="statements">The statements in execution order.</param>
public sealed class GDScriptStatementBlockNode(IReadOnlyList<StatementNode> statements) : StatementNode
{
    /// <summary>Gets the sequence of statements inserted at this position.</summary>
    /// <value>The immutable statement sequence.</value>
    public IReadOnlyList<StatementNode> Statements { get; } = statements.ToImmutableArray();

    /// <inheritdoc/>
    public override IReadOnlyList<AstNode> Children => Statements;

    /// <inheritdoc/>
    public override TResult Accept<TResult>(IAstVisitor<TResult> visitor) =>
        visitor is IGDScriptAstVisitor<TResult> gd ? gd.VisitStatementBlock(this) : visitor.DefaultVisit(this);

    /// <inheritdoc/>
    public override AstNode Clone() =>
        new GDScriptStatementBlockNode(Statements.Select(statement => (StatementNode)statement.Clone()).ToArray());
}
