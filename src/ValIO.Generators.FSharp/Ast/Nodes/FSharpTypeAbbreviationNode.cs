using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Visitors;
using ValIO.Generators.FSharp.Ast.Visitors;

namespace ValIO.Generators.FSharp.Ast.Nodes;

/// <summary>Declares a named F# value with the same representation as its underlying type.</summary>
/// <param name="name">The declared abbreviation name.</param>
/// <param name="target">The underlying type preserving the wire shape.</param>
/// <param name="documentation">The optional source documentation.</param>
public sealed class FSharpTypeAbbreviationNode(IdentifierNode name, TypeNode target, CommentNode? documentation = null)
    : DeclarationNode(name, documentation)
{
    /// <summary>Gets the underlying declared type.</summary>
    /// <value>The AST of the shared value representation.</value>
    public TypeNode Target { get; } = target;

    /// <inheritdoc />
    public override IReadOnlyList<AstNode> Children => Documentation is { } documentation
        ? [Name, documentation, Target]
        : [Name, Target];

    /// <inheritdoc />
    public override TResult Accept<TResult>(IAstVisitor<TResult> visitor) =>
        visitor is IFSharpAstVisitor<TResult> fsharp ? fsharp.VisitFSharpTypeAbbreviation(this) : visitor.DefaultVisit(this);

    /// <inheritdoc />
    public override AstNode Clone() => new FSharpTypeAbbreviationNode((IdentifierNode)Name.Clone(), (TypeNode)Target.Clone(),
        (CommentNode?)Documentation?.Clone());
}
