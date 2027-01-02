using System.Text;
using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.Ast.Nodes.Statements;
using ValIO.Core.Ast.Nodes.Types;
using ValIO.Generators.Swift.Ast.Nodes;
using ValIO.Generators.Swift.Ast.Visitors;

namespace ValIO.Generators.Swift.Ast.Renderers;

/// <summary>
/// Renders Swift AST nodes to source text. This is the only place in the
/// Swift plugin allowed to use a <see cref="StringBuilder"/> (AST-first rule).
/// </summary>
public sealed class SwiftAstRenderer : SwiftAstVisitorBase<string>, ISwiftAstRenderer
{
    /// <summary>Number of spaces used for each Swift indentation level.</summary>
    private const int IndentSize = 4;

    /// <inheritdoc/>
    public string Render(SwiftFileNode file) => VisitSwiftFile(file);

    /// <inheritdoc/>
    public override string VisitSwiftFile(SwiftFileNode node)
    {
        var sb = new StringBuilder();

        if (node.FileDoc != null && !string.IsNullOrWhiteSpace(node.FileDoc.Text))
        {
            AppendDocComment(sb, indent: 0, node.FileDoc.Text);
            sb.AppendLine();
        }

        if (node.Imports.Count > 0)
        {
            var imports = node.Imports
                .OrderBy(i => i.ModuleName, StringComparer.Ordinal)
                .ToList();
            foreach (var imp in imports)
                sb.AppendLine(VisitSwiftImport(imp));
            sb.AppendLine();
        }

        for (var i = 0; i < node.Declarations.Count; i++)
        {
            var rendered = RenderDeclaration(node.Declarations[i], indent: 0);
            sb.Append(rendered);
            if (!rendered.EndsWith("\n", StringComparison.Ordinal))
                sb.AppendLine();
            if (i < node.Declarations.Count - 1)
                sb.AppendLine();
        }

        return sb.ToString();
    }

    /// <inheritdoc/>
    public override string VisitSwiftImport(SwiftImportNode node) =>
        node.ModuleName == "FoundationNetworking"
            ? "#if canImport(FoundationNetworking)\nimport FoundationNetworking\n#endif"
            : $"import {node.ModuleName}";

    /// <inheritdoc/>
    public override string VisitSwiftAttribute(SwiftAttributeNode node) =>
        node.Arguments.Count == 0
            ? $"@{node.Name}"
            : $"@{node.Name}({string.Join(", ", node.Arguments)})";

    /// <inheritdoc/>
    public override string VisitSwiftStruct(SwiftStructDeclarationNode node) =>
        RenderStruct(node, indent: 0);

    /// <summary>Formats the struct declaration and its stored properties.</summary>
    /// <param name="node">The declaration to print.</param>
    /// <param name="indent">The indentation level of the declaration.</param>
    /// <returns>The formatted Swift declaration.</returns>
    private string RenderStruct(SwiftStructDeclarationNode node, int indent)
    {
        var sb = new StringBuilder();
        var prefix = Indent(indent);

        if (node.Documentation != null && !string.IsNullOrWhiteSpace(node.Documentation.Text))
            AppendDocComment(sb, indent, node.Documentation.Text);

        foreach (var attr in node.SwiftAttributes)
            sb.AppendLine($"{prefix}{VisitSwiftAttribute(attr)}");

        var accessModifier = string.IsNullOrEmpty(node.AccessModifier) ? "" : node.AccessModifier + " ";
        var conformanceSuffix = node.Conformances.Count > 0
            ? ": " + string.Join(", ", node.Conformances)
            : "";

        if (node.Properties.Count == 0)
        {
            sb.AppendLine($"{prefix}{accessModifier}struct {node.Name.Name}{conformanceSuffix} {{");
            sb.AppendLine($"{prefix}}}");
            return sb.ToString();
        }

        sb.AppendLine($"{prefix}{accessModifier}struct {node.Name.Name}{conformanceSuffix} {{");

        var propIndent = indent + 1;
        for (var i = 0; i < node.Properties.Count; i++)
        {
            var prop = node.Properties[i];
            sb.Append(RenderProperty(prop, propIndent));
        }

        sb.AppendLine($"{prefix}}}");
        return sb.ToString();
    }

