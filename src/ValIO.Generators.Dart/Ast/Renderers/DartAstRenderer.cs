using System.Globalization;
using System.Text;
using ValIO.Core.Ast.Nodes.Statements;
using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.Ast.Nodes.Types;
using ValIO.Generators.Dart.Ast.Nodes;
using ValIO.Generators.Dart.Ast.Visitors;

namespace ValIO.Generators.Dart.Ast.Renderers;

/// <summary>
/// Renders a Dart AST to .dart source text. The only place StringBuilder
/// is allowed in the Dart pipeline (everywhere else is AST nodes).
/// </summary>
public sealed class DartAstRenderer : DartAstVisitorBase<string>, IDartAstRenderer
{
    private const string Indent = "  "; // 2 spaces, Dart standard

    public string Render(DartFileNode file) => VisitDartFile(file);

    // ------------- File / imports -------------

    public override string VisitDartFile(DartFileNode node)
    {
        var sb = new StringBuilder();

        if (node.FileDoc != null && !string.IsNullOrWhiteSpace(node.FileDoc.Text))
        {
            foreach (var line in node.FileDoc.Text.Split('\n'))
                sb.AppendLine("// " + line.TrimEnd('\r'));
            sb.AppendLine();
        }

        foreach (var import in node.Imports)
            sb.AppendLine(VisitDartImport(import));

        if (node.Imports.Count > 0 && node.Declarations.Count > 0)
            sb.AppendLine();

        for (var i = 0; i < node.Declarations.Count; i++)
        {
            sb.Append(RenderDeclaration(node.Declarations[i]));
            if (i < node.Declarations.Count - 1) sb.AppendLine();
        }

        return sb.ToString();
    }

    public override string VisitDartImport(DartImportNode node) =>
        node.Alias == null
            ? $"import '{node.Uri}';"
            : $"import '{node.Uri}' as {node.Alias};";

    // ------------- Classes / enums -------------

    public override string VisitDartClass(DartClassDeclarationNode node) =>
        RenderClass(node, indent: 0);

    private string RenderClass(DartClassDeclarationNode node, int indent)
    {
        var sb = new StringBuilder();
        var pad = Pad(indent);

        AppendDoc(sb, node.Documentation, indent);

        sb.Append(pad);
        if (node.IsAbstract) sb.Append("abstract ");
        sb.Append("class ");
        sb.Append(node.Name.Name);
        if (node.BaseType != null) sb.Append(" extends " + RenderType(node.BaseType));
        if (node.Mixins.Count > 0)
            sb.Append(" with " + string.Join(", ", node.Mixins.Select(RenderType)));
        sb.AppendLine(" {");

        var body = indent + 1;
        foreach (var f in node.Fields)
            sb.Append(RenderField(f, body));
        if (node.Fields.Count > 0 && node.Methods.Count > 0)
            sb.AppendLine();
        for (var i = 0; i < node.Methods.Count; i++)
        {
            sb.Append(RenderMethod(node.Methods[i], body));
            if (i < node.Methods.Count - 1) sb.AppendLine();
        }

        sb.AppendLine(pad + "}");
        return sb.ToString();
    }

    public override string VisitDartEnum(DartEnumDeclarationNode node) =>
        RenderEnum(node, indent: 0);

    private string RenderEnum(DartEnumDeclarationNode node, int indent)
    {
        var sb = new StringBuilder();
        var pad = Pad(indent);

        AppendDoc(sb, node.Documentation, indent);

        sb.Append(pad);
        sb.Append("enum ");
        sb.Append(node.Name.Name);
        sb.AppendLine(" {");

        for (var i = 0; i < node.Members.Count; i++)
        {
            var m = node.Members[i];
            sb.Append(Pad(indent + 1));
            sb.Append(VisitDartEnumMember(m));
            sb.AppendLine(i == node.Members.Count - 1 ? ";" : ",");
        }

        if (node.BackingType != null)
        {
            sb.AppendLine();
            sb.AppendLine($"{Pad(indent + 1)}const {node.Name.Name}([this.value]);");
            sb.AppendLine();
            sb.AppendLine($"{Pad(indent + 1)}final {RenderType(node.BackingType)}? value;");
        }

        sb.AppendLine(pad + "}");
        return sb.ToString();
    }

