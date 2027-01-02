using System.Collections.Immutable;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Visitors;
using ValIO.Generators.Ruby.Ast.Visitors;

namespace ValIO.Generators.Ruby.Ast.Nodes;

/// <summary>
/// A single Ruby source file (.rb) with <c>require</c> directives and top-level
/// class declarations. The file is rendered with a <c># frozen_string_literal: true</c>
/// pragma at the very top.
/// </summary>
public sealed class RubyFileNode : AstNode
{
    /// <summary>List of <c>require</c> paths (e.g. <c>"faraday"</c>, <c>"json"</c>).</summary>
    public IReadOnlyList<string> Requires { get; }

    /// <summary>Specifies runtime files located relative to this Ruby file.</summary>
    /// <value>Relative module names to load with <c>require_relative</c>.</value>
    public IReadOnlyList<string> RelativeRequires { get; }

    /// <summary>Top-level class declarations.</summary>
    public IReadOnlyList<RubyClassNode> Classes { get; }

    /// <summary>Optional leading file-level documentation comment.</summary>
    public CommentNode? FileDoc { get; }

    public override IReadOnlyList<AstNode> Children
    {
        get
        {
            var children = new List<AstNode>();
            if (FileDoc != null) children.Add(FileDoc);
            children.AddRange(Classes);
            return children;
        }
    }

    /// <summary>Creates a Ruby source file with its load directives and declarations.</summary>
    /// <param name="classes">Top-level class declarations.</param>
    /// <param name="requires">External Ruby modules to load.</param>
    /// <param name="fileDoc">Optional documentation for the file.</param>
    /// <param name="metadata">Additional AST metadata.</param>
    public RubyFileNode(
        IReadOnlyList<RubyClassNode>? classes = null,
        IReadOnlyList<string>? requires = null,
        CommentNode? fileDoc = null,
        IReadOnlyDictionary<string, object>? metadata = null)
        : this([], classes, requires, fileDoc, metadata)
    {
    }

    /// <summary>Creates a Ruby source file that loads generated modules relative to its own location.</summary>
    /// <param name="relativeRequires">Runtime modules located alongside the generated file.</param>
    /// <param name="classes">Top-level class declarations.</param>
    /// <param name="requires">External Ruby modules to load.</param>
    /// <param name="fileDoc">Optional documentation for the file.</param>
    /// <param name="metadata">Additional AST metadata.</param>
    internal RubyFileNode(
        IReadOnlyList<string> relativeRequires,
        IReadOnlyList<RubyClassNode>? classes,
        IReadOnlyList<string>? requires,
        CommentNode? fileDoc = null,
        IReadOnlyDictionary<string, object>? metadata = null)
        : base(metadata)
    {
        Requires = requires?.ToImmutableList() ?? ImmutableList<string>.Empty;
        RelativeRequires = relativeRequires.ToImmutableList();
        Classes = classes?.ToImmutableList() ?? ImmutableList<RubyClassNode>.Empty;
        FileDoc = fileDoc;
    }

    public override TResult Accept<TResult>(IAstVisitor<TResult> visitor)
    {
        if (visitor is IRubyAstVisitor<TResult> rubyVisitor)
            return rubyVisitor.VisitRubyFile(this);
        throw new NotSupportedException("Visitor must implement IRubyAstVisitor<TResult> to visit RubyFileNode");
    }

    /// <inheritdoc/>
    public override AstNode Clone() =>
        new RubyFileNode(
            RelativeRequires,
            Classes.Select(c => (RubyClassNode)c.Clone()).ToImmutableList(),
            Requires.ToImmutableList(),
            FileDoc != null ? (CommentNode)FileDoc.Clone() : null,
            Metadata.ToImmutableDictionary());
}
