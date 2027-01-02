using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Generators.TypeScript.Ast.Nodes.Expressions;
using ValIO.Generators.TypeScript.Options;
using static ValIO.Generators.TypeScript.Validation.ValidationAst;

namespace ValIO.Generators.TypeScript.Validation;

/// <summary>Builds shared standard string format predicates using ordinary TypeScript AST expressions.</summary>
internal static class StandardStringFormatAst
{
    /// <summary>References a shared temporal predicate or builds the UUID predicate from the selected standard pattern.</summary>
    /// <param name="format">The standard wire format requested by the schema.</param>
    /// <param name="allowLocalTime">Whether the calendar profile accepts an offset-free time in addition to full time.</param>
    /// <returns>A validator callback expression shared by Zod, Valibot and TypeBox.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The format is unsupported.</exception>
    public static ExpressionNode Build(string format, bool allowLocalTime = false) => format switch
    {
        "uuid" => Uuid(),
        "date" => ValidationRuntimeModule.WireTime.Reference("date"),
        "time" => ValidationRuntimeModule.WireTime.Reference(allowLocalTime ? "timeOrLocal" : "time"),
        "date-time" => ValidationRuntimeModule.WireTime.Reference("dateTime"),
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, "Unsupported standard string format.")
    };

    /// <summary>Uses the shared UUID grammar without capturing a user-defined RegExp type.</summary>
    /// <returns>An anchored check consuming the complete input string.</returns>
    private static ArrowFunctionExpressionNode Uuid()
    {
        var pattern = TypeScriptOptionIds.UuidFormat.Pattern;
        var completePattern = pattern.EndsWith('$') ? pattern[..^1] + @"(?![\s\S])" : pattern;
        var regex = new CallExpressionNode(Member(Id("globalThis"), "RegExp"),
            [new LiteralExpressionNode(completePattern, LiteralKind.String)], isNewExpression: true);
        return new ArrowFunctionExpressionNode(
            [new ParameterDeclarationNode(new IdentifierNode("value"), null, isRequired: true)],
            Call(Member(regex, "test"), Id("value")));
    }
}
