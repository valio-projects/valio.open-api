using System.Globalization;
using System.Text;
using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.Ast.Nodes.Statements;
using ValIO.Core.Ast.Nodes.Types;
using ValIO.Core.Utilities;
using ValIO.Generators.Php.Ast.Nodes;
using ValIO.Generators.Php.Ast.Visitors;

namespace ValIO.Generators.Php.Ast.Renderers;

/// <summary>
/// Renders the PHP AST using PHP 8.2 classes, promoted readonly properties, and backed enums.
/// </summary>
public sealed class PhpAstRenderer : PhpAstVisitorBase<string>, IPhpAstRenderer
{
    /// <summary>Defines one indentation level in generated source.</summary>
    private const string Indent = "    ";

    /// <inheritdoc />
    public string Render(PhpSourceFileNode node)
    {
        var sb = new StringBuilder();
        sb.Append("<?php\n\n");
        sb.Append("declare(strict_types=1);\n\n");

        if (!string.IsNullOrWhiteSpace(node.Namespace))
        {
            sb.Append($"namespace {node.Namespace};\n\n");
        }

        if (node.Uses.Count > 0)
        {
            foreach (var use in node.Uses.OrderBy(u => u.FullyQualifiedName, StringComparer.Ordinal))
            {
                sb.Append(RenderUseLine(use));
            }
            sb.Append('\n');
        }

        for (int i = 0; i < node.Declarations.Count; i++)
        {
            var decl = node.Declarations[i];
            sb.Append(RenderDeclaration(decl));
            if (i < node.Declarations.Count - 1)
                sb.Append('\n');
        }

        return sb.ToString();
    }

    /// <inheritdoc />
    public override string VisitPhpSourceFile(PhpSourceFileNode node) => Render(node);

    /// <inheritdoc />
    public override string VisitPhpUseStatement(PhpUseStatementNode node) => RenderUseLine(node);

    /// <inheritdoc />
    public override string VisitPhpClassDeclaration(PhpClassDeclarationNode node) => RenderClass(node);

    /// <inheritdoc />
    public override string VisitPhpConstructor(PhpConstructorDeclarationNode node) => RenderConstructor(node, 1);

    /// <inheritdoc />
    public override string VisitEnumDeclaration(EnumDeclarationNode node) => RenderEnum(node);

    /// <inheritdoc />
    public override string VisitInterfaceDeclaration(InterfaceDeclarationNode node) => RenderInterface(node);

    /// <inheritdoc />
    public override string VisitMethodDeclaration(MethodDeclarationNode node) => RenderMethod(node, 1);

    /// <inheritdoc />
    public override string VisitParameterDeclaration(ParameterDeclarationNode node) => RenderParameter(node);

    /// <inheritdoc />
    public override string VisitPropertyDeclaration(PropertyDeclarationNode node) => RenderClassProperty(node, 1);

    /// <inheritdoc />
    public override string VisitEnumMemberDeclaration(EnumMemberDeclarationNode node) => RenderEnumCase(node, 1);

    /// <inheritdoc />
    public override string VisitTypeDeclaration(TypeDeclarationNode node) => VisitDefault(node);

    /// <inheritdoc />
    public override string VisitIdentifier(IdentifierNode node) => node.Name;

    /// <inheritdoc />
    public override string VisitAttribute(AttributeNode node) => $"#[{node.Name.Name}]";

    /// <inheritdoc />
    public override string VisitComment(CommentNode node) => $"// {node.Text}";

    /// <inheritdoc />
    public override string VisitImport(ImportNode node) => "";
    /// <inheritdoc />
    public override string VisitExport(ExportNode node) => Visit(node.Declaration);

    /// <inheritdoc />
    public override string VisitSimpleType(SimpleTypeNode node) => node.Name.Name;

    /// <inheritdoc />
    public override string VisitGenericType(GenericTypeNode node)
    {
        // PHP type declarations carry only the type name. Type arguments belong in PHPDoc.
        return node.Name.Name;
    }

