using System.Globalization;
using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.Ast.Nodes.Types;
using ValIO.Core.IR.Constraints;
using ValIO.Core.IR.Enums;
using ValIO.Generators.TypeScript.Ast.Nodes;
using ValIO.Generators.TypeScript.Ast.Nodes.Expressions;
using ValIO.Generators.TypeScript.Validation;

namespace ValIO.Generators.TypeScript.Valibot.Ast.Builders;

/// <summary>Applies OpenAPI rules without losing precision or inspecting already projected objects.</summary>
public sealed partial class ValibotAstBuilder
{
    /// <summary>Keeps documentation within the field schema so an optional key may still be omitted.</summary>
    /// <param name="schema">The field schema before the optional wrapper.</param>
    /// <param name="description">The OpenAPI description, if provided.</param>
    /// <returns>A schema carrying the original description.</returns>
    private static ExpressionNode Describe(ExpressionNode schema, string? description) =>
        string.IsNullOrWhiteSpace(description) ? schema : Pipe(schema, Call("description", StringLiteral(description)));

    /// <summary>Rejects arrays before Valibot can treat their enumerable keys as object entries.</summary>
    /// <param name="schema">The object or record that will project the validated input.</param>
    /// <returns>A pipeline retaining the original schema's output type.</returns>
    private static ExpressionNode RequireObject(ExpressionNode schema)
    {
        var value = Id("value");
        var notArray = new UnaryExpressionNode(UnaryOperator.LogicalNot,
            ValidationAst.Call(ValidationAst.Member(Id("Array"), "isArray"), value));
        var predicate = new ArrowFunctionExpressionNode([new ParameterDeclarationNode(new("value"), null, isRequired: true)], notArray);
        return Pipe(Call("unknown"), Call("check", predicate, StringLiteral("TYPE_MISMATCH")), schema);
    }

    /// <summary>Checks local predicates on a named reference before applying the referenced schema.</summary>
    /// <param name="schema">The referenced scalar, collection or object.</param>
    /// <param name="rules">The independent rules at this use site.</param>
    /// <returns>The named schema, guarded when sibling rules were provided.</returns>
    private static ExpressionNode CheckReference(ExpressionNode schema, IrPropertyConstraints? rules)
    {
        var actions = ConstraintPredicates.ReferenceRules(rules)
            .Select(rule => Call("check", rule.Predicate, StringLiteral(rule.Code))).ToArray();
        return actions.Length == 0 ? schema : Pipe([Call("unknown"), .. actions, schema]);
    }

    /// <summary>Counts original keys before a named schema can strip undeclared properties.</summary>
    /// <param name="schema">The schema that will parse the input after the size checks.</param>
    /// <param name="rules">Size constraints declared on the model, reference or dictionary.</param>
    /// <returns>The initial schema when no object rule applies, otherwise a guarded pipeline.</returns>
    private static ExpressionNode CheckObjectSize(ExpressionNode schema, IrPropertyConstraints? rules)
    {
        if (rules is not ({ MinProperties: not null } or { MaxProperties: not null }))
            return schema;
        var actions = new List<ExpressionNode> { Call("unknown") };
        if (rules.MinProperties is { } minimum)
            actions.Add(Check("minProperties", "MIN_PROPERTIES", Number(minimum)));
        if (rules.MaxProperties is { } maximum)
            actions.Add(Check("maxProperties", "MAX_PROPERTIES", Number(maximum)));
        return Pipe([.. actions, schema]);
    }

    /// <summary>Compares unprojected array elements by JSON value and validates the cardinality of the parsed array.</summary>
    /// <param name="schema">The array schema with independently validated items.</param>
    /// <param name="rules">Array constraints for the container only.</param>
    /// <returns>An array validator with opt-in structural uniqueness and size checks.</returns>
    private static ExpressionNode CheckArray(ExpressionNode schema, IrPropertyConstraints? rules)
    {
        if (rules == null)
            return schema;
        var actions = new List<ExpressionNode>();
        if (rules.UniqueItems == true)
        {
            actions.Add(Call("unknown"));
            actions.Add(Check("uniqueItems", "UNIQUE_ITEMS"));
        }
        actions.Add(schema);
        if (rules.MinItems is { } minimum)
            actions.Add(Call("minLength", Number(minimum)));
        if (rules.MaxItems is { } maximum)
            actions.Add(Call("maxLength", Number(maximum)));
        return Pipe([.. actions]);
    }

    /// <summary>Builds a date, time or UUID predicate using the library-independent format contract.</summary>
    /// <param name="format">The standard format identifier.</param>
    /// <returns>A validated string with a safe format diagnostic.</returns>
    private static ExpressionNode StandardFormat(string format) =>
        Pipe(Call("string"), Call("check", StandardStringFormatAst.Build(format), StringLiteral("FORMAT")));

    /// <summary>Validates supported string formats and preserves unknown, case-sensitive annotations as metadata.</summary>
    /// <param name="format">The format retained by the IR.</param>
    /// <returns>A string schema with the applicable format rule.</returns>
    private static ExpressionNode StringSchema(string? format) => format switch
    {
        null or "" => Call("string"),
        "email" or "uri" or "ipv4" or "ipv6" or "hostname" or "duration" or "byte" =>
            Pipe(Call("string"), Check(format, "FORMAT")),
        _ => Pipe(Call("string"), Call("metadata", new ObjectLiteralExpressionNode([
            new PropertyAssignmentNode(new("format"), StringLiteral(format))
        ])))
    };

