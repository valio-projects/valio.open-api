using System.Collections.Immutable;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Visitors;
using ValIO.Generators.GDScript.Ast.Visitors;

namespace ValIO.Generators.GDScript.Ast.Nodes;

/// <summary>Declares a signal with an ordered argument list visible to the Godot editor.</summary>
/// <param name="name">The signal name in the owning script.</param>
/// <param name="parameters">The arguments passed to connected callables.</param>
/// <param name="documentation">Optional documentation presented in the editor.</param>
public sealed class GDScriptSignalNode(
    IdentifierNode name,
    IReadOnlyList<ParameterDeclarationNode> parameters,
    CommentNode? documentation = null) : DeclarationNode(name, documentation)
{
    /// <summary>Gets the parameters in emission order.</summary>
    /// <value>An immutable snapshot of the signal signature.</value>
    public IReadOnlyList<ParameterDeclarationNode> Parameters { get; } = parameters.ToImmutableArray();

    /// <inheritdoc/>
    public override IReadOnlyList<AstNode> Children => [.. base.Children, .. Parameters];

    /// <inheritdoc/>
    public override TResult Accept<TResult>(IAstVisitor<TResult> visitor) =>
        visitor is IGDScriptAstVisitor<TResult> gd ? gd.VisitSignal(this) : visitor.DefaultVisit(this);

    /// <inheritdoc/>
    public override AstNode Clone() => new GDScriptSignalNode((IdentifierNode)Name.Clone(),
        Parameters.Select(parameter => (ParameterDeclarationNode)parameter.Clone()).ToArray(),
        (CommentNode?)Documentation?.Clone());
}