    /// <inheritdoc />
    public override string VisitNullableType(NullableTypeNode node)
    {
        var inner = Visit(node.InnerType);
        if (inner is "mixed" or "null" || inner.StartsWith('?'))
            return inner;
        if (node.InnerType is UnionTypeNode or IntersectionTypeNode)
            return RenderUnion([node.InnerType, new SimpleTypeNode(new IdentifierNode("null"))]);
        return $"?{inner}";
    }

    /// <inheritdoc />
    public override string VisitOptionalType(OptionalTypeNode node) => Visit(node.InnerType);

    /// <inheritdoc />
    public override string VisitArrayType(ArrayTypeNode node) => "array";

    /// <inheritdoc />
    public override string VisitDictionaryType(DictionaryTypeNode node) => "array";

    /// <inheritdoc />
    public override string VisitUnionType(UnionTypeNode node) => RenderUnion(node.Types);

    /// <inheritdoc />
    public override string VisitIntersectionType(IntersectionTypeNode node) =>
        string.Join("&", node.Types.Select(Visit));

    /// <summary>Renders a union using PHP's disjunctive normal form type syntax.</summary>
    /// <param name="types">The union members, including optional and nullable wrappers.</param>
    /// <returns>A legal PHP type declaration with duplicate alternatives removed.</returns>
    private string RenderUnion(IEnumerable<TypeNode> types)
    {
        var alternatives = types.SelectMany(UnionAlternatives).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (alternatives.Length == 0 || alternatives.Contains("mixed", StringComparer.Ordinal))
            return "mixed";
        if (alternatives is [var only] && only.StartsWith('('))
            return only[1..^1];
        return string.Join("|", alternatives);
    }

    /// <summary>Flattens nested unions and gives intersection branches explicit parentheses.</summary>
    /// <param name="type">One union alternative.</param>
    /// <returns>The PHP type tokens contributed by the alternative.</returns>
    private IEnumerable<string> UnionAlternatives(TypeNode type) => type switch
    {
        UnionTypeNode union => union.Types.SelectMany(UnionAlternatives),
        IntersectionTypeNode intersection => [$"({Visit(intersection)})"],
        NullableTypeNode nullable => [.. UnionAlternatives(nullable.InnerType), "null"],
        OptionalTypeNode optional => UnionAlternatives(optional.InnerType),
        _ => [Visit(type)]
    };

    /// <inheritdoc/>
    public override string VisitLiteralExpression(LiteralExpressionNode node) => node.LiteralKind switch
    {
        LiteralKind.String => $"'{EscapeSingleQuoted(node.Value?.ToString() ?? string.Empty)}'",
        LiteralKind.Number => node.Value is null ? "0" : Convert.ToString(node.Value, CultureInfo.InvariantCulture)!,
        LiteralKind.Boolean => (node.Value is bool b && b) ? "true" : "false",
        LiteralKind.Null => "null",
        LiteralKind.Character => $"'{EscapeSingleQuoted(node.Value?.ToString() ?? string.Empty)}'",
        _ => node.Value?.ToString() ?? "null",
    };

    /// <inheritdoc />
    public override string VisitInterpolatedStringExpression(InterpolatedStringExpressionNode node)
    {
        if (node.Parts.All(part => part is LiteralExpressionNode))
        {
            var path = string.Concat(node.Parts.Cast<LiteralExpressionNode>().Select(part => part.Value));
            return Visit(new LiteralExpressionNode(path, LiteralKind.String));
        }

        var format = string.Concat(node.Parts.Select(part => part is LiteralExpressionNode literal
            ? ((string)literal.Value!).Replace("%", "%%", StringComparison.Ordinal)
            : "%s"));
        var args = node.Parts.Where(part => part is not LiteralExpressionNode).Select(Visit);
        var formatLiteral = Visit(new LiteralExpressionNode(format, LiteralKind.String));
        return $"sprintf({formatLiteral}, {string.Join(", ", args)})";
    }

