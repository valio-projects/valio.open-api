using System.Globalization;
using System.Text;
using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.Ast.Nodes.Http;
using ValIO.Core.Ast.Nodes.Statements;
using ValIO.Core.Ast.Nodes.Types;
using ValIO.Core.Ast.Visitors;
using ValIO.Generators.GDScript.Ast.Nodes;
using ValIO.Generators.GDScript.Ast.Visitors;

namespace ValIO.Generators.GDScript.Ast.Renderers;

/// <summary>Renders typed syntax trees as Godot 4 scripts with tabs and deterministic line endings.</summary>
/// <remarks>Each visit returns its own fragment. A renderer can be shared across files and concurrent calls.</remarks>
public sealed class GDScriptAstRenderer : BaseAstVisitor<string>, IGDScriptAstVisitor<string>
{
    /// <summary>Renders a complete script or a standalone syntax fragment.</summary>
    /// <param name="node">The root of the syntax tree.</param>
    /// <returns>GDScript source, with a final newline for a complete file.</returns>
    /// <exception cref="NotSupportedException">The tree contains unsupported syntax.</exception>
    /// <exception cref="ArgumentException">An identifier or literal cannot be represented in GDScript.</exception>
    public string Render(AstNode node) => Visit(node);

    /// <inheritdoc/>
    public override string Visit(AstNode node) => node.Accept(this);

    /// <inheritdoc/>
    public string VisitFile(GDScriptFileNode node)
    {
        var source = new StringBuilder();
        if (node.IsTool)
            source.Append("@tool\n");
        if (node.ClassName is not null)
            source.Append("class_name ").Append(Visit(node.ClassName)).Append('\n');
        source.Append("extends ").Append(Visit(node.BaseType)).Append('\n');
        if (node.Documentation is not null)
            source.Append(Visit(node.Documentation)).Append('\n');

        DeclarationNode? previous = null;
        // Keep relative initialization order within a section, including dependent preloads.
        foreach (var member in node.Members.OrderBy(Section))
        {
            if (member is MethodDeclarationNode && previous is not null)
                source.Append('\n');
            if (previous?.GetType() != member.GetType() ||
                member is MethodDeclarationNode or EnumDeclarationNode or GDScriptPropertyNode)
                source.Append('\n');
            source.Append(Visit(member)).Append('\n');
            previous = member;
        }
        return source.ToString();
    }

    /// <summary>Groups declarations following the GDScript style guide.</summary>
    /// <param name="member">A top-level script declaration.</param>
    /// <returns>Its stable sort priority within the script.</returns>
    private static int Section(DeclarationNode member) => member switch
    {
        GDScriptSignalNode => 0,
        EnumDeclarationNode => 1,
        GDScriptConstantNode or PropertyDeclarationNode { IsConstant: true } => 2,
        MethodDeclarationNode { Name.Name: "_init" } => 4,
        MethodDeclarationNode method => method.Name.Name.StartsWith('_') ? 6 : 5,
        _ => 3
    };

    /// <inheritdoc/>
    public override string VisitComment(CommentNode node) =>
        string.Join('\n', node.Text.Replace("\0", "\\u0000", StringComparison.Ordinal).ReplaceLineEndings("\n")
            .Split('\n').Select(line => ("## " + line).TrimEnd()));

    /// <summary>Attaches the source description to its declaration in Godot's documentation format.</summary>
    /// <param name="node">The declaration that owns the comment.</param>
    /// <returns>A comment followed by a line break, or an empty string.</returns>
    private string Documentation(DeclarationNode node) =>
        node.Documentation is null ? "" : Visit(node.Documentation) + "\n";

    /// <inheritdoc/>
    public string VisitConstant(GDScriptConstantNode node) =>
        Documentation(node) + "const " + Binding(node.Name, node.Type, node.Value);

    /// <inheritdoc/>
    public string VisitSignal(GDScriptSignalNode node) =>
        $"{Documentation(node)}signal {Visit(node.Name)}({string.Join(", ", node.Parameters.Select(Visit))})";

