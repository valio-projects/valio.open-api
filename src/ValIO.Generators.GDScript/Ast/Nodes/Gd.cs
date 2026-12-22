using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.Ast.Nodes.Statements;
using ValIO.Core.Ast.Nodes.Types;

namespace ValIO.Generators.GDScript.Ast.Nodes;

/// <summary>Builds shared AST fragments for GDScript models, clients and runtime helpers.</summary>
public static class Gd
{
    /// <summary>References a variable, class or built-in function.</summary>
    /// <param name="name">The unqualified identifier.</param>
    /// <returns>An expression referring to the identifier.</returns>
    /// <exception cref="ArgumentException">The identifier is empty.</exception>
    public static IdentifierExpressionNode Id(string name) => new(new IdentifierNode(name));

    /// <summary>Creates a named type hint.</summary>
    /// <param name="name">The type name, optionally qualified by a containing class.</param>
    /// <returns>The type reference.</returns>
    /// <exception cref="ArgumentException">The name is empty.</exception>
    public static SimpleTypeNode TypeOf(string name) => new(new IdentifierNode(name));

    /// <summary>Preserves a string until the renderer escapes its contents.</summary>
    /// <param name="value">The original string.</param>
    /// <returns>The string literal.</returns>
    public static LiteralExpressionNode Str(string value) => new(value, LiteralKind.String);

    /// <summary>Preserves a number for culture-independent rendering.</summary>
    /// <param name="value">The numeric value.</param>
    /// <returns>The numeric literal.</returns>
    public static LiteralExpressionNode Num(object value) => new(value, LiteralKind.Number);

    /// <summary>Creates a boolean literal.</summary>
    /// <param name="value">The truth value.</param>
    /// <returns>The boolean literal.</returns>
    public static LiteralExpressionNode Bool(bool value) => new(value, LiteralKind.Boolean);

    /// <summary>Represents an explicit null value.</summary>
    /// <returns>The null literal.</returns>
    public static LiteralExpressionNode Null() => new(null, LiteralKind.Null);

    /// <summary>Selects a field or method on a receiver.</summary>
    /// <param name="target">The receiver expression.</param>
    /// <param name="name">The member identifier.</param>
    /// <returns>A member access expression.</returns>
    /// <exception cref="ArgumentException">The member name is empty.</exception>
    public static MemberAccessExpressionNode Member(ExpressionNode target, string name) =>
        new(target, new IdentifierNode(name));

    /// <summary>Accesses a dictionary value or an array element.</summary>
    /// <param name="target">The collection expression.</param>
    /// <param name="key">The key or index expression.</param>
    /// <returns>An indexed reference.</returns>
    public static IndexAccessExpressionNode Index(ExpressionNode target, ExpressionNode key) => new(target, key);

    /// <summary>Calls a named function.</summary>
    /// <param name="name">The function identifier.</param>
    /// <param name="args">The arguments in call order.</param>
    /// <returns>The invocation expression.</returns>
    /// <exception cref="ArgumentException">The function name is empty.</exception>
    public static CallExpressionNode Call(string name, params ExpressionNode[] args) => Call(Id(name), args);

    /// <summary>Calls a function selected by an expression.</summary>
    /// <param name="target">The function reference.</param>
    /// <param name="args">The arguments in call order.</param>
    /// <returns>The invocation expression.</returns>
    public static CallExpressionNode Call(ExpressionNode target, params ExpressionNode[] args) => new(target, args);

    /// <summary>Calls a method on a receiver.</summary>
    /// <param name="target">The receiver expression.</param>
    /// <param name="name">The method identifier.</param>
    /// <param name="args">The arguments in call order.</param>
    /// <returns>The invocation expression.</returns>
    /// <exception cref="ArgumentException">The method name is empty.</exception>
    public static CallExpressionNode Invoke(ExpressionNode target, string name, params ExpressionNode[] args) =>
        Call(Member(target, name), args);

    /// <summary>Evaluates an expression for its side effects.</summary>
    /// <param name="value">The expression to execute.</param>
    /// <returns>A standalone statement.</returns>
    public static ExpressionStatementNode Expr(ExpressionNode value) => new(value);

    /// <summary>Assigns a value as a standalone statement.</summary>
    /// <param name="target">The writable reference.</param>
    /// <param name="value">The new value.</param>
    /// <returns>An assignment statement.</returns>
    public static ExpressionStatementNode Assign(ExpressionNode target, ExpressionNode value) =>
        Expr(new BinaryExpressionNode(target, BinaryOperator.Assign, value, isAssignment: true));

    /// <summary>Tests the runtime type of an expression.</summary>
    /// <param name="value">The expression under test.</param>
    /// <param name="name">The class or built-in type name.</param>
    /// <returns>A GDScript type check.</returns>
    /// <exception cref="ArgumentException">The type name is empty.</exception>
    public static BinaryExpressionNode Is(ExpressionNode value, string name) => new(value, BinaryOperator.Is, Id(name));

    /// <summary>Binds a script resource to a local constant for use in type hints and calls.</summary>
    /// <param name="name">The local alias.</param>
    /// <param name="path">The script path as understood by Godot.</param>
    /// <returns>A constant initialized by a preload call.</returns>
    /// <exception cref="ArgumentException">The alias is empty.</exception>
    public static GDScriptConstantNode Preload(string name, string path) =>
        new(new IdentifierNode(name), Call("preload", Str(path)));
}