    /// <inheritdoc />
    public override string VisitIdentifierExpression(IdentifierExpressionNode node) => node.Identifier.Name;

    /// <inheritdoc />
    public override string VisitCallExpression(CallExpressionNode node)
    {
        var prefix = node.IsNewExpression ? "new " : "";
        var target = Visit(node.Target);
        var args = string.Join(", ", node.Arguments.Select(Visit));
        return $"{prefix}{target}({args})";
    }

    /// <inheritdoc />
    public override string VisitMemberAccessExpression(MemberAccessExpressionNode node)
    {
        var target = Visit(node.Object);
        return $"{target}->{node.Member.Name}";
    }

    /// <inheritdoc />
    public override string VisitIndexAccessExpression(IndexAccessExpressionNode node) =>
        $"{Visit(node.Object)}[{Visit(node.Index)}]";

    /// <inheritdoc />
    public override string VisitBinaryExpression(BinaryExpressionNode node)
    {
        var op = node.Operator switch
        {
            BinaryOperator.Add => "+",
            BinaryOperator.Subtract => "-",
            BinaryOperator.Multiply => "*",
            BinaryOperator.Divide => "/",
            BinaryOperator.Modulo => "%",
            BinaryOperator.Equal => "===",
            BinaryOperator.NotEqual => "!==",
            BinaryOperator.LessThan => "<",
            BinaryOperator.LessThanOrEqual => "<=",
            BinaryOperator.GreaterThan => ">",
            BinaryOperator.GreaterThanOrEqual => ">=",
            BinaryOperator.LogicalAnd => "&&",
            BinaryOperator.LogicalOr => "||",
            BinaryOperator.Assign => "=",
            BinaryOperator.NullishCoalescing => "??",
            _ => throw new NotSupportedException($"Binary operator {node.Operator} not supported for PHP"),
        };
        return $"({Visit(node.Left)} {op} {Visit(node.Right)})";
    }

    /// <inheritdoc />
    public override string VisitConditionalExpression(ConditionalExpressionNode node) =>
        $"({Visit(node.Condition)} ? {Visit(node.TrueExpression)} : {Visit(node.FalseExpression)})";

    /// <inheritdoc />
    public override string VisitAwaitExpression(AwaitExpressionNode node) => Visit(node.Expression);

    /// <inheritdoc />
    public override string VisitCastExpression(CastExpressionNode node)
    {
        var type = Visit(node.TargetType);
        return $"({type}) {Visit(node.Expression)}";
    }

    /// <inheritdoc />
    public override string VisitBlock(BlockNode node)
    {
        var sb = new StringBuilder();
        sb.Append("{\n");
        foreach (var stmt in node.Statements)
        {
            sb.Append(Indent);
            sb.Append(Visit(stmt));
            sb.Append('\n');
        }
        sb.Append("}");
        return sb.ToString();
    }

    /// <inheritdoc />
    public override string VisitReturnStatement(ReturnStatementNode node) =>
        node.Value == null ? "return;" : $"return {Visit(node.Value)};";

    /// <inheritdoc />
    public override string VisitExpressionStatement(ExpressionStatementNode node) =>
        $"{Visit(node.Expression)};";

    /// <inheritdoc/>
    public override string VisitIfStatement(IfStatementNode node)
    {
        var sb = new StringBuilder();
        var condition = Visit(node.Condition);
        sb.Append("if ").Append(node.Condition is BinaryExpressionNode ? condition : $"({condition})").Append(" {\n");
        foreach (var stmt in node.ThenBlock.Statements)
            AppendStatement(sb, stmt, Indent);
        sb.Append("}");
        return sb.ToString();
    }

