using System.Collections.Immutable;
using ValIO.Core.Ast.Visitors;

namespace ValIO.Core.Ast.Nodes.Statements;

/// <summary>Throws an explicit exception or propagates the active exception from a catch block.</summary>
/// <remarks>
/// A missing expression requests the target language's native rethrow. Backends that require a
/// catch variable must use <see cref="RequireExpression"/> and pass that variable in their builder.
/// </remarks>
public sealed class ThrowStatementNode : StatementNode
{
    /// <summary>Gets the exception to throw without replacing the original cause.</summary>
    /// <value>The exception expression, or null to rethrow the current exception.</value>
    public ExpressionNode? Expression { get; }

    /// <inheritdoc />
    public override IReadOnlyList<AstNode> Children
    {
        get
        {
            var children = new List<AstNode>(2);
            if (Documentation is not null)
                children.Add(Documentation);
            if (Expression is not null)
                children.Add(Expression);
            return children;
        }
    }

    /// <summary>Creates a throw or rethrow statement with its source metadata.</summary>
    /// <param name="expression">An exception value, or null for a native rethrow.</param>
    /// <param name="documentation">Optional documentation traversed before the expression.</param>
    /// <param name="metadata">Additional annotations retained by the node and its clones.</param>
    public ThrowStatementNode(
        ExpressionNode? expression = null,
        CommentNode? documentation = null,
        IReadOnlyDictionary<string, object>? metadata = null)
        : base(documentation, metadata)
    {
        Expression = expression;
    }

    /// <summary>Checks that a renderer can preserve the original error in an explicit throw.</summary>
    /// <param name="language">Target language shown in the generation error.</param>
    /// <returns>The expression provided by the builder, typically the catch variable.</returns>
    /// <exception cref="NotSupportedException">The builder omitted the required exception expression.</exception>
    public ExpressionNode RequireExpression(string language) =>
        Expression ?? throw new NotSupportedException(
            $"{language} requires an explicit throw expression. Pass the original exception from the catch clause.");

    /// <inheritdoc />
    public override TResult Accept<TResult>(IAstVisitor<TResult> visitor) => visitor.VisitThrowStatement(this);

    /// <inheritdoc />
    public override AstNode Clone() =>
        new ThrowStatementNode(
            (ExpressionNode?)Expression?.Clone(),
            (CommentNode?)Documentation?.Clone(),
            Metadata.ToImmutableDictionary());
}
