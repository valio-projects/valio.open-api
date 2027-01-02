using System.Globalization;
using System.Text.Json;
using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.Ast.Nodes.Statements;
using ValIO.Core.Ast.Nodes.Types;
using ValIO.Core.Interfaces;
using ValIO.Core.IR;
using ValIO.Generators.TypeScript.Ast.JsDoc;
using ValIO.Generators.TypeScript.Ast.Nodes;
using ValIO.Generators.TypeScript.Ast.Nodes.Expressions;
using ValIO.Generators.TypeScript.Options;

namespace ValIO.Generators.TypeScript.Ast.Builders;

/// <summary>Produces one ordered set of wire values for the public enum, validators and membership guard.</summary>
/// <param name="naming">The identifier policy used by the rest of the generated SDK.</param>
internal sealed class TypeScriptEnumBuilder(INamingConverter naming)
{
    /// <summary>Builds a union, native enum or constant object without changing the order or spelling of its values.</summary>
    /// <param name="model">An enum from the language-neutral intermediate representation.</param>
    /// <param name="format">The representation selected by the generation profile.</param>
    /// <returns>Exported declarations in dependency order, ending with the values tuple and the runtime guard.</returns>
    /// <exception cref="InvalidOperationException">A value is missing, unsupported or unsafe for JavaScript, or the requested format is unknown.</exception>
    internal IReadOnlyList<DeclarationNode> Build(IrEnum model, string format)
    {
        if (model.Values.Count == 0)
            throw new InvalidOperationException($"Enum '{model.Name}' has no wire values.");

        var literals = model.Values.Select(member => Literal(model, member)).ToArray();
        var primitive = model.BaseType == IrEnumBaseType.String ? "string" : "number";
        var allowed = string.Join(" | ", literals.Select(literal => JsonSerializer.Serialize(literal.Value)));
        var docs = TypeScriptDoc.Block(
            string.IsNullOrWhiteSpace(model.Description) ? $"{model.Name} enumeration." : model.Description,
            ("enum", $"{{{primitive}}}"), ("remarks", $"Allowed values: {allowed}."));
        var result = new List<DeclarationNode>();
        IReadOnlyList<ExpressionNode> values = literals;
        if (format is TypeScriptOptionIds.EnumFormat.Native or TypeScriptOptionIds.EnumFormat.ConstantObject)
        {
            var names = MemberNames(model);
            var native = format == TypeScriptOptionIds.EnumFormat.Native;
            if (native)
            {
                var members = literals.Select((literal, index) =>
                    new EnumMemberDeclarationNode(names[index], literal)).ToArray();
                result.Add(new EnumDeclarationNode(new(model.Name), members: members, documentation: docs));
            }
            else
            {
                var fields = literals.Select((literal, index) => new PropertyAssignmentNode(names[index], literal)).ToArray();
                var initializer = new ObjectLiteralExpressionNode(fields, preferMultilineFormat: true, asConstAssertion: true);
                result.Add(new VariableDeclarationNode(new(model.Name), initializer: initializer, documentation: docs, isExported: true));
            }
            // Native numeric enums also contain reverse mappings. Iterating Object.values would admit string keys.
            values = names.Select(member => new MemberAccessExpressionNode(
                new IdentifierExpressionNode(new(model.Name)), member)).ToArray();
        }
        else if (format != TypeScriptOptionIds.EnumFormat.Union)
        {
            throw new InvalidOperationException($"Unknown TypeScript enum format '{format}' for '{model.Name}'.");
        }

        if (format != TypeScriptOptionIds.EnumFormat.Native)
        {
            var types = literals.Select(literal =>
                new SimpleTypeNode(new(primitive), isPrimitive: true, literalValue: literal.Value)).ToArray();
            TypeNode type = types.Length == 1 ? types[0] : new UnionTypeNode(types);
            result.Add(new TypeAliasDeclarationNode(new(model.Name), type,
                documentation: format == TypeScriptOptionIds.EnumFormat.Union ? docs : null));
        }

        var enumType = new SimpleTypeNode(new(model.Name), isPrimitive: false);
        result.Add(new VariableDeclarationNode(
            name: new($"{model.Name}Values"),
            declarationKind: VariableDeclarationKind.Const,
            initializer: new ArrayLiteralExpressionNode(values),
            documentation: TypeScriptDoc.Block($"All valid {model.Name} values, in declaration order."),
            isExported: true,
            asConstSatisfies: true,
            satisfiesType: new ArrayTypeNode(enumType, isReadOnly: true)));
        result.Add(Guard(model.Name, enumType));
        return result;
    }

