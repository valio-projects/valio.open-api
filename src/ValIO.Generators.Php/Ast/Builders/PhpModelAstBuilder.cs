using System.Collections.Immutable;
using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.Ast.Nodes.Statements;
using ValIO.Core.Ast.Nodes.Types;
using ValIO.Core.Interfaces;
using ValIO.Core.IR;
using ValIO.Core.IR.Types;
using ValIO.Generators.Php.Ast.Nodes;

namespace ValIO.Generators.Php.Ast.Builders;

/// <summary>
/// Builds the PHP source tree for one generated DTO.
/// </summary>
public sealed class PhpModelAstBuilder
{
    /// <summary>Holds the naming conventions supplied to the model builder.</summary>
    private readonly INamingConverter _namingConverter;

    /// <summary>Resolves PHP types and PHPDoc forms for model properties.</summary>
    private readonly PhpIrTypeMapper _typeMapper;

    /// <summary>Initializes the PHP model AST builder.</summary>
    /// <param name="namingConverter">The naming conventions of the generator.</param>
    /// <param name="typeMapper">The PHP type mapper for the current document.</param>
    /// <exception cref="ArgumentNullException">A required dependency is null.</exception>
    public PhpModelAstBuilder(INamingConverter namingConverter, PhpIrTypeMapper typeMapper)
    {
        _namingConverter = namingConverter ?? throw new ArgumentNullException(nameof(namingConverter));
        _typeMapper = typeMapper ?? throw new ArgumentNullException(nameof(typeMapper));
    }

    /// <summary>Builds a DTO with required constructor properties ahead of optional properties.</summary>
    /// <param name="model">The model to project.</param>
    /// <param name="namespace">The generated root namespace.</param>
    /// <returns>The DTO's PHP source tree.</returns>
    public PhpSourceFileNode BuildSourceFile(IrModel model, string @namespace)
    {
        var ns = NormalizeNamespace($"{@namespace}\\Models");

        var promoted = new List<PhpPromotedParameter>();
        foreach (var prop in model.Properties.OrderBy(_typeMapper.IsOptionalInLanguage))
        {
            promoted.Add(BuildPromotedProperty(prop));
        }

        var docLines = new List<string>();
        if (!string.IsNullOrWhiteSpace(model.Description))
            docLines.Add(model.Description!);
        var shape = BuildPhpStanShape(model);
        if (shape != null)
        {
            if (docLines.Count > 0) docLines.Add("");
            docLines.Add($"@phpstan-type {model.Name}Data {shape}");
        }

        var classDoc = docLines.Count > 0
            ? new CommentNode(string.Join("\n", docLines), CommentKind.MultiLine)
            : null;

        var ctor = new PhpConstructorDeclarationNode(
            promotedParameters: promoted,
            body: null,
            documentation: null);

        var jsonSerializer = model.Properties.Any(property => property.Name != property.OriginalName)
            ? BuildJsonSerializer(model)
            : null;
        var cls = new PhpClassDeclarationNode(
            name: new IdentifierNode(model.Name),
            isFinal: true,
            implements: jsonSerializer is null ? [] : [@"\JsonSerializable"],
            constructor: ctor,
            members: jsonSerializer is null ? [] : [jsonSerializer],
            documentation: classDoc);

        return new PhpSourceFileNode(
            @namespace: ns,
            uses: ImmutableList<PhpUseStatementNode>.Empty,
            declarations: new DeclarationNode[] { cls }.ToImmutableList());
    }

    /// <summary>Projects public DTO properties to their original JSON object keys.</summary>
    /// <param name="model">The object schema containing the generated and wire field names.</param>
    /// <returns>The PHP JSON serialization method for a DTO with renamed fields.</returns>
    private static MethodDeclarationNode BuildJsonSerializer(IrModel model)
    {
        var fieldsName = new IdentifierNode("fields");
        var fields = new IdentifierExpressionNode(new IdentifierNode("$fields"));
        var self = new IdentifierExpressionNode(new IdentifierNode("$this"));
        var objectType = new SimpleTypeNode(new IdentifierNode("object"));
        var statements = new List<StatementNode>
        {
            new VariableDeclarationStatementNode(fieldsName,
                initializer: new CallExpressionNode(new IdentifierExpressionNode(new IdentifierNode("array"))))
        };
        foreach (var property in model.Properties)
        {
            var key = new LiteralExpressionNode(property.OriginalName, LiteralKind.String);
            var value = new MemberAccessExpressionNode(self, new IdentifierNode(property.Name));
            statements.Add(new ExpressionStatementNode(
                new BinaryExpressionNode(new IndexAccessExpressionNode(fields, key), BinaryOperator.Assign, value)));
        }
        statements.Add(new ReturnStatementNode(new CastExpressionNode(objectType, fields)));
        return new MethodDeclarationNode(
            name: new IdentifierNode("jsonSerialize"),
            returnType: objectType,
            body: new BlockNode(statements));
    }