    /// <inheritdoc />
    public override string VisitForEachStatement(ForEachStatementNode node)
    {
        var sb = new StringBuilder();
        sb.Append($"foreach ({Visit(node.Collection)} as ${node.Variable.Name}) {{\n");
        foreach (var stmt in node.Body.Statements)
            sb.Append(Indent).Append(Visit(stmt)).Append('\n');
        sb.Append("}");
        return sb.ToString();
    }

    /// <inheritdoc />
    public override string VisitVariableDeclarationStatement(VariableDeclarationStatementNode node)
    {
        var init = node.Initializer != null ? $" = {Visit(node.Initializer)}" : "";
        return $"${node.Name.Name}{init};";
    }

    /// <inheritdoc />
    /// <exception cref="NotSupportedException">The catch binding is missing from an explicit throw.</exception>
    public override string VisitThrowStatement(ThrowStatementNode node) =>
        $"throw {Visit(node.RequireExpression("PHP"))};";

    /// <inheritdoc />
    public override string VisitUsingStatement(UsingStatementNode node) => VisitDefault(node);

    /// <inheritdoc />
    public override string VisitTryCatchStatement(TryCatchStatementNode node)
    {
        var sb = new StringBuilder();
        sb.Append("try {\n");
        foreach (var stmt in node.TryBlock.Statements)
            AppendStatement(sb, stmt, Indent);
        sb.Append("}");
        foreach (var c in node.CatchClauses)
            sb.Append(' ').Append(VisitCatchClause(c));
        if (node.FinallyBlock != null)
        {
            sb.Append(" finally {\n");
            foreach (var stmt in node.FinallyBlock.Statements)
                AppendStatement(sb, stmt, Indent);
            sb.Append("}");
        }
        return sb.ToString();
    }

    /// <inheritdoc />
    public override string VisitCatchClause(CatchClauseNode node)
    {
        var typeStr = node.ExceptionType != null ? Visit(node.ExceptionType) : "\\Throwable";
        var varStr = node.ExceptionVariable != null ? $" ${node.ExceptionVariable.Name}" : "";
        var sb = new StringBuilder();
        sb.Append($"catch ({typeStr}{varStr}) {{\n");
        foreach (var stmt in node.Body.Statements)
            AppendStatement(sb, stmt, Indent);
        sb.Append("}");
        return sb.ToString();
    }

    /// <summary>Renders an import with its optional alias.</summary>
    /// <param name="use">The namespace import.</param>
    /// <returns>One complete PHP use statement.</returns>
    private string RenderUseLine(PhpUseStatementNode use)
    {
        var alias = string.IsNullOrEmpty(use.Alias) ? "" : $" as {use.Alias}";
        return $"use {use.FullyQualifiedName}{alias};\n";
    }

    /// <summary>Selects the renderer for a top-level declaration.</summary>
    /// <param name="decl">The top-level declaration.</param>
    /// <returns>The PHP declaration text.</returns>
    private string RenderDeclaration(DeclarationNode decl) => decl switch
    {
        PhpClassDeclarationNode cls => RenderClass(cls),
        EnumDeclarationNode en      => RenderEnum(en),
        InterfaceDeclarationNode it => RenderInterface(it),
        _                           => Visit(decl),
    };