    /// <inheritdoc/>
    public override string VisitSwiftClassDeclaration(SwiftClassDeclarationNode node) =>
        RenderClass(node, indent: 0);

    /// <summary>Formats the class signature, its properties and its members.</summary>
    /// <param name="node">The declaration to print.</param>
    /// <param name="indent">The indentation level of the declaration.</param>
    /// <returns>The formatted Swift declaration.</returns>
    private string RenderClass(SwiftClassDeclarationNode node, int indent)
    {
        var sb = new StringBuilder();
        var prefix = Indent(indent);

        if (node.Documentation != null && !string.IsNullOrWhiteSpace(node.Documentation.Text))
            AppendDocComment(sb, indent, node.Documentation.Text);

        foreach (var attr in node.SwiftAttributes)
            sb.AppendLine($"{prefix}{VisitSwiftAttribute(attr)}");

        var accessModifier = string.IsNullOrEmpty(node.AccessModifier) ? "" : node.AccessModifier + " ";
        var finalModifier = node.IsFinal ? "final " : "";
        var conformanceSuffix = node.Conformances.Count > 0
            ? ": " + string.Join(", ", node.Conformances)
            : "";

        sb.AppendLine($"{prefix}{accessModifier}{finalModifier}class {node.Name.Name}{conformanceSuffix} {{");

        var bodyIndent = indent + 1;

        // Render stored properties first.
        for (var i = 0; i < node.Properties.Count; i++)
        {
            var prop = node.Properties[i];
            sb.Append(RenderProperty(prop, bodyIndent));
        }

        // Then render members (initializers + functions), separating from properties with a blank line.
        if (node.Properties.Count > 0 && node.Members.Count > 0)
            sb.AppendLine();

        for (var i = 0; i < node.Members.Count; i++)
        {
            var rendered = RenderDeclaration(node.Members[i], bodyIndent);
            sb.Append(rendered);
            if (!rendered.EndsWith("\n", StringComparison.Ordinal))
                sb.AppendLine();
            if (i < node.Members.Count - 1)
                sb.AppendLine();
        }

        sb.AppendLine($"{prefix}}}");
        return sb.ToString();
    }

    /// <inheritdoc/>
    public override string VisitSwiftProperty(SwiftPropertyNode node) =>
        RenderProperty(node, indent: 0);

    /// <summary>Formats the property and any initial value.</summary>
    /// <param name="node">The declaration to print.</param>
    /// <param name="indent">The indentation level of the declaration.</param>
    /// <returns>The formatted Swift declaration.</returns>
    private string RenderProperty(SwiftPropertyNode node, int indent)
    {
        var sb = new StringBuilder();
        var prefix = Indent(indent);

        if (node.Documentation != null && !string.IsNullOrWhiteSpace(node.Documentation.Text))
            AppendDocComment(sb, indent, node.Documentation.Text);

        foreach (var attr in node.SwiftAttributes)
            sb.AppendLine($"{prefix}{VisitSwiftAttribute(attr)}");

        var accessModifier = string.IsNullOrEmpty(node.AccessModifier) ? "" : node.AccessModifier + " ";
        var staticModifier = node.IsStatic ? "static " : "";
        var keyword = node.IsConstant ? "let" : "var";
        var typeText = RenderType(node.Type);
        var defaultClause = node.DefaultValueLiteral != null ? $" = {node.DefaultValueLiteral}" : "";

        sb.AppendLine($"{prefix}{accessModifier}{staticModifier}{keyword} {node.Name.Name}: {typeText}{defaultClause}");
        return sb.ToString();
    }

    /// <inheritdoc/>
    public override string VisitSwiftEnumDeclaration(SwiftEnumDeclarationNode node) =>
        RenderEnum(node, indent: 0);