    public override string VisitDartEnumMember(DartEnumMemberNode node) =>
        node.Value is null ? node.Name.Name : $"{node.Name.Name}({Visit(node.Value)})";

    // ------------- Fields / methods / parameters -------------

    public override string VisitDartField(DartFieldNode node) => RenderField(node, 1);

    private string RenderField(DartFieldNode node, int indent)
    {
        var sb = new StringBuilder();
        AppendDoc(sb, node.Documentation, indent);
        sb.Append(Pad(indent));
        if (!string.IsNullOrEmpty(node.JsonKey))
        {
            // Plain comment marker — projects that consume this can add a
            // proper @JsonKey annotation later. Keeps the renderer simple.
            sb.AppendLine($"// json: '{node.JsonKey}'");
            sb.Append(Pad(indent));
        }
        if (node.IsFinal) sb.Append("final ");
        sb.Append(RenderType(node.Type));
        if (node.IsNullable) sb.Append("?");
        sb.AppendLine(" " + node.Name.Name + ";");
        return sb.ToString();
    }

    public override string VisitDartMethod(DartMethodNode node) => RenderMethod(node, 1);

    /// <summary>Prints a Dart method and its structured statements.</summary>
    /// <param name="node">The method to emit.</param>
    /// <param name="indent">The declaration's indentation.</param>
    /// <returns>The complete Dart method.</returns>
    private string RenderMethod(DartMethodNode node, int indent)
    {
        var sb = new StringBuilder();
        AppendDoc(sb, node.Documentation, indent);

        sb.Append(Pad(indent));
        if (node.IsStatic) sb.Append("static ");

        if (node.IsConstructor)
        {
            // Either default or named constructor; convention: name = class name when default.
            sb.Append(node.Name.Name);
        }
        else
        {
            sb.Append(node.ReturnType != null ? RenderType(node.ReturnType) : "void");
            if (node.IsAsync && node.ReturnType != null
                && !RenderType(node.ReturnType).StartsWith("Future<", StringComparison.Ordinal)
                && RenderType(node.ReturnType) != "void")
            {
                // No-op: builders are responsible for wrapping returns in Future<>.
            }
            sb.Append(" " + node.Name.Name);
        }

        sb.Append(RenderParameterList(node.Parameters));
        if (node.Initializers.Count > 0)
            sb.Append(" : ").Append(string.Join(", ", node.Initializers.Select(Visit)));

        if (node.IsAsync) sb.Append(" async");

        if (node.Body is null)
        {
            sb.AppendLine(";");
            return sb.ToString();
        }

        sb.AppendLine(" " + VisitBlock(node.Body).Replace("\n", "\n" + Pad(indent), StringComparison.Ordinal));
        return sb.ToString();
    }

    public override string VisitDartParameter(DartParameterNode node) => RenderParameter(node);

    private string RenderParameter(DartParameterNode node)
    {
        var sb = new StringBuilder();
        if (node.IsNamed && node.IsRequired) sb.Append("required ");
        if (node.IsFieldFormal)
            sb.Append("this.");
        else
            sb.Append(RenderType(node.Type)).Append(' ');
        sb.Append(node.Name.Name);
        if (node.DefaultValue is not null) sb.Append(" = " + Visit(node.DefaultValue));
        return sb.ToString();
    }

    private string RenderParameterList(IReadOnlyList<DartParameterNode> parameters)
    {
        if (parameters.Count == 0) return "()";

        var positional = parameters.Where(p => !p.IsNamed).ToList();
        var named = parameters.Where(p => p.IsNamed).ToList();

        var sb = new StringBuilder("(");
        var first = true;
        foreach (var p in positional)
        {
            if (!first) sb.Append(", ");
            sb.Append(RenderParameter(p));
            first = false;
        }
        if (named.Count > 0)
        {
            if (!first) sb.Append(", ");
            sb.Append("{");
            for (var i = 0; i < named.Count; i++)
            {
                if (i > 0) sb.Append(", ");
                sb.Append(RenderParameter(named[i]));
            }
            sb.Append("}");
        }
        sb.Append(")");
        return sb.ToString();
    }

    /// <inheritdoc/>
    public override string VisitIdentifierExpression(IdentifierExpressionNode node) => node.Identifier.Name;

