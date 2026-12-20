using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Visitors;
using ValIO.Generators.Dart.Ast.Visitors;

namespace ValIO.Generators.Dart.Ast.Nodes;

/// <summary>References a Dart type in a runtime type test or diagnostic.</summary>
/// <param name="referencedType">The type, including any generic arguments.</param>
public sealed class DartTypeExpressionNode(TypeNode referencedType) : ExpressionNode
{
    /// <summary>Gets the type used as an expression.</summary>
    /// <value>The referenced Dart type.</value>
    public TypeNode ReferencedType { get; } = referencedType;

    /// <inheritdoc/>
    public override IReadOnlyList<AstNode> Children => [ReferencedType];

    /// <inheritdoc/>
    public override TResult Accept<TResult>(IAstVisitor<TResult> visitor) =>
        visitor is IDartAstVisitor<TResult> dart ? dart.VisitDartTypeExpression(this) : visitor.DefaultVisit(this);

    /// <inheritdoc/>
    public override AstNode Clone() => new DartTypeExpressionNode((TypeNode)ReferencedType.Clone());
}