    /// <summary>Formats the enumeration and its ordered cases.</summary>
    /// <param name="node">The declaration to print.</param>
    /// <param name="indent">The indentation level of the declaration.</param>
    /// <returns>The formatted Swift declaration.</returns>
    private string RenderEnum(SwiftEnumDeclarationNode node, int indent)
    {
        var sb = new StringBuilder();
        var prefix = Indent(indent);

        if (node.Documentation != null && !string.IsNullOrWhiteSpace(node.Documentation.Text))
            AppendDocComment(sb, indent, node.Documentation.Text);

        foreach (var attr in node.SwiftAttributes)
            sb.AppendLine($"{prefix}{VisitSwiftAttribute(attr)}");

        var accessModifier = string.IsNullOrEmpty(node.AccessModifier) ? "" : node.AccessModifier + " ";
        var inheritanceParts = new List<string>();
        if (!string.IsNullOrEmpty(node.RawType)) inheritanceParts.Add(node.RawType);
        inheritanceParts.AddRange(node.Conformances);
        var inheritanceSuffix = inheritanceParts.Count > 0 ? ": " + string.Join(", ", inheritanceParts) : "";

        sb.AppendLine($"{prefix}{accessModifier}enum {node.Name.Name}{inheritanceSuffix} {{");

        var memberIndent = indent + 1;
        for (var i = 0; i < node.Members.Count; i++)
        {
            sb.Append(RenderEnumMember(node.Members[i], memberIndent));
        }

        sb.AppendLine($"{prefix}}}");
        return sb.ToString();
    }

    /// <inheritdoc/>
    public override string VisitSwiftEnumMember(SwiftEnumMemberNode node) =>
        RenderEnumMember(node, indent: 0);

    /// <summary>Formats the enum case and any explicit raw value.</summary>
    /// <param name="node">The declaration to print.</param>
    /// <param name="indent">The indentation level of the declaration.</param>
    /// <returns>The formatted Swift declaration.</returns>
    private string RenderEnumMember(SwiftEnumMemberNode node, int indent)
    {
        var sb = new StringBuilder();
        var prefix = Indent(indent);
        if (node.Documentation != null && !string.IsNullOrWhiteSpace(node.Documentation.Text))
            AppendDocComment(sb, indent, node.Documentation.Text);
        var rawClause = node.RawValueLiteral != null ? $" = {node.RawValueLiteral}" : "";
        sb.AppendLine($"{prefix}case {node.Name}{rawClause}");
        return sb.ToString();
    }

    /// <inheritdoc/>
    public override string VisitSwiftFunctionDeclaration(SwiftFunctionDeclarationNode node) =>
        RenderFunction(node, indent: 0);

    /// <summary>Formats the function signature, effects and statement block.</summary>
    /// <param name="node">The declaration to print.</param>
    /// <param name="indent">The indentation level of the declaration.</param>
    /// <returns>The formatted Swift declaration.</returns>
    private string RenderFunction(SwiftFunctionDeclarationNode node, int indent)
    {
        var sb = new StringBuilder();
        var prefix = Indent(indent);

        if (node.Documentation != null && !string.IsNullOrWhiteSpace(node.Documentation.Text))
            AppendDocComment(sb, indent, node.Documentation.Text);

        foreach (var attr in node.SwiftAttributes)
            sb.AppendLine($"{prefix}{VisitSwiftAttribute(attr)}");

        var modifiers = new List<string>();
        if (!string.IsNullOrEmpty(node.AccessModifier)) modifiers.Add(node.AccessModifier);
        if (node.IsStatic) modifiers.Add("static");
        var paramText = string.Join(", ", node.Parameters.Select(RenderParameter));

        var asyncThrowing = new List<string>();
        if (node.IsAsync) asyncThrowing.Add("async");
        if (node.IsThrowing) asyncThrowing.Add("throws");
        var asyncThrowingSuffix = asyncThrowing.Count == 0 ? "" : " " + string.Join(" ", asyncThrowing);

        var returnSuffix = node.ReturnType != null
            ? $" -> {RenderType(node.ReturnType)}"
            : "";

        string header;
        if (node.IsInitializer)
        {
            var modifierPrefix = modifiers.Count == 0 ? "" : string.Join(" ", modifiers) + " ";
            header = $"{prefix}{modifierPrefix}init({paramText}){asyncThrowingSuffix}{returnSuffix}";
        }
        else
        {
            modifiers.Add("func");
            var modifierPrefix = string.Join(" ", modifiers);
            header = $"{prefix}{modifierPrefix} {node.Name.Name}({paramText}){asyncThrowingSuffix}{returnSuffix}";
        }

        if (node.Body.Statements.Count == 0)
        {
            sb.AppendLine(header + " { }");
            return sb.ToString();
        }

        sb.AppendLine(header + " {");
        var blockIndent = indent + 1;
        sb.AppendLine(IndentLines(VisitBlock(node.Body), blockIndent));
        sb.AppendLine($"{prefix}}}");
        return sb.ToString();
    }

