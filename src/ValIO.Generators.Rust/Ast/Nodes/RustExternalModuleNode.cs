using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Visitors;
using ValIO.Generators.Rust.Ast.Visitors;

namespace ValIO.Generators.Rust.Ast.Nodes;

/// <summary>Declares a private Rust module stored in a source file relative to the generated client.</summary>
/// <param name="name">The module's local identifier.</param>
/// <param name="sourcePath">The module's relative source path.</param>
public sealed class RustExternalModuleNode(IdentifierNode name, string sourcePath) : DeclarationNode(name)
{
    /// <summary>Gets the path supplied to Rust's module loader.</summary>
    /// <value>The source file relative to the declaring module.</value>
    public string SourcePath { get; } = sourcePath;

    /// <inheritdoc />
    public override TResult Accept<TResult>(IAstVisitor<TResult> visitor) =>
        visitor is IRustAstVisitor<TResult> rust ? rust.VisitRustExternalModule(this) : visitor.DefaultVisit(this);

    /// <inheritdoc />
    public override AstNode Clone() => new RustExternalModuleNode((IdentifierNode)Name.Clone(), SourcePath);
}
