using System.Collections.Immutable;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Visitors;

namespace ValIO.Core.Ast.Nodes.Types;

/// <summary>
/// Combines the declared constraints of every constituent type, as in <c>A &amp; B &amp; C</c>.
/// </summary>
public sealed class IntersectionTypeNode : TypeNode
{
    /// <summary>
    /// Gets the constituent types before any language-specific simplification.
    /// </summary>
    /// <value>A non-empty immutable snapshot in declaration order.</value>
    public IReadOnlyList<TypeNode> Types { get; }
    
    
    /// <inheritdoc />
    public override IReadOnlyList<AstNode> Children => Types.Cast<AstNode>().ToImmutableList();
    
    /// <summary>
    /// Preserves the intersection and the presence semantics of the outer value.
    /// </summary>
    /// <param name="types">The types a value must satisfy together.</param>
    /// <param name="isNullable">Whether the entire intersection also accepts null.</param>
    /// <param name="isOptional">Whether a containing property may omit this value.</param>
    /// <param name="metadata">Additional schema information used by visitors.</param>
    /// <exception cref="ArgumentException">The list of constituent types is null or empty.</exception>
    public IntersectionTypeNode(
        IReadOnlyList<TypeNode> types,
        bool isNullable = false,
        bool isOptional = false,
        IReadOnlyDictionary<string, object>? metadata = null)
        : base(isNullable, isOptional, metadata)
    {
        if (types == null || types.Count == 0)
            throw new ArgumentException("Intersection type must have at least one type", nameof(types));
        
        Types = types.ToImmutableList();
    }
    
    /// <inheritdoc />
    public override TResult Accept<TResult>(IAstVisitor<TResult> visitor)
    {
        return visitor.VisitIntersectionType(this);
    }
    
    /// <inheritdoc />
    public override AstNode Clone()
    {
        return new IntersectionTypeNode(
            Types.Select(t => (TypeNode)t.Clone()).ToImmutableList(),
            IsNullable,
            IsOptional,
            Metadata.ToImmutableDictionary());
    }
}