    /// <inheritdoc/>
    public override string VisitFieldDeclaration(FieldDeclarationNode node) =>
        Documentation(node) + (node.IsStatic ? "static var " : "var ") + Binding(node.Name, node.Type, node.DefaultValue);

    /// <inheritdoc/>
    public override string VisitPropertyDeclaration(PropertyDeclarationNode node) =>
        Documentation(node) + (node.IsConstant ? "const " : "var ") + Binding(node.Name, node.Type, node.DefaultValue);

    /// <inheritdoc/>
    public string VisitProperty(GDScriptPropertyNode node) =>
        $"{Documentation(node)}var {Binding(node.Name, node.Type, node.DefaultValue)}:\n\tset({Visit(node.Parameter)}):\n{Indent(Visit(node.Setter))}";

    /// <inheritdoc/>
    public string VisitEnumDeclaration(EnumDeclarationNode node) =>
        $"{Documentation(node)}enum {Visit(node.Name)} {{\n{Indent(string.Join(",\n", node.Members.Select(Visit)))}\n}}";

    /// <inheritdoc/>
    public override string VisitEnumMemberDeclaration(EnumMemberDeclarationNode node) =>
        Documentation(node) + Binding(node.Name, null, node.Value);

    /// <inheritdoc/>
    public override string VisitMethodDeclaration(MethodDeclarationNode node)
    {
        var modifier = node.IsStatic ? "static " : "";
        var parameters = string.Join(", ", node.Parameters.Select(Visit));
        var result = node.ReturnType is null ? "" : " -> " + Visit(node.ReturnType);
        var body = node.Body is null ? "\tpass" : Visit(node.Body);
        return $"{Documentation(node)}{modifier}func {Visit(node.Name)}({parameters}){result}:\n{body}";
    }

    /// <inheritdoc/>
    public override string VisitParameterDeclaration(ParameterDeclarationNode node) =>
        Binding(node.Name, node.Type, node.DefaultValue);

    /// <inheritdoc/>
    public override string VisitVariableDeclarationStatement(VariableDeclarationStatementNode node) =>
        "var " + Binding(node.Name, node.Type, node.Initializer);

    /// <summary>Formats the shared syntax of constants, fields, variables and parameters.</summary>
    /// <param name="name">The declared identifier.</param>
    /// <param name="type">Optional type annotation.</param>
    /// <param name="value">Optional initializer.</param>
    /// <returns>The binding without a leading declaration keyword.</returns>
    private string Binding(IdentifierNode name, TypeNode? type, ExpressionNode? value) =>
        Visit(name) + (type is null ? "" : ": " + Visit(type)) + (value is null ? "" : " = " + Visit(value));

    /// <inheritdoc/>
    public string VisitStatementBlock(GDScriptStatementBlockNode node) =>
        string.Join('\n', node.Statements.Select(Visit));

    /// <inheritdoc/>
    public override string VisitBlock(BlockNode node)
    {
        var body = string.Join('\n', node.Statements.Select(Visit));
        return string.IsNullOrWhiteSpace(body) ? "\tpass" : Indent(body);
    }

    /// <summary>Indents nested blocks by one level while preserving empty lines.</summary>
    /// <param name="body">The unindented block.</param>
    /// <returns>The indented lines.</returns>
    private static string Indent(string body) =>
        string.Join('\n', body.Split('\n').Select(line => line.Length == 0 ? "" : "\t" + line));

    /// <inheritdoc/>
    public override string VisitBlankLineStatement(BlankLineStatementNode node) => "";

    /// <inheritdoc/>
    public override string VisitExpressionStatement(ExpressionStatementNode node) => Visit(node.Expression);

    /// <inheritdoc/>
    public override string VisitReturnStatement(ReturnStatementNode node) =>
        node.Value is null ? "return" : "return " + Visit(node.Value);

