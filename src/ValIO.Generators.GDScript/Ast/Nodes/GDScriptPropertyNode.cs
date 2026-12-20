using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Visitors;
using ValIO.Generators.GDScript.Ast.Visitors;

namespace ValIO.Generators.GDScript.Ast.Nodes;

/// <summary>Represents a property that executes a setter when the caller assigns a value.</summary>
/// <param name="name">The property identifier.</param>
/// <param name="type">The property type hint.</param>
/// <param name="setter">The statements executed on assignment.</param>
/// <param name="documentation">Optional documentation for the property.</param>
/// <param name="parameter">The setter parameter, defaulting to <c>_incoming</c>.</param>
/// <param name="defaultValue">The initializer evaluated without invoking the setter.</param>
public sealed class GDScriptPropertyNode(
    IdentifierNode name,
    TypeNode type,
    BlockNode setter,
    CommentNode? documentation = null,
    IdentifierNode? parameter = null,
    ExpressionNode? defaultValue = null) : DeclarationNode(name, documentation)
{
    /// <summary>Gets the type hint shared by the property and its setter.</summary>
    /// <value>The declared property type.</value>
    public TypeNode Type { get; } = type;

    /// <summary>Gets the identifier bound to the assigned value.</summary>
    /// <value>The setter parameter name.</value>
    public IdentifierNode Parameter { get; } = parameter ?? new IdentifierNode("_incoming");

    /// <summary>Gets the code invoked on assignment.</summary>
    /// <value>The setter body.</value>
    public BlockNode Setter { get; } = setter;

    /// <summary>Gets the initial value used before an explicit assignment.</summary>
    /// <value>The default expression, or null for Godot's implicit initializer.</value>
    public ExpressionNode? DefaultValue { get; } = defaultValue;

    /// <inheritdoc/>
    public override IReadOnlyList<AstNode> Children => DefaultValue is null
        ? [.. base.Children, Type, Parameter, Setter]
        : [.. base.Children, Type, DefaultValue, Parameter, Setter];

    /// <inheritdoc/>
    public override TResult Accept<TResult>(IAstVisitor<TResult> visitor) =>
        visitor is IGDScriptAstVisitor<TResult> gd ? gd.VisitProperty(this) : visitor.DefaultVisit(this);

    /// <inheritdoc/>
    public override AstNode Clone() => new GDScriptPropertyNode(
        (IdentifierNode)Name.Clone(), (TypeNode)Type.Clone(), (BlockNode)Setter.Clone(),
        (CommentNode?)Documentation?.Clone(), (IdentifierNode)Parameter.Clone(), (ExpressionNode?)DefaultValue?.Clone());
}
