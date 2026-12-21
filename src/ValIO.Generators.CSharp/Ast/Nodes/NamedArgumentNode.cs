using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Visitors;
using ValIO.Generators.CSharp.Ast.Visitors;

namespace ValIO.Generators.CSharp.Ast.Nodes;

/// <summary>Names a constructor argument independently of attribute property assignments.</summary>
/// <param name="name">The declared parameter identifier.</param>
/// <param name="value">The expression bound to that parameter.</param>
public sealed class NamedArgumentNode(IdentifierNode name, ExpressionNode value) : ExpressionNode
{
    /// <summary>Identifies the constructor parameter.</summary>
    /// <value>The parameter's source identifier.</value>
    public IdentifierNode Name { get; } = name;

    /// <summary>Provides the supplied argument.</summary>
    /// <value>The typed expression in the argument position.</value>
    public ExpressionNode Value { get; } = value;

    /// <inheritdoc/>
    public override IReadOnlyList<AstNode> Children => [Name, Value];

    /// <inheritdoc/>
    public override TResult Accept<TResult>(IAstVisitor<TResult> visitor) =>
        visitor is ICSharpAstVisitor<TResult> csharp ? csharp.VisitNamedArgument(this) : visitor.DefaultVisit(this);

    /// <inheritdoc/>
    public override AstNode Clone() => new NamedArgumentNode((IdentifierNode)Name.Clone(), (ExpressionNode)Value.Clone());
}
