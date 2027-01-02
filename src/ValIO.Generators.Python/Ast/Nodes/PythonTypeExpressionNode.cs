using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Visitors;
using ValIO.Generators.Python.Ast.Visitors;

namespace ValIO.Generators.Python.Ast.Nodes;

/// <summary>Evaluates a Python type as a runtime value, including generic aliases and unions.</summary>
/// <param name="type">The type passed to a runtime constructor such as Pydantic's TypeAdapter.</param>
public sealed class PythonTypeExpressionNode(TypeNode type) : ExpressionNode
{
    /// <summary>Gets the type evaluated in the generated module.</summary>
    /// <value>The original annotation, independent of method-level return alternatives.</value>
    public TypeNode Type { get; } = type;

    /// <inheritdoc/>
    public override IReadOnlyList<AstNode> Children => [Type];

    /// <inheritdoc/>
    public override TResult Accept<TResult>(IAstVisitor<TResult> visitor) =>
        visitor is IPythonAstVisitor<TResult> python ? python.VisitPythonTypeExpression(this) : visitor.DefaultVisit(this);

    /// <inheritdoc/>
    public override AstNode Clone() => new PythonTypeExpressionNode((TypeNode)Type.Clone());
}