    /// <summary>Disambiguates sanitized names without altering the literal used on the wire.</summary>
    /// <param name="model">The ordered declarations, including explicit names supplied by the schema.</param>
    /// <returns>A unique identifier for every value, including names with punctuation and a leading digit.</returns>
    private IReadOnlyList<IdentifierNode> MemberNames(IrEnum model)
    {
        var occupied = new HashSet<string>(StringComparer.Ordinal) { "__proto__" };
        var names = new List<IdentifierNode>(model.Values.Count);
        foreach (var member in model.Values)
        {
            var stem = naming.SanitizeIdentifier(member.Name);
            var name = stem;
            for (var suffix = 2; !occupied.Add(name); suffix++)
                name = stem + "_" + suffix.ToString(CultureInfo.InvariantCulture);
            names.Add(new IdentifierNode(name));
        }
        return names;
    }

    /// <summary>Preserves the original string or parses the integer using the same precision boundary as the JSON transport.</summary>
    /// <param name="model">Supplies the wire primitive and the identifier used in generation errors.</param>
    /// <param name="member">An individual wire value.</param>
    /// <returns>The typed literal expression consumed by every supported representation.</returns>
    /// <exception cref="InvalidOperationException">A member has no value or cannot round-trip through a JavaScript number.</exception>
    private static LiteralExpressionNode Literal(IrEnum model, IrEnumValue member)
    {
        var text = Convert.ToString(member.Value, CultureInfo.InvariantCulture);
        if (member.Value is null || text is null)
            throw new InvalidOperationException($"Enum '{model.Name}' has no wire value for '{member.Name}'.");
        if (model.BaseType == IrEnumBaseType.String)
            return new LiteralExpressionNode(text, LiteralKind.String);
        if (!long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value))
            throw new InvalidOperationException($"Enum '{model.Name}' has a non-integer wire value for '{member.Name}'.");
        if (value is < -TypeScriptExactJson.MaximumSafeInteger or > TypeScriptExactJson.MaximumSafeInteger)
            throw new InvalidOperationException($"Enum '{model.Name}' contains an unsafe JavaScript integer. Declare the value as a string.");
        return new LiteralExpressionNode(value, LiteralKind.Number);
    }

    /// <summary>Checks membership in the ordered tuple, including native numeric members without their reverse keys.</summary>
    /// <param name="name">Name exported in both the predicate and its type.</param>
    /// <param name="enumType">The exact TypeScript member type.</param>
    /// <returns>An exported type guard usable on untrusted input.</returns>
    private static FunctionDeclarationNode Guard(string name, TypeNode enumType)
    {
        var values = new IdentifierExpressionNode(new(name + "Values"));
        var target = new MemberAccessExpressionNode(values, new("includes"));
        var value = new IdentifierExpressionNode(new("value"));
        var argument = new CastExpressionNode(targetType: enumType, expression: value, useAsOperator: true);
        var call = new CallExpressionNode(target, [argument]);
        return new FunctionDeclarationNode(
            name: new("is" + name),
            returnType: enumType,
            parameters: [new(new("value"), new SimpleTypeNode(new("unknown"), isPrimitive: true))],
            body: new BlockNode([new ReturnStatementNode(call)]),
            isArrowFunction: true,
            documentation: new CommentNode($"Type guard function to check if a value is a valid {name}."),
            isExported: true,
            isTypePredicate: true,
            typePredicateParameterName: "value");
    }
}