    /// <inheritdoc/>
    public override string VisitSwiftParameter(SwiftParameterNode node) => RenderParameter(node);

    /// <summary>Prints a parameter label, type and optional default value.</summary>
    /// <param name="node">The parameter declaration.</param>
    /// <returns>The rendered signature fragment.</returns>
    private string RenderParameter(SwiftParameterNode node)
    {
        var typeText = RenderType(node.Type);
        var defaultClause = node.DefaultValue is { } fallback ? $" = {Visit(fallback)}" : "";
        var labelPrefix = node.ExternalLabel != null && !string.Equals(node.ExternalLabel, node.Name.Name, StringComparison.Ordinal)
            ? node.ExternalLabel + " "
            : "";
        return $"{labelPrefix}{node.Name.Name}: {typeText}{defaultClause}";
    }

    /// <summary>Dispatches a declaration to its Swift printer.</summary>
    /// <param name="declaration">The declaration to render.</param>
    /// <param name="indent">The enclosing indentation level.</param>
    /// <returns>The complete Swift declaration.</returns>
    /// <exception cref="NotSupportedException">The declaration is unsupported by the Swift renderer.</exception>
    private string RenderDeclaration(DeclarationNode declaration, int indent) =>
        declaration switch
        {
            SwiftStructDeclarationNode s   => RenderStruct(s, indent),
            SwiftClassDeclarationNode c    => RenderClass(c, indent),
            SwiftEnumDeclarationNode e     => RenderEnum(e, indent),
            SwiftFunctionDeclarationNode f => RenderFunction(f, indent),
            SwiftPropertyNode p            => RenderProperty(p, indent),
            _ => throw new NotSupportedException(
                $"Cannot render declaration of type {declaration.GetType().Name} in Swift file")
        };

    // ------------- Type rendering -------------

    /// <inheritdoc/>
    public override string VisitSimpleType(SimpleTypeNode node)
    {
        if (node.LiteralValue != null)
            return RenderLiteralValue(node.LiteralValue, LiteralKind.String);
        return node.Name.Name + (node.IsNullable ? "?" : string.Empty);
    }

    /// <inheritdoc/>
    public override string VisitGenericType(GenericTypeNode node)
    {
        var args = string.Join(", ", node.TypeArguments.Select(RenderType));
        var suffix = node.IsNullable ? "?" : string.Empty;
        return $"{node.Name.Name}<{args}>{suffix}";
    }

    /// <inheritdoc/>
    public override string VisitNullableType(NullableTypeNode node)
    {
        var inner = RenderType(node.InnerType);
        return inner.EndsWith("?", StringComparison.Ordinal) ? inner : inner + "?";
    }

    /// <inheritdoc/>
    public override string VisitOptionalType(OptionalTypeNode node) =>
        RenderType(node.InnerType);

    /// <inheritdoc/>
    public override string VisitArrayType(ArrayTypeNode node)
    {
        var element = RenderType(node.ElementType);
        var suffix = node.IsNullable ? "?" : string.Empty;
        return $"[{element}]{suffix}";
    }

    /// <inheritdoc/>
    public override string VisitUnionType(UnionTypeNode node) =>
        // Swift has no native unions — fall back to AnyCodable.
        "AnyCodable";

    /// <inheritdoc/>
    public override string VisitIntersectionType(IntersectionTypeNode node) =>
        "AnyCodable";

    /// <inheritdoc/>
    public override string VisitDictionaryType(DictionaryTypeNode node)
    {
        var key = RenderType(node.KeyType);
        var value = RenderType(node.ValueType);
        var suffix = node.IsNullable ? "?" : string.Empty;
        return $"[{key}: {value}]{suffix}";
    }

    /// <inheritdoc/>
    public override string VisitRawType(RawTypeNode node) => node.RawTypeString;