    /// <summary>Writes the class declaration, constructor and members.</summary>
    /// <param name="node">The PHP class declaration.</param>
    /// <returns>The complete PHP class text.</returns>
    private string RenderClass(PhpClassDeclarationNode node)
    {
        var sb = new StringBuilder();
        if (node.Documentation != null)
            sb.Append(RenderDocBlock(node.Documentation.Text, 0));
        foreach (var attr in node.Attributes)
            sb.Append($"#[{attr.Name.Name}]\n");

        var modifiers = new List<string>();
        if (node.IsAbstract) modifiers.Add("abstract");
        if (node.IsFinal && !node.IsAbstract) modifiers.Add("final");
        if (node.IsReadonly) modifiers.Add("readonly");

        var head = string.Join(' ', modifiers);
        if (head.Length > 0) head += ' ';
        head += $"class {node.Name.Name}";
        if (node.Implements.Count > 0)
            head += " implements " + string.Join(", ", node.Implements);

        sb.Append(head).Append('\n');
        sb.Append("{\n");

        if (node.Constructor != null)
        {
            sb.Append(RenderConstructor(node.Constructor, 1));
            if (node.Members.Count > 0)
                sb.Append('\n');
        }

        for (int i = 0; i < node.Members.Count; i++)
        {
            var m = node.Members[i];
            sb.Append(RenderMember(m, 1));
            if (i < node.Members.Count - 1)
                sb.Append('\n');
        }

        sb.Append("}\n");
        return sb.ToString();
    }

    /// <summary>Selects the renderer for a class or interface member.</summary>
    /// <param name="member">The member declaration.</param>
    /// <param name="indent">The enclosing declaration depth.</param>
    /// <returns>The member's PHP source.</returns>
    private string RenderMember(DeclarationNode member, int indent) => member switch
    {
        PhpConstructorDeclarationNode ctor => RenderConstructor(ctor, indent),
        MethodDeclarationNode m            => RenderMethod(m, indent),
        PropertyDeclarationNode p          => RenderClassProperty(p, indent),
        _                                  => Visit(member),
    };

    /// <summary>Writes a PHP constructor, including promoted properties and their PHPDoc.</summary>
    /// <param name="node">The constructor declaration.</param>
    /// <param name="indent">The enclosing declaration depth.</param>
    /// <returns>The generated constructor source.</returns>
    private string RenderConstructor(PhpConstructorDeclarationNode node, int indent)
    {
        var sb = new StringBuilder();
        var pad = Repeat(Indent, indent);

        var docLines = new List<string>();
        if (node.Documentation != null && !string.IsNullOrWhiteSpace(node.Documentation.Text))
            docLines.Add(node.Documentation.Text);
        foreach (var p in node.PromotedParameters)
        {
            if (!string.IsNullOrEmpty(p.PhpDocType))
                docLines.Add($"@param {p.PhpDocType} ${p.Parameter.Name.Name}");
        }
        if (docLines.Count > 0)
            sb.Append(RenderDocBlock(docLines, indent));

        sb.Append(pad).Append("public function __construct(");
        if (node.PromotedParameters.Count == 0)
        {
            sb.Append(")");
        }
        else
        {
            sb.Append('\n');
            for (int i = 0; i < node.PromotedParameters.Count; i++)
            {
                var p = node.PromotedParameters[i];
                sb.Append(Repeat(Indent, indent + 1));
                sb.Append(RenderPromotedParameter(p));
                sb.Append(",\n");
            }
            sb.Append(pad).Append(')');
        }
        sb.Append(" {\n");
        if (node.Body != null)
        {
            foreach (var stmt in node.Body.Statements)
            {
                sb.Append(Repeat(Indent, indent + 1));
                sb.Append(Visit(stmt));
                sb.Append('\n');
            }
        }
        sb.Append(pad).Append("}\n");
        return sb.ToString();
    }

    /// <summary>Writes a promoted parameter with its visibility, type and default.</summary>
    /// <param name="p">The promoted constructor parameter.</param>
    /// <returns>The parameter text for the constructor signature.</returns>
    private string RenderPromotedParameter(PhpPromotedParameter p)
    {
        var readonlyKw = p.IsReadonly ? "readonly " : "";
        var type = p.Parameter.Type != null ? Visit(p.Parameter.Type) + " " : "";
        var def = p.Parameter.DefaultValue != null ? $" = {Visit(p.Parameter.DefaultValue)}" : "";
        return $"{p.Visibility} {readonlyKw}{type}${p.Parameter.Name.Name}{def}";
    }