    /// <inheritdoc/>
    public override string VisitIfStatement(IfStatementNode node) =>
        $"if {Visit(node.Condition)}:\n{Visit(node.ThenBlock)}" +
        (node.ElseBlock is null ? "" : "\nelse:\n" + Visit(node.ElseBlock));

    /// <inheritdoc/>
    public override string VisitForEachStatement(ForEachStatementNode node) =>
        $"for {Visit(node.Variable)} in {Visit(node.Collection)}:\n{Visit(node.Body)}";

    /// <inheritdoc/>
    public override string VisitSimpleType(SimpleTypeNode node) =>
        string.Join('.', node.Name.Name.Split('.').Select(Identifier));

    /// <inheritdoc/>
    public override string VisitArrayType(ArrayTypeNode node) => $"Array[{ElementType(node.ElementType)}]";

    /// <inheritdoc/>
    public override string VisitDictionaryType(DictionaryTypeNode node) =>
        $"Dictionary[{ElementType(node.KeyType)}, {ElementType(node.ValueType)}]";

    /// <summary>Retains the outer type hint without nesting typed collections unsupported by Godot.</summary>
    /// <param name="node">The type inside an array or dictionary.</param>
    /// <returns>The collection name for nested containers or the original type for other elements.</returns>
    private string ElementType(TypeNode node) => node switch
    {
        ArrayTypeNode => "Array",
        DictionaryTypeNode => "Dictionary",
        _ => Visit(node)
    };

    /// <inheritdoc/>
    public override string VisitIdentifier(IdentifierNode node) => Identifier(node.Name);

    /// <summary>Ensures a name represents a single token in the generated script.</summary>
    /// <param name="name">The unqualified identifier.</param>
    /// <returns>The validated spelling.</returns>
    /// <exception cref="ArgumentException">The spelling is not an identifier.</exception>
    private static string Identifier(string name)
    {
        if (name.Length == 0 || char.IsDigit(name[0]) || name.Any(ch => ch != '_' && !char.IsLetterOrDigit(ch)))
            throw new ArgumentException($"Invalid GDScript identifier '{name}'.", nameof(name));
        return name;
    }

    /// <inheritdoc/>
    public override string VisitIdentifierExpression(IdentifierExpressionNode node) => Visit(node.Identifier);

    /// <inheritdoc/>
    public override string VisitCallExpression(CallExpressionNode node) =>
        $"{Operand(node.Target)}{(node.IsNewExpression ? ".new" : "")}({string.Join(", ", node.Arguments.Select(Visit))})";

    /// <inheritdoc/>
    public override string VisitMemberAccessExpression(MemberAccessExpressionNode node) =>
        $"{Operand(node.Object)}.{Visit(node.Member)}";

    /// <inheritdoc/>
    public override string VisitIndexAccessExpression(IndexAccessExpressionNode node) =>
        $"{Operand(node.Object)}[{Visit(node.Index)}]";

    /// <inheritdoc/>
    public override string VisitInterpolatedStringExpression(InterpolatedStringExpressionNode node) =>
        node.Parts.Count == 0 ? "\"\"" : string.Join(" + ", node.Parts.Select(Operand));

    /// <inheritdoc/>
    public string VisitArrayExpression(GDScriptArrayExpressionNode node) =>
        "[" + string.Join(", ", node.Items.Select(Visit)) + "]";

    /// <inheritdoc/>
    public string VisitDictionaryExpression(GDScriptDictionaryExpressionNode node) =>
        "{" + string.Join(", ", node.Entries.Select(pair => $"{Visit(pair.Key)}: {Visit(pair.Value)}")) + "}";

    /// <inheritdoc/>
    public override string VisitAwaitExpression(AwaitExpressionNode node) => "await " + Operand(node.Expression);

    /// <inheritdoc/>
    public override string VisitCastExpression(CastExpressionNode node) => node.UseAsOperator
        ? $"{Operand(node.Expression)} as {Visit(node.TargetType)}"
        : $"{Visit(node.TargetType)}({Visit(node.Expression)})";

