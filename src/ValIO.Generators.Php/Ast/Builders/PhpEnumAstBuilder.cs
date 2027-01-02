using System.Collections.Immutable;
using System.Globalization;
using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.Ast.Nodes.Types;
using ValIO.Core.Interfaces;
using ValIO.Core.IR;
using ValIO.Generators.Php.Ast.Nodes;

namespace ValIO.Generators.Php.Ast.Builders;

/// <summary>
/// Builds a PHP 8.1+ backed enum from an <see cref="IrEnum"/>.
/// </summary>
public sealed class PhpEnumAstBuilder
{
    /// <summary>Converts shared enum member names into PHP case identifiers.</summary>
    private readonly INamingConverter _namingConverter;

    /// <summary>Initializes the enum builder with the configured naming converter.</summary>
    /// <param name="namingConverter">The naming converter for enum members.</param>
    /// <exception cref="ArgumentNullException"><paramref name="namingConverter"/> is null.</exception>
    public PhpEnumAstBuilder(INamingConverter namingConverter)
    {
        _namingConverter = namingConverter ?? throw new ArgumentNullException(nameof(namingConverter));
    }

    /// <summary>Builds a backed enum with legal PHP case names and exact wire values.</summary>
    /// <param name="irEnum">The enum and declared wire values.</param>
    /// <param name="namespace">The generated root namespace.</param>
    /// <returns>The source tree for the PHP backed enum.</returns>
    public PhpSourceFileNode BuildSourceFile(IrEnum irEnum, string @namespace)
    {
        var ns = NormalizeNamespace($"{@namespace}\\Models");

        var members = new List<DeclarationNode>();
        var caseNames = new HashSet<string>(StringComparer.Ordinal);
        var backingValues = new HashSet<string>(StringComparer.Ordinal);
        foreach (var v in irEnum.Values)
        {
            var raw = Convert.ToString(v.Value, CultureInfo.InvariantCulture) ?? "";
            if (!backingValues.Add(raw))
                continue;
            var caseName = _namingConverter.ToPascalCase(v.Name);
            if (caseName.Length == 0 || !(char.IsLetter(caseName[0]) || caseName[0] == '_') ||
                caseName.Equals("class", StringComparison.OrdinalIgnoreCase))
                caseName = "Value" + caseName;
            while (!caseNames.Add(caseName))
                caseName += "_";

            ExpressionNode value = irEnum.BaseType switch
            {
                IrEnumBaseType.String => new LiteralExpressionNode(raw, LiteralKind.String),
                _ when raw == "-9223372036854775808" => new IdentifierExpressionNode(new IdentifierNode(@"\PHP_INT_MIN")),
                _ => new LiteralExpressionNode(raw, LiteralKind.Number)
            };
            var doc = !string.IsNullOrWhiteSpace(v.Description)
                ? new CommentNode(v.Description!, CommentKind.MultiLine)
                : null;
            members.Add(new EnumMemberDeclarationNode(
                name: new IdentifierNode(caseName),
                value: value,
                documentation: doc));
        }

        var underlying = irEnum.BaseType == IrEnumBaseType.String
            ? new SimpleTypeNode(new IdentifierNode("string"), isPrimitive: true)
            : new SimpleTypeNode(new IdentifierNode("int"), isPrimitive: true);

        var enumDoc = !string.IsNullOrWhiteSpace(irEnum.Description)
            ? new CommentNode(irEnum.Description!, CommentKind.MultiLine)
            : null;

        var enumDecl = new EnumDeclarationNode(
            name: new IdentifierNode(irEnum.Name),
            underlyingType: underlying,
            members: members,
            documentation: enumDoc);

        return new PhpSourceFileNode(
            @namespace: ns,
            uses: ImmutableList<PhpUseStatementNode>.Empty,
            declarations: new DeclarationNode[] { enumDecl }.ToImmutableList());
    }

    /// <summary>Converts namespace separators to PHP syntax.</summary>
    /// <param name="ns">The generated model namespace.</param>
    /// <returns>The normalized namespace.</returns>
    private static string NormalizeNamespace(string ns) => ns.Trim('\\').Replace('/', '\\');
}