    /// <summary>Dispatches a type expression to its Swift visitor.</summary>
    /// <param name="type">The type expression to print.</param>
    /// <returns>The Swift type spelling.</returns>
    private string RenderType(TypeNode type) => type.Accept(this);

    // ------------- Misc visitors -------------

    /// <inheritdoc/>
    public override string VisitIdentifier(IdentifierNode node) => node.Name;

    /// <inheritdoc/>
    public override string VisitComment(CommentNode node) => node.Text;

    /// <inheritdoc/>
    public override string VisitAttribute(AttributeNode node) =>
        node.Arguments.Count > 0
            ? $"@{node.Name.Name}({string.Join(", ", node.Arguments.Select(Visit))})"
            : $"@{node.Name.Name}";

    /// <inheritdoc/>
    public override string VisitBlock(BlockNode node) =>
        string.Join("\n", node.Statements.Select(Visit));

    /// <inheritdoc/>
    public override string VisitImport(ImportNode node) => string.Empty;
    /// <inheritdoc/>
    public override string VisitExport(ExportNode node) => string.Empty;

    /// <inheritdoc/>
    public override string VisitLiteralExpression(LiteralExpressionNode node) =>
        RenderLiteralValue(node.Value, node.LiteralKind);

    /// <inheritdoc/>
    public override string VisitIdentifierExpression(IdentifierExpressionNode node) =>
        node.Identifier.Name;

    /// <inheritdoc/>
    public override string VisitCallExpression(CallExpressionNode node)
    {
        var target = Visit(node.Target);
        var args = string.Join(", ", node.Arguments.Select(Visit));
        return $"{target}({args})";
    }

    /// <inheritdoc/>
    public override string VisitMemberAccessExpression(MemberAccessExpressionNode node) =>
        $"{Visit(node.Object)}{(node.UseOptionalChaining ? "?." : ".")}{node.Member.Name}";

    /// <inheritdoc/>
    public override string VisitUnaryExpression(UnaryExpressionNode node)
    {
        var op = node.Operator switch
        {
            UnaryOperator.LogicalNot => "!",
            UnaryOperator.Negate => "-",
            _ => ""
        };
        return $"{op}{Visit(node.Operand)}";
    }

    /// <inheritdoc/>
    public override string VisitBinaryExpression(BinaryExpressionNode node)
    {
        var left = Visit(node.Left);
        var right = Visit(node.Right);
        if (node.IsNamedArgument)
            return $"{left}: {right}";
        if (node.Operator == BinaryOperator.Assign || node.IsAssignment)
            return $"{left} = {right}";
        var op = node.Operator switch
        {
            BinaryOperator.Add => "+",
            BinaryOperator.Subtract => "-",
            BinaryOperator.Multiply => "*",
            BinaryOperator.Divide => "/",
            BinaryOperator.Equal => "==",
            BinaryOperator.NotEqual => "!=",
            BinaryOperator.LessThan => "<",
            BinaryOperator.LessThanOrEqual => "<=",
            BinaryOperator.GreaterThan => ">",
            BinaryOperator.GreaterThanOrEqual => ">=",
            BinaryOperator.LogicalAnd => "&&",
            BinaryOperator.LogicalOr => "||",
            _ => throw new NotSupportedException($"Operator {node.Operator} not supported in Swift renderer")
        };
        return $"{left} {op} {right}";
    }

    /// <inheritdoc/>
    public override string VisitConditionalExpression(ConditionalExpressionNode node) =>
        $"{Visit(node.Condition)} ? {Visit(node.TrueExpression)} : {Visit(node.FalseExpression)}";

    /// <inheritdoc/>
    public override string VisitAwaitExpression(AwaitExpressionNode node) =>
        $"await {Visit(node.Expression)}";

    /// <inheritdoc/>
    public override string VisitCastExpression(CastExpressionNode node) =>
        $"{Visit(node.Expression)} {(node.UseAsOperator ? "as?" : "as!")} {RenderType(node.TargetType)}";

    /// <inheritdoc/>
    public override string VisitSwiftBinding(SwiftBindingNode node)
    {
        var names = node.Names.Count == 1 ? node.Names[0].Name : $"({string.Join(", ", node.Names.Select(name => name.Name))})";
        var type = node.Type is null ? "" : $": {RenderType(node.Type)}";
        return $"{(node.Mutable ? "var" : "let")} {names}{type} = {Visit(node.Initializer)}";
    }

