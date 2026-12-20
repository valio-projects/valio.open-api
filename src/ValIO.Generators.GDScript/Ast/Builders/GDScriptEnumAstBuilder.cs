using System.Globalization;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Interfaces;
using ValIO.Core.IR;
using ValIO.Generators.GDScript.Ast.Nodes;
using static ValIO.Generators.GDScript.Ast.Nodes.Gd;

namespace ValIO.Generators.GDScript.Ast.Builders;

/// <summary>Builds constants that can be used directly as JSON strings or integers.</summary>
/// <param name="naming">The converter for enum member names.</param>
internal sealed class GDScriptEnumAstBuilder(INamingConverter naming)
{
    /// <summary>Preserves every wire value even when names normalize to identical identifiers.</summary>
    /// <param name="enumeration">The enum declaration and its underlying wire type.</param>
    /// <returns>A script containing one constant per member.</returns>
    /// <exception cref="FormatException">An integer enum value is not an integer literal.</exception>
    /// <exception cref="OverflowException">An integer enum value exceeds the Godot signed integer range.</exception>
    public GDScriptFileNode BuildFile(IrEnum enumeration)
    {
        var constants = new List<DeclarationNode>();
        var used = new HashSet<string>(StringComparer.Ordinal) { "PI", "TAU", "INF", "NAN" };
        foreach (var member in enumeration.Values)
        {
            var text = Convert.ToString(member.Value, CultureInfo.InvariantCulture) ?? string.Empty;
            var name = naming.SanitizeIdentifier(naming.ToSnakeCase(member.Name)).ToUpperInvariant();
            if (name.StartsWith('_'))
                name = (enumeration.BaseType == IrEnumBaseType.Integer && text.StartsWith('-') ? "VALUE_NEGATIVE" : "VALUE") + name;
            constants.Add(new GDScriptConstantNode(new(GDScriptNames.Unique(name, used)), Literal(enumeration, member),
                documentation: new CommentNode(string.IsNullOrWhiteSpace(member.Description)
                    ? $"JSON value \"{text}\" for {enumeration.Name}."
                    : member.Description)));
        }
        return new GDScriptFileNode(constants,
            documentation: new CommentNode(string.IsNullOrWhiteSpace(enumeration.Description)
                ? $"Wire values for {enumeration.Name}."
                : enumeration.Description), isTool: true);
    }

    /// <summary>Shares the exact enum representation with model readers.</summary>
    /// <param name="enumeration">The underlying wire type declaration.</param>
    /// <param name="member">The member whose wire value must be preserved.</param>
    /// <returns>A numeric or string literal for the declared value.</returns>
    /// <exception cref="FormatException">An integer enum contains an invalid literal.</exception>
    /// <exception cref="OverflowException">The value exceeds Godot's signed integer range.</exception>
    internal static ExpressionNode Literal(IrEnum enumeration, IrEnumValue member)
    {
        var text = Convert.ToString(member.Value, CultureInfo.InvariantCulture) ?? string.Empty;
        return enumeration.BaseType == IrEnumBaseType.Integer
            ? Num(long.Parse(text, CultureInfo.InvariantCulture))
            : Str(text);
    }
}