    /// <summary>Writes a PHP property declaration and its documentation.</summary>
    /// <param name="node">The property declaration.</param>
    /// <param name="indent">The enclosing declaration depth.</param>
    /// <returns>The property source.</returns>
    private string RenderClassProperty(PropertyDeclarationNode node, int indent)
    {
        var sb = new StringBuilder();
        var pad = Repeat(Indent, indent);
        if (node.Documentation != null && !string.IsNullOrWhiteSpace(node.Documentation.Text))
            sb.Append(RenderDocBlock(node.Documentation.Text, indent));
        var typeStr = Visit(node.Type);
        var readonlyKw = node.IsReadOnly ? "readonly " : "";
        var def = node.DefaultValue != null ? $" = {Visit(node.DefaultValue)}" : "";
        sb.Append(pad).Append($"public {readonlyKw}{typeStr} ${node.Name.Name}{def};\n");
        return sb.ToString();
    }

    /// <summary>Writes the method signature and its statements at the requested indentation.</summary>
    /// <param name="node">The method declaration.</param>
    /// <param name="indent">The enclosing declaration depth.</param>
    /// <returns>The PHP method source.</returns>
    private string RenderMethod(MethodDeclarationNode node, int indent)
    {
        var sb = new StringBuilder();
        var pad = Repeat(Indent, indent);
        if (node.Documentation != null && !string.IsNullOrWhiteSpace(node.Documentation.Text))
            sb.Append(RenderDocBlock(node.Documentation.Text, indent));
        var visibility = node.AccessModifier switch
        {
            AccessModifier.Private   => "private",
            AccessModifier.Protected => "protected",
            _                        => "public",
        };
        var paramsStr = string.Join(", ", node.Parameters.Select(RenderParameter));
        var returnStr = node.ReturnType != null ? ": " + Visit(node.ReturnType) : "";
        sb.Append(pad).Append($"{visibility} function {node.Name.Name}({paramsStr}){returnStr}");
        if (node.Body != null)
        {
            sb.Append("\n").Append(pad).Append("{\n");
            foreach (var stmt in node.Body.Statements)
                AppendStatement(sb, stmt, pad + Indent);
            sb.Append(pad).Append("}\n");
        }
        else
        {
            sb.Append(";\n");
        }
        return sb.ToString();
    }

    /// <summary>Indents all lines of nested guards consistently with the surrounding block.</summary>
    /// <param name="output">The enclosing source buffer.</param>
    /// <param name="statement">The statement, including any nested statements.</param>
    /// <param name="padding">The indentation to add to each line.</param>
    private void AppendStatement(StringBuilder output, StatementNode statement, string padding)
    {
        var source = Visit(statement).Replace("\n", "\n" + padding, StringComparison.Ordinal);
        output.Append(padding).Append(source).Append('\n');
    }

    /// <summary>Writes an argument declaration with an optional type and default value.</summary>
    /// <param name="node">The method parameter declaration.</param>
    /// <returns>The PHP parameter text.</returns>
    private string RenderParameter(ParameterDeclarationNode node)
    {
        var type = node.Type != null ? Visit(node.Type) + " " : "";
        var def = node.DefaultValue != null ? $" = {Visit(node.DefaultValue)}" : "";
        return $"{type}${node.Name.Name}{def}";
    }

    /// <summary>Writes a PHP interface and any interfaces it extends.</summary>
    /// <param name="node">The interface declaration.</param>
    /// <returns>The interface source.</returns>
    private string RenderInterface(InterfaceDeclarationNode node)
    {
        var sb = new StringBuilder();
        if (node.Documentation != null)
            sb.Append(RenderDocBlock(node.Documentation.Text, 0));
        sb.Append($"interface {node.Name.Name}");
        if (node.BaseTypes.Count > 0)
            sb.Append(" extends ").Append(string.Join(", ", node.BaseTypes.Select(Visit)));
        sb.Append("\n{\n");
        foreach (var member in node.Members)
        {
            sb.Append(RenderMember(member, 1));
        }
        sb.Append("}\n");
        return sb.ToString();
    }

