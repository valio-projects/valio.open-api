using System.Collections.Immutable;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Visitors;
using ValIO.Generators.GDScript.Ast.Visitors;

namespace ValIO.Generators.GDScript.Ast.Nodes;

/// <summary>Represents one script resource and its optionally registered global class.</summary>
/// <param name="members">The declarations in source order.</param>
/// <param name="className">The global class name, omitted for scripts referenced only by path.</param>
/// <param name="baseType">The inherited Godot type, defaulting to RefCounted.</param>
/// <param name="documentation">Optional documentation for the script.</param>
/// <param name="isTool">Whether this script can be instantiated from the editor.</param>
public sealed class GDScriptFileNode(
    IReadOnlyList<DeclarationNode> members,
    IdentifierNode? className = null,
    TypeNode? baseType = null,
    CommentNode? documentation = null,
    bool isTool = false) : AstNode
{
    /// <summary>Indicates that this script is safe to run in the editor.</summary>
    /// <value>True for pure data models and enum declarations.</value>
    public bool IsTool { get; } = isTool;

    /// <summary>Gets the declarations owned by this script.</summary>
    /// <value>An immutable snapshot in source order.</value>
    public IReadOnlyList<DeclarationNode> Members { get; } = members.ToImmutableArray();

    /// <summary>Gets the name registered with Godot's global class cache.</summary>
    /// <value>The class identifier or null for a script without a global name.</value>
    public IdentifierNode? ClassName { get; } = className;

    /// <summary>Gets the type extended by this script.</summary>
    /// <value>The type in the extends clause.</value>
    public TypeNode BaseType { get; } = baseType ?? Gd.TypeOf("RefCounted");

    /// <summary>Gets the documentation associated with the script.</summary>
    /// <value>The class description, if supplied.</value>
    public CommentNode? Documentation { get; } = documentation;

    /// <inheritdoc/>
    public override IReadOnlyList<AstNode> Children
    {
        get
        {
            var children = new List<AstNode>();
            if (ClassName is not null) children.Add(ClassName);
            children.Add(BaseType);
            if (Documentation is not null) children.Add(Documentation);
            children.AddRange(Members);
            return children;
        }
    }

    /// <inheritdoc/>
    public override TResult Accept<TResult>(IAstVisitor<TResult> visitor) =>
        visitor is IGDScriptAstVisitor<TResult> gd ? gd.VisitFile(this) : visitor.DefaultVisit(this);

    /// <inheritdoc/>
    public override AstNode Clone() => new GDScriptFileNode(
        Members.Select(member => (DeclarationNode)member.Clone()).ToArray(),
        (IdentifierNode?)ClassName?.Clone(), (TypeNode)BaseType.Clone(), (CommentNode?)Documentation?.Clone(), IsTool);
}