    /// <inheritdoc/>
    public override string VisitLiteralExpression(LiteralExpressionNode node) =>
        node.LiteralKind switch
        {
            LiteralKind.String when node.Value is string value => $"'{EscapeString(value)}'",
            LiteralKind.Number => Convert.ToString(node.Value, CultureInfo.InvariantCulture)!,
            LiteralKind.Boolean => node.Value is true ? "true" : "false",
            LiteralKind.Null => "null",
            _ => throw new NotSupportedException($"Unsupported Dart literal {node.LiteralKind}."),
        };

    /// <inheritdoc/>
    public override string VisitMemberAccessExpression(MemberAccessExpressionNode node) =>
        $"{Visit(node.Object)}.{node.Member.Name}";

    /// <inheritdoc/>
    public override string VisitCallExpression(CallExpressionNode node)
    {
        var generic = node.GenericTypeArgument is null ? "" : $"<{RenderType(node.GenericTypeArgument)}>";
        return $"{Visit(node.Target)}{generic}({string.Join(", ", node.Arguments.Select(Visit))})";
    }

    /// <inheritdoc/>
    public override string VisitAwaitExpression(AwaitExpressionNode node) => $"await {Visit(node.Expression)}";

    /// <inheritdoc/>
    public override string VisitVariableDeclarationStatement(VariableDeclarationStatementNode node) =>
        $"final {node.Name.Name} = {Visit(node.Initializer!)};";

    /// <inheritdoc/>
    public override string VisitReturnStatement(ReturnStatementNode node) =>
        node.Value is null ? "return;" : $"return {Visit(node.Value)};";

    /// <inheritdoc/>
    public override string VisitExpressionStatement(ExpressionStatementNode node) => $"{Visit(node.Expression)};";

    /// <inheritdoc/>
    public override string VisitBlock(BlockNode node)
    {
        var result = new StringBuilder().AppendLine("{");
        foreach (var statement in node.Statements)
            result.Append(Indent).AppendLine(Visit(statement).Replace("\n", "\n" + Indent, StringComparison.Ordinal));
        return result.Append('}').ToString();
    }

    /// <inheritdoc/>
    public override string VisitIfStatement(IfStatementNode node) =>
        $"if ({Visit(node.Condition)}) {VisitBlock(node.ThenBlock)}" +
        (node.ElseBlock is null ? "" : $" else {VisitBlock(node.ElseBlock)}");

    /// <inheritdoc/>
    public override string VisitTryCatchStatement(TryCatchStatementNode node) =>
        $"try {VisitBlock(node.TryBlock)}" + string.Concat(node.CatchClauses.Select(clause => " " + VisitCatchClause(clause))) +
        (node.FinallyBlock is null ? "" : $" finally {VisitBlock(node.FinallyBlock)}");

    /// <inheritdoc/>
    public override string VisitCatchClause(CatchClauseNode node)
    {
        var type = node.ExceptionType is null ? "" : $"on {RenderType(node.ExceptionType)} ";
        var variable = node.ExceptionVariable is not null ? $"catch ({node.ExceptionVariable.Name}) "
            : node.ExceptionType is null ? "catch (_) " : "";
        return type + variable + VisitBlock(node.Body);
    }

    /// <inheritdoc/>
    public override string VisitThrowStatement(ThrowStatementNode node) =>
        node.Expression is null ? "rethrow;" : $"throw {Visit(node.Expression)};";

    /// <inheritdoc/>
    /// <exception cref="NotSupportedException">The operator has no Dart rendering.</exception>
    public override string VisitBinaryExpression(BinaryExpressionNode node)
    {
        var op = node.Operator switch
        {
            BinaryOperator.Assign => "=",
            BinaryOperator.Equal => "==",
            BinaryOperator.NotEqual => "!=",
            BinaryOperator.LessThan => "<",
            BinaryOperator.GreaterThan => ">",
            BinaryOperator.IsNot => "is!",
            _ => throw new NotSupportedException($"Unsupported Dart binary operator {node.Operator}."),
        };
        return $"{Visit(node.Left)} {op} {Visit(node.Right)}";
    }

    /// <inheritdoc/>
    public override string VisitDartTypeExpression(DartTypeExpressionNode node) => RenderType(node.ReferencedType);

    /// <inheritdoc/>
    public override string VisitDartNamedArgument(DartNamedArgumentNode node) => $"{node.Name.Name}: {Visit(node.Value)}";