    /// <inheritdoc/>
    public override string VisitSwiftGuard(SwiftGuardNode node)
    {
        var conditions = string.Join(", ", node.Conditions.Select(Visit));
        return $"guard {conditions} else {{\n{IndentLines(VisitBlock(node.Otherwise), 1)}\n}}";
    }

    /// <inheritdoc/>
    public override string VisitSwiftOptionalBinding(SwiftOptionalBindingNode node) => $"let {node.Name.Name} = {Visit(node.Value)}";

    /// <inheritdoc/>
    public override string VisitSwiftTryExpression(SwiftTryExpressionNode node) => $"try {Visit(node.Operand)}";

    /// <inheritdoc/>
    public override string VisitSwiftMetatypeExpression(SwiftMetatypeExpressionNode node) => $"{RenderType(node.ReferencedType)}.self";

    /// <inheritdoc/>
    public override string VisitSwiftImplicitMember(SwiftImplicitMemberNode node) => $".{node.Name.Name}";

    /// <inheritdoc/>
    public override string VisitSwiftArrayExpression(SwiftArrayExpressionNode node) => $"[{string.Join(", ", node.Elements.Select(Visit))}]";

    /// <inheritdoc/>
    public override string VisitSwiftDictionaryExpression(SwiftDictionaryExpressionNode node) =>
        node.Entries.Count == 0 ? "[:]" :
            $"[{string.Join(", ", node.Entries.Select(entry => $"{Visit(entry.Key)}: {Visit(entry.Value)}"))}]";

    /// <inheritdoc/>
    public override string VisitInterpolatedStringExpression(InterpolatedStringExpressionNode node)
    {
        var parts = node.Parts.Select(part => part is LiteralExpressionNode { Value: string value }
            ? EscapeStringLiteral(value)
            : "\\(" + Visit(part) + ")");
        return $"\"{string.Concat(parts)}\"";
    }

    /// <summary>Indents each line of a rendered Swift block.</summary>
    /// <param name="source">The printed block.</param>
    /// <param name="level">The additional indentation.</param>
    /// <returns>The indented block.</returns>
    private static string IndentLines(string source, int level) =>
        string.Join(Environment.NewLine, source.Split('\n').Select(line => Indent(level) + line.TrimEnd('\r')));

    /// <inheritdoc/>
    public override string VisitReturnStatement(ReturnStatementNode node) =>
        node.Value == null ? "return" : $"return {Visit(node.Value)}";