    /// <inheritdoc/>
    public override string VisitConditionalExpression(ConditionalExpressionNode node)
    {
        var condition = node.Condition is ConditionalExpressionNode ? Operand(node.Condition) : Visit(node.Condition);
        return $"{Operand(node.TrueExpression)} if {condition} else {Operand(node.FalseExpression)}";
    }

    /// <summary>Preserves the tree's grouping for operands with lower or ambiguous precedence.</summary>
    /// <param name="node">The operand of an operator, call or access.</param>
    /// <returns>The expression in parentheses when grouping is required.</returns>
    private string Operand(ExpressionNode node) => node switch
    {
        BinaryExpressionNode or ConditionalExpressionNode or InterpolatedStringExpressionNode
            or UnaryExpressionNode or AwaitExpressionNode or CastExpressionNode { UseAsOperator: true } => $"({Visit(node)})",
        _ => Visit(node)
    };

    /// <inheritdoc/>
    public override string VisitUnaryExpression(UnaryExpressionNode node) => node.Operator switch
    {
        UnaryOperator.LogicalNot => "not " + Operand(node.Operand),
        UnaryOperator.Negate => "-" + Operand(node.Operand),
        UnaryOperator.TypeOf => $"typeof({Visit(node.Operand)})",
        _ => DefaultVisit(node)
    };

    /// <inheritdoc/>
    public override string VisitBinaryExpression(BinaryExpressionNode node)
    {
        if (node.Operator == BinaryOperator.Assign)
            return $"{Visit(node.Left)} = {Visit(node.Right)}";

        var token = node.Operator switch
        {
            BinaryOperator.Add => "+",
            BinaryOperator.Subtract => "-",
            BinaryOperator.Multiply => "*",
            BinaryOperator.Divide => "/",
            BinaryOperator.Modulo => "%",
            BinaryOperator.Equal => "==",
            BinaryOperator.NotEqual => "!=",
            BinaryOperator.LessThan => "<",
            BinaryOperator.LessThanOrEqual => "<=",
            BinaryOperator.GreaterThan => ">",
            BinaryOperator.GreaterThanOrEqual => ">=",
            BinaryOperator.LogicalAnd => "and",
            BinaryOperator.LogicalOr => "or",
            BinaryOperator.BitwiseAnd => "&",
            BinaryOperator.BitwiseOr => "|",
            BinaryOperator.BitwiseXor => "^",
            BinaryOperator.LeftShift => "<<",
            BinaryOperator.RightShift => ">>",
            BinaryOperator.Is => "is",
            BinaryOperator.IsNot => "is not",
            _ => DefaultVisit(node)
        };
        return $"{Operand(node.Left)} {token} {Operand(node.Right)}";
    }

    /// <inheritdoc/>
    /// <exception cref="ArgumentException">The literal has an invalid kind, value or encoding.</exception>
    public override string VisitLiteralExpression(LiteralExpressionNode node) => node.LiteralKind switch
    {
        LiteralKind.String or LiteralKind.Character => Quote(Convert.ToString(node.Value, CultureInfo.InvariantCulture) ?? ""),
        LiteralKind.Null => "null",
        LiteralKind.Boolean when node.Value is bool flag => flag ? "true" : "false",
        LiteralKind.Number => Number(node.Value),
        _ => throw new ArgumentException($"Unsupported {node.LiteralKind} literal.", nameof(node))
    };

    /// <summary>Renders a finite numeric value independently of the current culture.</summary>
    /// <param name="value">The numeric payload of a literal node.</param>
    /// <returns>The decimal or scientific spelling of the number.</returns>
    /// <exception cref="ArgumentException">The payload is not a finite number.</exception>
    private static string Number(object? value)
    {
        var number = Convert.ToString(value, CultureInfo.InvariantCulture);
        const NumberStyles styles = NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent;
        if (!double.TryParse(number, styles, CultureInfo.InvariantCulture, out var result)
            || !double.IsFinite(result) || number.Contains('\0'))
            throw new ArgumentException("A finite number is required.", nameof(value));
        return value is float or double or decimal && number.AsSpan().IndexOfAny('.', 'e', 'E') < 0
            ? number + ".0"
            : number;
    }