    /// <inheritdoc/>
    public override string VisitDartMapLiteral(DartMapLiteralNode node)
    {
        var entries = string.Join(", ", node.Elements.Select(entry =>
            (entry.Condition is null ? "" : $"if ({Visit(entry.Condition)}) ") + $"{Visit(entry.Key)}: {Visit(entry.Value)}"));
        return $"<{RenderType(node.KeyType)}, {RenderType(node.ValueType)}>{{{entries}}}";
    }

    /// <inheritdoc/>
    public override string VisitInterpolatedStringExpression(InterpolatedStringExpressionNode node)
    {
        var parts = node.Parts.Select(part => part is LiteralExpressionNode { Value: string value }
            ? EscapeString(value)
            : "$" + "{" + Visit(part) + "}");
        return $"'{string.Concat(parts)}'";
    }

    /// <summary>Escapes literal content within a Dart single-quoted string.</summary>
    /// <param name="value">The literal wire string.</param>
    /// <returns>The encoded string without delimiters.</returns>
    private static string EscapeString(string value) => value.Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace("'", "\\'", StringComparison.Ordinal).Replace("$", "\\$", StringComparison.Ordinal)
        .Replace("\r", "\\r", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal)
        .Replace("\t", "\\t", StringComparison.Ordinal);

    // ------------- Types -------------

    public override string VisitSimpleType(SimpleTypeNode node) => node.Name.Name;

    public override string VisitGenericType(GenericTypeNode node)
    {
        var args = string.Join(", ", node.TypeArguments.Select(RenderType));
        return $"{node.Name.Name}<{args}>";
    }

    public override string VisitNullableType(NullableTypeNode node)
    {
        var inner = RenderType(node.InnerType);
        return inner.EndsWith("?", StringComparison.Ordinal) ? inner : inner + "?";
    }

    public override string VisitOptionalType(OptionalTypeNode node) => RenderType(node.InnerType);

    public override string VisitArrayType(ArrayTypeNode node) =>
        $"List<{RenderType(node.ElementType)}>";

    public override string VisitUnionType(UnionTypeNode node) => "dynamic";
    public override string VisitIntersectionType(IntersectionTypeNode node) => "dynamic";
    public override string VisitDictionaryType(DictionaryTypeNode node) =>
        $"Map<{RenderType(node.KeyType)}, {RenderType(node.ValueType)}>";
    public override string VisitRawType(RawTypeNode node) => node.RawTypeString;

    private string RenderType(TypeNode type) => type.Accept(this);

    // ------------- Misc visitors -------------

    public override string VisitIdentifier(IdentifierNode node) => node.Name;
    public override string VisitComment(CommentNode node) => $"// {node.Text}";
    public override string VisitAttribute(AttributeNode node) => $"@{node.Name.Name}";
    public override string VisitImport(ImportNode node) => string.Empty;
    public override string VisitExport(ExportNode node) => RenderDeclaration(node.Declaration);
    public override string VisitTypeDeclaration(TypeDeclarationNode node) => VisitDefault(node);
    public override string VisitEnumMemberDeclaration(EnumMemberDeclarationNode node) =>
        node.Name.Name;
    public override string VisitEnumDeclaration(EnumDeclarationNode node) => VisitDefault(node);
    public override string VisitInterfaceDeclaration(InterfaceDeclarationNode node) => VisitDefault(node);

    // ------------- Helpers -------------

    private string RenderDeclaration(DeclarationNode declaration) => declaration switch
    {
        DartClassDeclarationNode cls => RenderClass(cls, indent: 0),
        DartEnumDeclarationNode en   => RenderEnum(en, indent: 0),
        DartMethodNode m             => RenderMethod(m, indent: 0),
        DartFieldNode f              => RenderField(f, indent: 0),
        _ => throw new NotSupportedException(
            $"Cannot render declaration of type {declaration.GetType().Name} in Dart file")
    };

    private static string Pad(int level) => string.Concat(Enumerable.Repeat(Indent, level));

    private static void AppendDoc(StringBuilder sb, CommentNode? doc, int indent)
    {
        if (doc == null || string.IsNullOrWhiteSpace(doc.Text)) return;
        var pad = Pad(indent);
        foreach (var line in doc.Text.Split('\n'))
            sb.AppendLine($"{pad}/// {line.TrimEnd('\r')}");
    }
}
