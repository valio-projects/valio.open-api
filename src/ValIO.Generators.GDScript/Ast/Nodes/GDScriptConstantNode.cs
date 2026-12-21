using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Visitors;
using ValIO.Generators.GDScript.Ast.Visitors;

namespace ValIO.Generators.GDScript.Ast.Nodes;

/// <summary>Declares a constant whose type can be inferred from its initializer.</summary>
/// <param name="name">The constant identifier.</param>
/// <param name="value">The required initializer expression.</param>
/// <param name="type">Optional explicit type annotation.</param>
/// <param name="documentation">Optional documentation for the constant.</param>
public sealed class GDScriptConstantNode(
    IdentifierNode name,
    ExpressionNode value,
    TypeNode? type = null,
    CommentNode? documentation = null) : DeclarationNode(name, documentation)
{
    /// <summary>Gets the compile-time initializer.</summary>
    /// <value>The expression bound to this constant.</value>
    public ExpressionNode Value { get; } = value;

    /// <summary>Gets the explicit type hint, if any.</summary>
    /// <value>The annotated type or null to leave inference to Godot.</value>
    public TypeNode? Type { get; } = type;

    /// <inheritdoc/>
    public override IReadOnlyList<AstNode> Children =>
        Type is null ? [.. base.Children, Value] : [.. base.Children, Type, Value];

    /// <inheritdoc/>
    public override TResult Accept<TResult>(IAstVisitor<TResult> visitor) =>
        visitor is IGDScriptAstVisitor<TResult> gd ? gd.VisitConstant(this) : visitor.DefaultVisit(this);

    /// <inheritdoc/>
    public override AstNode Clone() => new GDScriptConstantNode(
        (IdentifierNode)Name.Clone(), (ExpressionNode)Value.Clone(), (TypeNode?)Type?.Clone(),
        (CommentNode?)Documentation?.Clone());
}