    /// <summary>Builds a readonly property promoted from the constructor.</summary>
    /// <param name="property">The model's property declaration.</param>
    /// <returns>The PHP constructor parameter and optional collection PHPDoc.</returns>
    private PhpPromotedParameter BuildPromotedProperty(IrProperty property)
    {
        var typeNode = _typeMapper.MapType(property.Type);
        var isOptional = _typeMapper.IsOptionalInLanguage(property);

        TypeNode finalType = typeNode;
        ExpressionNode? defaultValue = null;
        if (isOptional)
        {
            if (finalType is not NullableTypeNode)
                finalType = new NullableTypeNode(finalType);
            defaultValue = new LiteralExpressionNode(null, LiteralKind.Null);
        }

        var phpDocType = _typeMapper.GetPhpDocArrayType(property.Type);

        var param = new ParameterDeclarationNode(
            name: new IdentifierNode(property.Name),
            type: finalType,
            isRequired: property.IsRequired,
            defaultValue: defaultValue);

        return new PhpPromotedParameter(
            visibility: "public",
            isReadonly: true,
            parameter: param,
            phpDocType: phpDocType);
    }

    /// <summary>Writes the model's wire field names and types as a PHPStan array shape.</summary>
    /// <param name="model">The object schema.</param>
    /// <returns>The PHPDoc shape when the model declares fields.</returns>
    private string? BuildPhpStanShape(IrModel model)
    {
        if (model.Properties.Count == 0) return null;
        var parts = new List<string>(model.Properties.Count);
        foreach (var p in model.Properties)
        {
            var key = p.OriginalName;
            if (key.Length == 0 || !key.All(character => char.IsAsciiLetterOrDigit(character) || character == '_'))
                key = "'" + key.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("'", "\\'", StringComparison.Ordinal) + "'";
            if (!p.IsRequired)
                key += "?";
            var t = GetSimpleShapeType(p.Type);
            parts.Add($"{key}: {t}");
        }
        return $"array{{{string.Join(", ", parts)}}}";
    }

    /// <summary>Formats the scalar or container type of a wire property.</summary>
    /// <param name="t">The property schema.</param>
    /// <returns>A PHPDoc type usable in an array shape.</returns>
    private string GetSimpleShapeType(IrType t) => _typeMapper.ResolveAlias(t) switch
    {
        IrPrimitiveType pt => pt.PrimitiveKind switch
        {
            ValIO.Core.IR.Enums.IrPrimitiveKind.String   => "string",
            ValIO.Core.IR.Enums.IrPrimitiveKind.Integer  => "int",
            ValIO.Core.IR.Enums.IrPrimitiveKind.Long     => "int",
            ValIO.Core.IR.Enums.IrPrimitiveKind.Number   => "float",
            ValIO.Core.IR.Enums.IrPrimitiveKind.Boolean  => "bool",
            ValIO.Core.IR.Enums.IrPrimitiveKind.Date     => "string",
            ValIO.Core.IR.Enums.IrPrimitiveKind.DateTime => "string",
            ValIO.Core.IR.Enums.IrPrimitiveKind.Uuid     => "string",
            _ => "mixed",
        },
        IrModelReference r => r.ModelName,
        IrArrayType _ => "array",
        IrDictionaryType _ => "array",
        IrNullableType n => $"{GetSimpleShapeType(n.InnerType)}|null",
        IrOptionalType o => GetSimpleShapeType(o.InnerType),
        IrUnionType u => string.Join("|", u.Types.Select(GetSimpleShapeType)),
        _ => "mixed",
    };

    /// <summary>Converts namespace separators to PHP syntax.</summary>
    /// <param name="ns">The generated model namespace.</param>
    /// <returns>The normalized namespace.</returns>
    private static string NormalizeNamespace(string ns) => ns.Trim('\\').Replace('/', '\\');
}
