using System.Collections.Immutable;
using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Visitors;
using ValIO.Generators.Java.Ast.Visitors;

namespace ValIO.Generators.Java.Ast.Nodes;

/// <summary>Represents a Java class with explicit fields, constructor and members in declaration order.</summary>
public sealed class JavaClassDeclarationNode : TypeDeclarationNode
{
    /// <summary>Determines whether derived classes are prohibited.</summary>
    /// <value>True when the renderer should emit <c>final</c>.</value>
    public bool IsFinal { get; }
    /// <summary>Determines whether this class can be instantiated directly.</summary>
    /// <value>True when the renderer should emit <c>abstract</c>.</value>
    public bool IsAbstract { get; }
    /// <summary>Lists the interfaces implemented by this class.</summary>
    /// <value>The Java interface names in declaration order.</value>
    public IReadOnlyList<string> Implements { get; }
    /// <summary>Identifies the class explicitly extended by this declaration.</summary>
    /// <value>The Java superclass name or null for implicit inheritance.</value>
    public string? Extends { get; }

    /// <summary>Lists instance fields emitted before the constructor.</summary>
    /// <value>The ordered field declarations.</value>
    public IReadOnlyList<PropertyDeclarationNode> Fields { get; }

    /// <summary>Provides the constructor parameters and body. The renderer uses the enclosing class name.</summary>
    /// <value>The constructor declaration or null to leave construction implicit.</value>
    public MethodDeclarationNode? Constructor { get; }

    /// <summary>Creates a public Java class with immutable snapshots of the supplied collections.</summary>
    /// <param name="name">The class identifier used for the declaration and constructor.</param>
    /// <param name="isFinal">Whether to prevent subclassing.</param>
    /// <param name="isAbstract">Whether to prevent direct instantiation.</param>
    /// <param name="extends">The optional superclass name.</param>
    /// <param name="implements">The implemented interface names.</param>
    /// <param name="fields">The instance field declarations.</param>
    /// <param name="constructor">The optional constructor parameters and body.</param>
    /// <param name="members">The remaining class members.</param>
    /// <param name="documentation">The class documentation.</param>
    /// <param name="attributes">The class annotations.</param>
    /// <param name="metadata">The generator metadata attached to this node.</param>
    public JavaClassDeclarationNode(
        IdentifierNode name,
        bool isFinal = true,
        bool isAbstract = false,
        string? extends = null,
        IReadOnlyList<string>? implements = null,
        IReadOnlyList<PropertyDeclarationNode>? fields = null,
        MethodDeclarationNode? constructor = null,
        IReadOnlyList<DeclarationNode>? members = null,
        CommentNode? documentation = null,
        IReadOnlyList<AttributeNode>? attributes = null,
        IReadOnlyDictionary<string, object>? metadata = null)
        : base(name, AccessModifier.Public, baseTypes: null, members: members, documentation: documentation, attributes: attributes, metadata: metadata)
    {
        IsFinal = isFinal;
        IsAbstract = isAbstract;
        Extends = extends;
        Implements = implements?.ToImmutableList() ?? ImmutableList<string>.Empty;
        Fields = fields?.ToImmutableList() ?? ImmutableList<PropertyDeclarationNode>.Empty;
        Constructor = constructor;
    }

    /// <inheritdoc/>
    public override IReadOnlyList<AstNode> Children
    {
        get
        {
            var c = new List<AstNode> { Name };
            if (Documentation != null) c.Add(Documentation);
            c.AddRange(Attributes);
            c.AddRange(Fields);
            if (Constructor != null) c.Add(Constructor);
            c.AddRange(Members);
            return c;
        }
    }

    /// <inheritdoc/>
    /// <exception cref="NotSupportedException">The visitor does not implement the Java-specific visitor interface.</exception>
    public override TResult Accept<TResult>(IAstVisitor<TResult> visitor)
    {
        if (visitor is IJavaAstVisitor<TResult> javaVisitor)
            return javaVisitor.VisitJavaClass(this);
        throw new NotSupportedException($"Visitor must implement IJavaAstVisitor<TResult> to visit {nameof(JavaClassDeclarationNode)}.");
    }

    /// <inheritdoc/>
    public override AstNode Clone() => new JavaClassDeclarationNode(
        (IdentifierNode)Name.Clone(),
        IsFinal,
        IsAbstract,
        Extends,
        Implements.ToImmutableList(),
        Fields.Select(f => (PropertyDeclarationNode)f.Clone()).ToImmutableList(),
        Constructor != null ? (MethodDeclarationNode)Constructor.Clone() : null,
        Members.Select(m => (DeclarationNode)m.Clone()).ToImmutableList(),
        Documentation != null ? (CommentNode)Documentation.Clone() : null,
        Attributes.Select(a => (AttributeNode)a.Clone()).ToImmutableList(),
        Metadata.ToImmutableDictionary());
}
