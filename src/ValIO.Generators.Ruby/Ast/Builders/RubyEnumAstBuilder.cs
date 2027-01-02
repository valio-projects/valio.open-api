using System.Globalization;
using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.Interfaces;
using ValIO.Core.IR;
using ValIO.Generators.Ruby.Ast.Nodes;

namespace ValIO.Generators.Ruby.Ast.Builders;

/// <summary>
/// Builds a Ruby class containing one frozen-string (or integer) constant per
/// IR enum value. Ruby has no <c>enum</c> keyword; this is the canonical
/// representation in idiomatic Ruby gem code.
/// </summary>
/// <param name="namingConverter">The naming policy for Ruby declarations.</param>
public sealed class RubyEnumAstBuilder(INamingConverter namingConverter)
{
    /// <summary>Builds a Ruby class with a distinct constant for each enum value.</summary>
    /// <param name="irEnum">The enum with its original wire values and member descriptions.</param>
    /// <returns>The Ruby source file declaring the enum's constants.</returns>
    public RubyFileNode BuildFile(IrEnum irEnum)
    {
        var isString = irEnum.BaseType == IrEnumBaseType.String;
        var names = irEnum.Values.Select(value => ConstantName(value, isString)).ToArray();
        var reservedNames = names.ToHashSet(StringComparer.Ordinal);
        var usedNames = new HashSet<string>(StringComparer.Ordinal);
        var members = new List<DeclarationNode>(irEnum.Values.Count);

        for (var index = 0; index < irEnum.Values.Count; index++)
        {
            var v = irEnum.Values[index];
            var constName = AllocateConstantName(names[index], reservedNames, usedNames);
            var literal = isString ? new LiteralExpressionNode(v.Value?.ToString() ?? "", LiteralKind.String) :
                new LiteralExpressionNode(v.Value ?? 0, LiteralKind.Number);
            members.Add(new RubyConstantNode(
                new IdentifierNode(constName),
                literal,
                documentation: !string.IsNullOrWhiteSpace(v.Description)
                    ? new CommentNode(v.Description!, CommentKind.SingleLine)
                    : null));
        }

        var className = namingConverter.ToPascalCase(irEnum.Name);
        var classNode = new RubyClassNode(
            new IdentifierNode(className),
            parentClass: null,
            members: members,
            documentation: !string.IsNullOrWhiteSpace(irEnum.Description)
                ? new CommentNode(irEnum.Description!, CommentKind.MultiLine)
                : null);

        return new RubyFileNode(classes: [classNode]);
    }

    /// <summary>Normalizes an enum member name to a constant with an uppercase initial letter.</summary>
    /// <param name="value">The enum member, including its wire value for distinguishing negative integers.</param>
    /// <param name="isString">Whether this enum represents string values.</param>
    /// <returns>The preferred Ruby constant name before resolving collisions.</returns>
    private string ConstantName(IrEnumValue value, bool isString)
    {
        var snake = namingConverter.ToSnakeCase(value.Name).ToUpperInvariant();
        var name = new string(snake.Where(character =>
            char.IsAsciiLetterUpper(character) || char.IsAsciiDigit(character) || character == '_').ToArray()).Trim('_');
        if (name.Length == 0)
            return "VALUE";
        if (char.IsAsciiLetterUpper(name[0]))
            return name;

        // The IR can disambiguate 1 and -1 with a suffix after identifier sanitization.
        // Preserve the actual sign and digits when no explicit member name was provided.
        var wire = Convert.ToString(value.Value, CultureInfo.InvariantCulture);
        if (!isString && wire is { Length: > 0 })
            return wire.StartsWith('-') ? "VALUE_NEGATIVE_" + wire[1..] : "VALUE_" + wire;
        return "VALUE_" + name;
    }

    /// <summary>Allocates a unique constant while reserving the preferred name of every member.</summary>
    /// <param name="name">The member's preferred Ruby name.</param>
    /// <param name="reservedNames">All preferred names in this enum.</param>
    /// <param name="usedNames">The names already assigned to earlier members.</param>
    /// <returns>The preferred name or the first available numbered variant.</returns>
    private static string AllocateConstantName(string name, HashSet<string> reservedNames, HashSet<string> usedNames)
    {
        if (usedNames.Add(name))
            return name;

        for (var suffix = 2; ; suffix++)
        {
            var candidate = name + "_" + suffix.ToString(CultureInfo.InvariantCulture);
            if (!reservedNames.Contains(candidate) && usedNames.Add(candidate))
                return candidate;
        }
    }
}