    /// <summary>Writes a backed or unbacked PHP enum declaration.</summary>
    /// <param name="node">The enum declaration and its cases.</param>
    /// <returns>The enum source.</returns>
    private string RenderEnum(EnumDeclarationNode node)
    {
        var sb = new StringBuilder();
        if (node.Documentation != null)
            sb.Append(RenderDocBlock(node.Documentation.Text, 0));
        var backingType = node.UnderlyingType != null ? ": " + Visit(node.UnderlyingType) : "";
        sb.Append($"enum {node.Name.Name}{backingType}\n");
        sb.Append("{\n");
        foreach (var member in node.Members.OfType<EnumMemberDeclarationNode>())
            sb.Append(RenderEnumCase(member, 1));
        sb.Append("}\n");
        return sb.ToString();
    }

    /// <summary>Writes a PHP enum case with its optional backing value.</summary>
    /// <param name="node">The case declaration.</param>
    /// <param name="indent">The enclosing declaration depth.</param>
    /// <returns>The enum case source.</returns>
    private string RenderEnumCase(EnumMemberDeclarationNode node, int indent)
    {
        var pad = Repeat(Indent, indent);
        var sb = new StringBuilder();
        if (node.Documentation != null && !string.IsNullOrWhiteSpace(node.Documentation.Text))
            sb.Append(RenderDocBlock(node.Documentation.Text, indent));
        var value = node.Value != null ? " = " + Visit(node.Value) : "";
        sb.Append(pad).Append($"case {node.Name.Name}{value};\n");
        return sb.ToString();
    }

    /// <summary>Formats a documentation string as a PHPDoc block.</summary>
    /// <param name="text">The documentation, possibly spanning multiple lines.</param>
    /// <param name="indent">The enclosing declaration depth.</param>
    /// <returns>The indented PHPDoc block.</returns>
    private static string RenderDocBlock(string text, int indent)
    {
        var pad = Repeat(Indent, indent);
        var sb = new StringBuilder();
        sb.Append(pad).Append("/**\n");
        foreach (var line in text.Split('\n', StringSplitOptions.None))
            sb.Append(pad).Append(" * ").Append(line.TrimEnd()).Append('\n');
        sb.Append(pad).Append(" */\n");
        return sb.ToString();
    }

    /// <summary>Formats prepared documentation lines as a PHPDoc block.</summary>
    /// <param name="lines">The documentation lines.</param>
    /// <param name="indent">The enclosing declaration depth.</param>
    /// <returns>The indented PHPDoc block.</returns>
    private static string RenderDocBlock(IReadOnlyList<string> lines, int indent)
    {
        var pad = Repeat(Indent, indent);
        var sb = new StringBuilder();
        sb.Append(pad).Append("/**\n");
        foreach (var line in lines)
            sb.Append(pad).Append(" * ").Append(line).Append('\n');
        sb.Append(pad).Append(" */\n");
        return sb.ToString();
    }

    /// <summary>Escapes characters with special meaning in single-quoted PHP strings.</summary>
    /// <param name="value">The literal content.</param>
    /// <returns>The escaped content without enclosing quotes.</returns>
    private static string EscapeSingleQuoted(string value) =>
        value.Replace("\\", "\\\\").Replace("'", "\\'");

    /// <summary>Builds indentation from repetitions of the indentation unit.</summary>
    /// <param name="s">The indentation unit.</param>
    /// <param name="count">The number of enclosing levels.</param>
    /// <returns>The text to prepend to each line at that depth.</returns>
    private static string Repeat(string s, int count)
    {
        if (count <= 0) return "";
        var sb = new StringBuilder(s.Length * count);
        for (int i = 0; i < count; i++) sb.Append(s);
        return sb.ToString();
    }
}