    /// <summary>Escapes source string delimiters and control characters without altering wire names.</summary>
    /// <param name="value">The original string.</param>
    /// <returns>A quoted single-line literal.</returns>
    /// <exception cref="ArgumentException">Godot would replace a NUL character in the string.</exception>
    private static string Quote(string value)
    {
        var result = new StringBuilder(value.Length + 2).Append('"');
        foreach (var ch in value)
        {
            switch (ch)
            {
                case '\0': throw new ArgumentException("Godot cannot preserve NUL in a string literal.", nameof(value));
                case '"': result.Append("\\\""); break;
                case '\\': result.Append("\\\\"); break;
                case '\n': result.Append("\\n"); break;
                case '\r': result.Append("\\r"); break;
                case '\t': result.Append("\\t"); break;
                default:
                    if (char.IsControl(ch) || ch is '\u2028' or '\u2029')
                        result.Append("\\u").Append(((int)ch).ToString("x4", CultureInfo.InvariantCulture));
                    else
                        result.Append(ch);
                    break;
            }
        }
        return result.Append('"').ToString();
    }

    /// <inheritdoc/>
    public override string VisitRawType(RawTypeNode node) => DefaultVisit(node);

    /// <inheritdoc/>
    public override string VisitGenericType(GenericTypeNode node) => DefaultVisit(node);

    /// <inheritdoc/>
    public override string VisitNullableType(NullableTypeNode node) => DefaultVisit(node);

    /// <inheritdoc/>
    public override string VisitOptionalType(OptionalTypeNode node) => DefaultVisit(node);

    /// <inheritdoc/>
    public override string VisitUnionType(UnionTypeNode node) => DefaultVisit(node);

    /// <inheritdoc/>
    public override string VisitIntersectionType(IntersectionTypeNode node) => DefaultVisit(node);

    /// <inheritdoc/>
    public override string VisitAttribute(AttributeNode node) => DefaultVisit(node);

    /// <inheritdoc/>
    public override string VisitImport(ImportNode node) => DefaultVisit(node);

    /// <inheritdoc/>
    public override string VisitExport(ExportNode node) => DefaultVisit(node);

    /// <inheritdoc/>
    public override string VisitTypeDeclaration(TypeDeclarationNode node) => DefaultVisit(node);

    /// <inheritdoc/>
    public override string VisitThrowStatement(ThrowStatementNode node) => DefaultVisit(node);

    /// <inheritdoc/>
    public override string VisitTryCatchStatement(TryCatchStatementNode node) => DefaultVisit(node);

    /// <inheritdoc/>
    public override string VisitCatchClause(CatchClauseNode node) => DefaultVisit(node);

    /// <inheritdoc/>
    public override string VisitUsingStatement(UsingStatementNode node) => DefaultVisit(node);

    /// <inheritdoc/>
    public string VisitInterfaceDeclaration(InterfaceDeclarationNode node) => DefaultVisit(node);

    /// <inheritdoc/>
    public string VisitHttpMethod(HttpMethodNode node) => DefaultVisit(node);

    /// <inheritdoc/>
    public string VisitRoute(RouteNode node) => DefaultVisit(node);

    /// <inheritdoc/>
    public string VisitPathParameter(PathParameterNode node) => DefaultVisit(node);

    /// <inheritdoc/>
    public string VisitQueryParameter(QueryParameterNode node) => DefaultVisit(node);

    /// <inheritdoc/>
    public string VisitHeaderParameter(HeaderParameterNode node) => DefaultVisit(node);

    /// <inheritdoc/>
    public string VisitRequestBody(RequestBodyNode node) => DefaultVisit(node);

    /// <inheritdoc/>
    public string VisitResponseType(ResponseTypeNode node) => DefaultVisit(node);
}
