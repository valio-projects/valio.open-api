using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Visitors;
using ValIO.Generators.Dart.Ast.Visitors;

namespace ValIO.Generators.Dart.Ast.Nodes;

/// <summary>Represents a typed Dart map literal.</summary>
/// <param name="keyType">The key type.</param>
/// <param name="valueType">The value type.</param>
/// <param name="entries">The entries in source order.</param>
public sealed class DartMapLiteralNode(TypeNode keyType, TypeNode valueType,
    IReadOnlyList<(ExpressionNode Key, ExpressionNode Value, ExpressionNode? Condition)> entries) : ExpressionNode
{
    /// <summary>Creates a Dart map with unconditional entries.</summary>
    /// <param name="keyType">The map key type.</param>
    /// <param name="valueType">The map value type.</param>
    /// <param name="entries">The entries in source order.</param>
    public DartMapLiteralNode(TypeNode keyType, TypeNode valueType, IReadOnlyList<(ExpressionNode Key, ExpressionNode Value)> entries)
        : this(keyType, valueType, entries.Select(entry => (entry.Key, entry.Value, (ExpressionNode?)null)).ToArray())
    {
    }

    /// <summary>Gets the key type.</summary>
    /// <value>The key type.</value>
    public TypeNode KeyType { get; } = keyType;

    /// <summary>Gets the value type.</summary>
    /// <value>The value type.</value>
    public TypeNode ValueType { get; } = valueType;

    /// <summary>Gets the key/value pairs in source order.</summary>
    /// <value>The entries without their inclusion conditions.</value>
    public IReadOnlyList<(ExpressionNode Key, ExpressionNode Value)> Entries =>
        Elements.Select(entry => (entry.Key, entry.Value)).ToArray();

    /// <summary>Gets the elements and any Dart collection-if expressions in source order.</summary>
    /// <value>The ordered elements with an optional inclusion condition.</value>
    public IReadOnlyList<(ExpressionNode Key, ExpressionNode Value, ExpressionNode? Condition)> Elements { get; } = entries.ToArray();

    /// <inheritdoc/>
    public override IReadOnlyList<AstNode> Children => [KeyType, ValueType, .. Elements.SelectMany(entry => entry.Condition is null
        ? new AstNode[] { entry.Key, entry.Value }
        : [entry.Condition, entry.Key, entry.Value])];

    /// <inheritdoc/>
    public override TResult Accept<TResult>(IAstVisitor<TResult> visitor) =>
        visitor is IDartAstVisitor<TResult> dart
            ? dart.VisitDartMapLiteral(this)
            : visitor.DefaultVisit(this);

    /// <inheritdoc/>
    public override AstNode Clone() => new DartMapLiteralNode((TypeNode)KeyType.Clone(), (TypeNode)ValueType.Clone(),
        Elements.Select(entry => ((ExpressionNode)entry.Key.Clone(), (ExpressionNode)entry.Value.Clone(),
            (ExpressionNode?)entry.Condition?.Clone())).ToArray());
}