    /// <summary>Constrains integer inputs to the range faithfully representable by the generated number type.</summary>
    /// <param name="format">The signed or unsigned integer format, if present.</param>
    /// <returns>A safe integer validator with optional format bounds.</returns>
    private static ExpressionNode IntegerSchema(string? format)
    {
        var schema = Pipe(Call("number"), Call("safeInteger"));
        return ConstraintPredicates.IntegerRange(format) is { } range
            ? Pipe(schema, Call("minValue", Number(range.Minimum)), Call("maxValue", Number(range.Maximum)))
            : schema;
    }

    /// <summary>Applies only rules that constrain the current primitive's JSON representation.</summary>
    /// <param name="schema">The primitive's base type and format checks.</param>
    /// <param name="kind">The normalized IR primitive kind.</param>
    /// <param name="rules">The original constraints, independent of default annotations.</param>
    /// <returns>A schema with inclusive, exclusive, decimal or Unicode checks as applicable.</returns>
    private static ExpressionNode ApplyConstraints(ExpressionNode schema, IrPrimitiveKind kind, IrPropertyConstraints? rules)
    {
        if (rules == null)
            return schema;
        var actions = new List<ExpressionNode> { schema };
        if (kind is IrPrimitiveKind.Number or IrPrimitiveKind.Integer or IrPrimitiveKind.Long)
        {
            if (rules.Min is { } minimum)
                actions.Add(Bound("minValue", "minimum", "MINIMUM", minimum));
            if (rules.Max is { } maximum)
                actions.Add(Bound("maxValue", "maximum", "MAXIMUM", maximum));
            if (rules.ExclusiveMin is { } lower)
                actions.Add(Bound("gtValue", "exclusiveMinimum", "EXCLUSIVE_MINIMUM", lower));
            if (rules.ExclusiveMax is { } upper)
                actions.Add(Bound("ltValue", "exclusiveMaximum", "EXCLUSIVE_MAXIMUM", upper));
            if (rules.MultipleOf is { } divisor)
                actions.Add(Check("multipleOf", "MULTIPLE_OF", StringLiteral(divisor.ToString(CultureInfo.InvariantCulture))));
        }
        else if (kind is IrPrimitiveKind.String or IrPrimitiveKind.Uuid or IrPrimitiveKind.DateTime
                 or IrPrimitiveKind.Date or IrPrimitiveKind.Time)
        {
            if (rules.MinLength is { } minimum)
                actions.Add(Check("minLength", "MIN_LENGTH", Number(minimum)));
            if (rules.MaxLength is { } maximum)
                actions.Add(Check("maxLength", "MAX_LENGTH", Number(maximum)));
            if (rules.Pattern is { Length: > 0 } pattern)
                actions.Add(Check("pattern", "FORMAT", StringLiteral(pattern)));
        }
        return Pipe([.. actions]);
    }

    /// <summary>Avoids rounding a decimal limit while loading the generated JavaScript module.</summary>
    /// <param name="action">The native Valibot comparison for a representable bound.</param>
    /// <param name="rule">The comparison name used by the shared decimal evaluator.</param>
    /// <param name="code">The stable validation issue code for the custom comparison.</param>
    /// <param name="bound">The exact bound from OpenAPI.</param>
    /// <returns>A native comparison or a predicate receiving the original decimal text.</returns>
    private static ExpressionNode Bound(string action, string rule, string code, decimal bound) =>
        ConstraintPredicates.NeedsExactBound(bound)
            ? Check(rule, code, StringLiteral(bound.ToString(CultureInfo.InvariantCulture)))
            : Call(action, Number(bound));

    /// <summary>Uses the shared predicate contract while preserving a stable, value-free diagnostic.</summary>
    /// <param name="rule">The OpenAPI keyword or format name.</param>
    /// <param name="code">The diagnostic identifier.</param>
    /// <param name="bound">The optional rule argument.</param>
    /// <returns>A Valibot check action.</returns>
    private static ExpressionNode Check(string rule, string code, ExpressionNode? bound = null)
    {
        var predicate = ConstraintPredicates.Predicate(rule, bound);
        if (rule is "minProperties" or "maxProperties" or "uniqueItems")
            return Call("check", predicate, StringLiteral(code));

        // A shared predicate accepts unknown. Preserve the primitive's output type in Valibot inference.
        var type = rule is "minimum" or "maximum" or "exclusiveMinimum" or "exclusiveMaximum" or "multipleOf"
            ? "number" : "string";
        return new CallExpressionNode(ValidationAst.Member(Id("v"), "check"), [predicate, StringLiteral(code)],
            typeArguments: [new SimpleTypeNode(new(type), isPrimitive: true), new SimpleTypeNode(new("string"), isPrimitive: true)]);
    }

    /// <summary>Renders representable numeric limits using the ECMAScript decimal separator.</summary>
    /// <param name="value">The checked literal value.</param>
    /// <returns>A culture-independent numeric expression.</returns>
    private static LiteralExpressionNode Number(decimal value) =>
        new(value.ToString(CultureInfo.InvariantCulture), LiteralKind.Number);
}