    /// <inheritdoc/>
    public override string VisitIfStatement(IfStatementNode node)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"if {Visit(node.Condition)} {{");
        sb.AppendLine(IndentLines(VisitBlock(node.ThenBlock), 1));
        sb.Append("}");
        if (node.ElseBlock != null)
        {
            sb.AppendLine(" else {");
            sb.AppendLine(IndentLines(VisitBlock(node.ElseBlock), 1));
            sb.Append("}");
        }
        return sb.ToString();
    }

    /// <inheritdoc/>
    public override string VisitForEachStatement(ForEachStatementNode node) =>
        $"for {node.Variable.Name} in {Visit(node.Collection)} {{\n{IndentLines(VisitBlock(node.Body), 1)}\n}}";

    /// <inheritdoc/>
    public override string VisitExpressionStatement(ExpressionStatementNode node) =>
        Visit(node.Expression);

    /// <inheritdoc/>
    public override string VisitVariableDeclarationStatement(VariableDeclarationStatementNode node)
    {
        var initializer = node.Initializer != null ? $" = {Visit(node.Initializer)}" : "";
        return $"let {node.Name.Name}{initializer}";
    }

    /// <inheritdoc />
    /// <exception cref="NotSupportedException">The catch binding is missing from an explicit throw.</exception>
    public override string VisitThrowStatement(ThrowStatementNode node) =>
        $"throw {Visit(node.RequireExpression("Swift"))}";

    /// <inheritdoc/>
    public override string VisitUsingStatement(UsingStatementNode node) =>
        // Swift has no exact equivalent — emit a defer-block stand-in.
        $"defer {{ {Visit(node.Resource)} }}\n{Visit(node.Body)}";

    /// <inheritdoc/>
    public override string VisitTryCatchStatement(TryCatchStatementNode node)
    {
        var sb = new StringBuilder();
        sb.AppendLine("do {");
        sb.AppendLine(IndentLines(Visit(node.TryBlock), 1));
        sb.Append("}");
        foreach (var c in node.CatchClauses)
        {
            sb.Append(" " + Visit(c));
        }
        if (node.FinallyBlock != null)
        {
            sb.AppendLine(" // finally — emitted as defer earlier in the block");
        }
        return sb.ToString();
    }

    /// <inheritdoc/>
    public override string VisitCatchClause(CatchClauseNode node)
    {
        var exVar = node.ExceptionVariable?.Name ?? "error";
        return $"catch let {exVar} {{\n{IndentLines(Visit(node.Body), 1)}\n}}";
    }

    /// <inheritdoc/>
    /// <exception cref="NotSupportedException">This renderer requires a Swift-specific type declaration.</exception>
    public override string VisitTypeDeclaration(TypeDeclarationNode node) =>
        throw new NotSupportedException("TypeDeclarationNode not supported by Swift renderer");

    /// <inheritdoc/>
    public override string VisitPropertyDeclaration(PropertyDeclarationNode node) => VisitDefault(node);
    /// <inheritdoc/>
    public override string VisitMethodDeclaration(MethodDeclarationNode node) => VisitDefault(node);
    /// <inheritdoc/>
    public override string VisitParameterDeclaration(ParameterDeclarationNode node) => VisitDefault(node);
    /// <inheritdoc/>
    public override string VisitEnumMemberDeclaration(EnumMemberDeclarationNode node) => VisitDefault(node);
    /// <inheritdoc/>
    public override string VisitEnumDeclaration(EnumDeclarationNode node) => VisitDefault(node);
    /// <inheritdoc/>
    public override string VisitInterfaceDeclaration(InterfaceDeclarationNode node) => VisitDefault(node);

    // ------------- Helpers -------------

    /// <summary>Computes the whitespace prefix for a nested declaration.</summary>
    /// <param name="level">The number of enclosing scopes.</param>
    /// <returns>The indentation prefix.</returns>
    private static string Indent(int level) =>
        level <= 0 ? string.Empty : new string(' ', level * IndentSize);

    /// <summary>Writes Swift documentation with a separate prefix for each line.</summary>
    /// <param name="sb">The destination source buffer.</param>
    /// <param name="indent">The indentation level of the documented symbol.</param>
    /// <param name="text">The documentation text.</param>
    private static void AppendDocComment(StringBuilder sb, int indent, string text)
    {
        var prefix = Indent(indent);
        var trimmed = text.Trim('\r', '\n');
        if (!trimmed.Contains('\n'))
        {
            sb.AppendLine($"{prefix}/// {trimmed}");
            return;
        }

        foreach (var rawLine in trimmed.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            if (line.Length == 0)
                sb.AppendLine($"{prefix}///");
            else
                sb.AppendLine($"{prefix}/// {line}");
        }
    }

    /// <summary>Converts a literal value into Swift source syntax.</summary>
    /// <param name="value">The value represented by the expression.</param>
    /// <param name="kind">The literal category, when known.</param>
    /// <returns>The printed literal including any string delimiters.</returns>
    private static string RenderLiteralValue(object? value, LiteralKind? kind = null)
    {
        if (value == null) return "nil";
        return value switch
        {
            string s when kind == LiteralKind.String => $"\"{EscapeStringLiteral(s)}\"",
            bool b => b ? "true" : "false",
            string s => $"\"{EscapeStringLiteral(s)}\"",
            _ => value.ToString() ?? "nil"
        };
    }

    /// <summary>Escapes source characters in the literal portions of Swift strings.</summary>
    /// <param name="s">The original text.</param>
    /// <returns>The escaped text without delimiters.</returns>
    private static string EscapeStringLiteral(string s) =>
        s.Replace("\\", "\\\\", StringComparison.Ordinal)
         .Replace("\"", "\\\"", StringComparison.Ordinal)
         .Replace("\n", "\\n", StringComparison.Ordinal)
         .Replace("\r", "\\r", StringComparison.Ordinal);
}
