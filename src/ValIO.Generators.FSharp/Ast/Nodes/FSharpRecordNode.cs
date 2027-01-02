using System.Collections.Immutable;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Types;
using ValIO.Core.Ast.Visitors;
using ValIO.Generators.FSharp.Ast.Visitors;

namespace ValIO.Generators.FSharp.Ast.Nodes;

/// <summary>
/// F# record type:
///   <c>type Name = {{ Field1: T1; Field2: T2 }}</c>
/// </summary>
public sealed class FSharpRecordNode : DeclarationNode
{
    /// <summary>Record field (label + type).</summary>
    public sealed class Field : IEquatable<Field>
    {
        /// <summary>Initializes the values carried by this model.</summary>
        /// <param name="Name">The field name in the generated record.</param>
        /// <param name="Type">The syntax node for the field's declared type.</param>
        public Field(string Name, TypeNode Type) : this(Name, Type, null)
        {
        }

        /// <summary>Initializes a field with its declared OpenAPI JSON name.</summary>
        /// <param name="name">The field name in the generated record.</param>
        /// <param name="type">The syntax node for the field's declared type.</param>
        /// <param name="wireName">The exact JSON property name, or null when no override is needed.</param>
        public Field(string name, TypeNode type, string? wireName)
        {
            Name = name;
            Type = type;
            WireName = wireName;
        }

        /// <summary>Gets the field name in the generated record.</summary>
        /// <value>The field name in the generated record.</value>
        public string Name { get; init; }

        /// <summary>Gets the syntax node for the field's declared type.</summary>
        /// <value>The syntax node for the field's declared type.</value>
        public TypeNode Type { get; init; }

        /// <summary>Gets the JSON name to preserve independently of the generated field identifier.</summary>
        /// <value>The original property name or null for a field with no wire representation.</value>
        public string? WireName { get; init; }

        /// <summary>Determines whether another value has the same stored members.</summary>
        /// <param name="other">The instance to compare.</param>
        /// <returns>True when all stored members are equal.</returns>
        public bool Equals(Field? other) => other is not null
            && EqualityComparer<string>.Default.Equals(Name, other.Name)
            && EqualityComparer<TypeNode>.Default.Equals(Type, other.Type)
            && StringComparer.Ordinal.Equals(WireName, other.WireName);

        /// <inheritdoc />
        public override bool Equals(object? obj) => obj is Field other && Equals(other);

        /// <inheritdoc />
        public override int GetHashCode() => HashCode.Combine(Name, Type, WireName);

        /// <summary>Compares two values for equality.</summary>
        /// <param name="left">The first value.</param>
        /// <param name="right">The second value.</param>
        /// <returns>True when both are null or carry the same member values.</returns>
        public static bool operator ==(Field? left, Field? right) => Equals(left, right);

        /// <summary>Compares two values for inequality.</summary>
        /// <param name="left">The first value.</param>
        /// <param name="right">The second value.</param>
        /// <returns>True when the values differ.</returns>
        public static bool operator !=(Field? left, Field? right) => !Equals(left, right);
    }

    /// <summary>Ordered list of record fields.</summary>
    /// <value>Record fields in source order, or an empty list when none were supplied.</value>
    public IReadOnlyList<Field> Fields { get; }

    /// <summary>Enumerates syntax children in declaration order.</summary>
    /// <value>The name, optional comment and field types.</value>
    public override IReadOnlyList<AstNode> Children
    {
        get
        {
            var children = new List<AstNode> { Name };
            if (Documentation != null) children.Add(Documentation);
            foreach (var f in Fields)
                children.Add(f.Type);
            return children;
        }
    }

    /// <summary>Creates a record declaration with a stable snapshot of the field order.</summary>
    /// <param name="name">The generated identifier for the record.</param>
    /// <param name="fields">Field declarations, including their original wire names when known.</param>
    /// <param name="documentation">Optional comment shown above the record.</param>
    /// <param name="metadata">Metadata passed to downstream renderers.</param>
    public FSharpRecordNode(
        IdentifierNode name,
        IReadOnlyList<Field>? fields = null,
        CommentNode? documentation = null,
        IReadOnlyDictionary<string, object>? metadata = null)
        : base(name, documentation, attributes: null, metadata)
    {
        Fields = fields?.ToImmutableList() ?? ImmutableList<Field>.Empty;
    }

    /// <summary>Dispatches this declaration to a visitor that understands F# record fields.</summary>
    /// <typeparam name="TResult">The value produced by the visitor.</typeparam>
    /// <param name="visitor">The language-specific AST visitor.</param>
    /// <returns>The result of visiting this record.</returns>
    /// <exception cref="NotSupportedException">The visitor does not implement the F# record contract.</exception>
    public override TResult Accept<TResult>(IAstVisitor<TResult> visitor)
    {
        if (visitor is IFSharpAstVisitor<TResult> fsVisitor)
            return fsVisitor.VisitFSharpRecord(this);
        throw new NotSupportedException("Visitor must implement IFSharpAstVisitor<TResult> to visit FSharpRecordNode");
    }

    /// <summary>Clones the record and retains each JSON name independently of its F# identifier.</summary>
    /// <returns>A new declaration with independent type nodes, name and documentation.</returns>
    public override AstNode Clone() =>
        new FSharpRecordNode(
            (IdentifierNode)Name.Clone(),
            Fields.Select(f => new Field(f.Name, (TypeNode)f.Type.Clone(), f.WireName)).ToImmutableList(),
            Documentation != null ? (CommentNode)Documentation.Clone() : null,
            Metadata.ToImmutableDictionary());
}
