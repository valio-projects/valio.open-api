using System.Collections.Immutable;
using System.Globalization;
using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.Ast.Nodes.Types;
using ValIO.Core.IR.Constraints;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Generators.TypeScript.Ast.Builders;
using ValIO.Generators.TypeScript.Ast.Nodes;
using ValIO.Generators.TypeScript.Ast.Nodes.Expressions;
using ValIO.Generators.TypeScript.Options;
using ValIO.Generators.TypeScript.Zod.Ast.Nodes;
using ValIO.Generators.TypeScript.Validation;

namespace ValIO.Generators.TypeScript.Zod.Ast.Builders;

/// <summary>
/// Builds Zod schema expressions from structured AST nodes, retaining wire formats and value constraints.
/// </summary>
public static class ZodExpressionBuilder
{
    /// <summary>
    /// Builds a primitive schema with shared format and value refinements.
    /// </summary>
    /// <param name="primitiveKind">The primitive IR kind.</param>
    /// <param name="useBigInt">Whether int64 values use JavaScript bigint.</param>
    /// <param name="constraints">Value constraints to retain in the schema.</param>
    /// <param name="constraintsRef">An optional reference to exported constraint constants.</param>
    /// <param name="uuidFormat">The configured UUID validation mode.</param>
    /// <param name="description">An optional description attached as schema metadata.</param>
    /// <param name="coerceNumbers">Whether numeric input may be coerced to its runtime representation.</param>
    /// <param name="exactJsonType">The original primitive type when exact JSON numbers are enabled.</param>
    /// <param name="format">The normalized wire format, independent of the selected numeric codec.</param>
    /// <param name="allowLocalTime">Whether the calendar adapter accepts offset-free time values.</param>
    /// <returns>The complete schema expression.</returns>
    public static ZodExpressionSchemaNode BuildPrimitiveExpression(
        IrPrimitiveKind primitiveKind,
        bool useBigInt,
        IrPropertyConstraints? constraints = null,
        string? constraintsRef = null,
        string? uuidFormat = null,
        string? description = null,
        bool coerceNumbers = false,
        IrPrimitiveType? exactJsonType = null,
        string? format = null,
        bool allowLocalTime = false)
    {
        ExpressionNode expr;
        if (exactJsonType is not null && TypeScriptExactJson.IsExact(exactJsonType))
        {
            expr = TypeScriptExactJson.ExactSchema(exactJsonType, constraints);
            if (constraints?.MultipleOf is { } unit)
                expr = MultipleOf(expr, unit, constraintsRef);
        }
        else
        {
            var bigint = useBigInt && primitiveKind == IrPrimitiveKind.Long;
            expr = BuildBasePrimitive(primitiveKind, useBigInt, coerceNumbers && bigint);
            if (primitiveKind == IrPrimitiveKind.Number)
                expr = Chain(expr, "finite", []);
            if ((primitiveKind == IrPrimitiveKind.Integer || primitiveKind == IrPrimitiveKind.Long && !useBigInt)
                && ConstraintPredicates.IntegerRange(format) is { } range)
            {
                expr = Chain(expr, "min", [Lit((decimal)range.Minimum)]);
                expr = Chain(expr, "max", [Lit((decimal)range.Maximum)]);
            }
            expr = ApplyFormatRefinements(expr, primitiveKind, TypeScriptOptionIds.UuidFormat.Resolve(uuidFormat), allowLocalTime);
            if (primitiveKind == IrPrimitiveKind.String && format is "email" or "uri" or "ipv4" or "ipv6" or "hostname" or "duration" or "byte")
                expr = Check(expr, format, null, "FORMAT");
            expr = ApplyConstraints(expr, primitiveKind, constraints, constraintsRef, bigint);
            if (coerceNumbers && !bigint && primitiveKind is IrPrimitiveKind.Integer or IrPrimitiveKind.Long or IrPrimitiveKind.Number)
                expr = Call(MemberAccess(Identifier("z"), "preprocess"), [ConstraintPredicates.NumberParameter(), expr]);
            if (exactJsonType is not null && TypeScriptExactJson.UsesNumberCodec(exactJsonType))
                expr = TypeScriptExactJson.OrdinaryNumberSchema(expr, integer: primitiveKind != IrPrimitiveKind.Number);
        }
        // Carry the OpenAPI property description into the schema as Zod metadata (.describe(...)).
        if (!string.IsNullOrWhiteSpace(description))
        {
            var singleLineDescription = System.Text.RegularExpressions.Regex.Replace(description!, @"\s+", " ").Trim();
            expr = Chain(expr, "describe",
                new[] { (ExpressionNode)new LiteralExpressionNode(singleLineDescription, ValIO.Core.Ast.Enums.LiteralKind.String) });
        }
        return new ZodExpressionSchemaNode(expr);
    }

    /// <summary>
    /// Builds the primitive schema before format and constraint refinements.
    /// </summary>
    /// <param name="kind">The primitive IR kind.</param>
    /// <param name="useBigInt">Whether int64 values use bigint.</param>
    /// <param name="coerceNumbers">Whether numeric input is coerced.</param>
    /// <returns>The base schema expression.</returns>
    private static ExpressionNode BuildBasePrimitive(IrPrimitiveKind kind, bool useBigInt, bool coerceNumbers)
    {
        ExpressionNode baseCall;
        switch (kind)
        {
            case IrPrimitiveKind.String:
            case IrPrimitiveKind.DateTime:
            case IrPrimitiveKind.Date:
            case IrPrimitiveKind.Time:
            case IrPrimitiveKind.Uuid:
                baseCall = Call(MemberAccess(Identifier("z"), "string"), Array.Empty<ExpressionNode>());
                break;
            case IrPrimitiveKind.Number:
                baseCall = BuildNumber("number", coerceNumbers);
                break;
            case IrPrimitiveKind.Integer:
                baseCall = BuildNumber("number", coerceNumbers);
                baseCall = Chain(baseCall, "int", Array.Empty<ExpressionNode>());
                break;
            case IrPrimitiveKind.Long when useBigInt:
                baseCall = BuildNumber("bigint", coerceNumbers);
                break;
            case IrPrimitiveKind.Long:
                baseCall = Chain(BuildNumber("number", coerceNumbers), "int", Array.Empty<ExpressionNode>());
                break;
            case IrPrimitiveKind.Boolean:
                baseCall = Call(MemberAccess(Identifier("z"), "boolean"), Array.Empty<ExpressionNode>());
                break;
            case IrPrimitiveKind.Null:
                baseCall = Call(MemberAccess(Identifier("z"), "null"), Array.Empty<ExpressionNode>());
                break;
            case IrPrimitiveKind.Void:
                baseCall = Call(MemberAccess(Identifier("z"), "void"), Array.Empty<ExpressionNode>());
                break;
            case IrPrimitiveKind.Any:
            default:
                baseCall = Call(MemberAccess(Identifier("z"), "any"), Array.Empty<ExpressionNode>());
                break;
        }

        return baseCall;
    }

    /// <summary>Builds a numeric schema with coercion confined to the requested input boundary.</summary>
    /// <param name="method">The Zod numeric factory.</param>
    /// <param name="coerce">Whether coercion is enabled.</param>
    /// <returns>The numeric schema expression.</returns>
    private static ExpressionNode BuildNumber(string method, bool coerce)
    {
        var target = coerce ? MemberAccess(Identifier("z"), "coerce") : Identifier("z");
        return Call(MemberAccess(target, method), Array.Empty<ExpressionNode>());
    }

    /// <summary>Applies the shared wire-format predicates after string constraints, preserving Zod 3 effects compatibility.</summary>
    /// <param name="expr">The constrained primitive schema.</param>
    /// <param name="kind">The primitive kind.</param>
    /// <param name="uuidFormat">The normalized UUID policy.</param>
    /// <param name="allowLocalTime">Whether to allow a local clock time without an offset.</param>
    /// <returns>The schema with consistent format validation across validator libraries.</returns>
    private static ExpressionNode ApplyFormatRefinements(ExpressionNode expr, IrPrimitiveKind kind, string uuidFormat, bool allowLocalTime)
    {
        return kind switch
        {
            IrPrimitiveKind.Uuid => uuidFormat switch
            {
                TypeScriptOptionIds.UuidFormat.String => expr,
                TypeScriptOptionIds.UuidFormat.Regex => Chain(expr, "regex",
                    new[] { Identifier(TypeScriptOptionIds.UuidFormat.RegexConstName) }),
                _ => Chain(expr, "refine", [StandardStringFormatAst.Build("uuid")]),
            },
            IrPrimitiveKind.DateTime => Chain(expr, "refine", [StandardStringFormatAst.Build("date-time")]),
            IrPrimitiveKind.Date => Chain(expr, "refine", [StandardStringFormatAst.Build("date")]),
            IrPrimitiveKind.Time => Chain(expr, "refine", [StandardStringFormatAst.Build("time", allowLocalTime)]),
            _ => expr
        };
    }

    /// <summary>Applies numeric bounds before custom effects and combines all compatible string rules.</summary>
    /// <param name="expr">The primitive schema expression.</param>
    /// <param name="kind">The primitive kind deciding compatible constraints.</param>
    /// <param name="constraints">The value constraints, when present.</param>
    /// <param name="constraintsRef">An optional generated constants object reference.</param>
    /// <param name="bigInteger">Whether the input uses the bigint representation.</param>
    /// <returns>The constrained schema expression.</returns>
    private static ExpressionNode ApplyConstraints(
        ExpressionNode expr,
        IrPrimitiveKind kind,
        IrPropertyConstraints? constraints,
        string? constraintsRef,
        bool bigInteger)
    {
        if (constraints == null)
            return expr;

        var isNumeric = kind is IrPrimitiveKind.Number or IrPrimitiveKind.Integer or IrPrimitiveKind.Long;
        var isString = kind is IrPrimitiveKind.String or IrPrimitiveKind.Uuid or IrPrimitiveKind.DateTime
            or IrPrimitiveKind.Date or IrPrimitiveKind.Time;
        var useRef = !string.IsNullOrEmpty(constraintsRef);

        if (isNumeric)
        {
            var bounds = new[] {
                (constraints.Min, "min", "minimum", "min", "MINIMUM"),
                (constraints.Max, "max", "maximum", "max", "MAXIMUM"),
                (constraints.ExclusiveMin, "exclusiveMin", "exclusiveMinimum", "gt", "EXCLUSIVE_MINIMUM"),
                (constraints.ExclusiveMax, "exclusiveMax", "exclusiveMaximum", "lt", "EXCLUSIVE_MAXIMUM")
            };
            // Zod 3's first refine wraps the number. Apply native numeric rules before exact checks.
            foreach (var (value, key, _, method, _) in bounds)
                if (value is { } limit && !bigInteger && !ConstraintPredicates.NeedsExactBound(limit))
                    expr = Chain(expr, method, [useRef ? Ref(constraintsRef!, key) : Lit(limit)]);
            foreach (var (value, key, predicate, _, message) in bounds)
                if (value is { } limit && (bigInteger || ConstraintPredicates.NeedsExactBound(limit)))
                    expr = Check(expr, predicate, useRef && !bigInteger ? Ref(constraintsRef!, key + "Exact")
                        : Text(limit.ToString(CultureInfo.InvariantCulture)), message);
            if (constraints.MultipleOf is { } multiple)
                expr = MultipleOf(expr, multiple, constraintsRef);
        }
        else if (isString)
        {
            if (constraints.MinLength is { } min)
                expr = Check(expr, "minLength", useRef ? Ref(constraintsRef!, "minLength") : Lit(min), "MIN_LENGTH");
            if (constraints.MaxLength is { } max)
                expr = Check(expr, "maxLength", useRef ? Ref(constraintsRef!, "maxLength") : Lit(max), "MAX_LENGTH");
            if (!string.IsNullOrEmpty(constraints.Pattern))
                expr = Check(expr, "pattern", useRef ? Ref(constraintsRef!, "pattern") : Text(constraints.Pattern), "FORMAT");
        }
        return expr;
    }

    /// <summary>Preserves the input contract of refinements that run before nested codecs decode the wire data.</summary>
    /// <param name="wireType">Wire input with its original string fields, if a companion is emitted.</param>
    /// <returns>A typed input for a subsequent validation pipeline, or an ordinary unknown input.</returns>
    private static ExpressionNode GuardInput(TypeNode? wireType) =>
        wireType is null
            ? Call(MemberAccess(Identifier("z"), "unknown"), [])
            : new CallExpressionNode(MemberAccess(Identifier("z"), "custom"), [], genericTypeArgument: wireType);

    /// <summary>Applies array bounds to validated values and detects repeated JSON values.</summary>
    /// <param name="schema">The base Zod array expression.</param>
    /// <param name="rules">The constraints for this particular array depth.</param>
    /// <param name="reference">An optional path to the exported rule object.</param>
    /// <param name="wireType">Input type for an invertible companion pipeline, or null for an ordinary parser.</param>
    /// <returns>The array schema with any applicable checks.</returns>
    internal static ExpressionNode ArrayRules(ExpressionNode schema, IrPropertyConstraints? rules, string? reference,
        TypeNode? wireType = null)
    {
        if (rules?.MinItems is { } min)
            schema = Chain(schema, "min", [reference is null ? Lit(min) : Ref(reference, "minItems")]);
        if (rules?.MaxItems is { } max)
            schema = Chain(schema, "max", [reference is null ? Lit(max) : Ref(reference, "maxItems")]);
        if (rules?.UniqueItems != true)
            return schema;
        // Distinct wire objects may project to the same shape when unknown fields are stripped.
        var input = Check(GuardInput(wireType), "uniqueItems", null, "UNIQUE_ITEMS");
        return Chain(input, "pipe", [schema]);
    }

    /// <summary>Guards the original wire value before validation by a named schema can strip keys.</summary>
    /// <param name="schema">The reusable schema reference.</param>
    /// <param name="rules">The additional rules on the use site of the reference.</param>
    /// <param name="wireType">Input type for an invertible companion pipeline, or null for an ordinary parser.</param>
    /// <returns>The reusable schema with any additional validation pipeline.</returns>
    internal static ExpressionNode ReferenceRules(ExpressionNode schema, IrPropertyConstraints? rules,
        TypeNode? wireType = null)
    {
        ExpressionNode? input = null;
        foreach (var (predicate, code) in ConstraintPredicates.ReferenceRules(rules))
        {
            input ??= GuardInput(wireType);
            input = Chain(input, "refine", [predicate, Text(code)]);
        }
        return input is null ? schema : Chain(input, "pipe", [schema]);
    }

    /// <summary>Counts properties on the wire object before Zod can strip unrecognized keys.</summary>
    /// <param name="schema">The model or dictionary expression.</param>
    /// <param name="rules">The constraints on the current object.</param>
    /// <param name="reference">An optional path to the exported rule object.</param>
    /// <param name="wireType">Input type for an invertible companion pipeline, or null for an ordinary parser.</param>
    /// <returns>The original schema or an input check piped into that schema.</returns>
    internal static ExpressionNode ObjectRules(ExpressionNode schema, IrPropertyConstraints? rules, string? reference,
        TypeNode? wireType = null)
    {
        if (rules == null || rules.MinProperties is null && rules.MaxProperties is null)
            return schema;
        ExpressionNode input = GuardInput(wireType);
        if (rules.MinProperties is { } min)
            input = Check(input, "minProperties", reference is null ? Lit(min) : Ref(reference, "minProperties"), "MIN_PROPERTIES");
        if (rules.MaxProperties is { } max)
            input = Check(input, "maxProperties", reference is null ? Lit(max) : Ref(reference, "maxProperties"), "MAX_PROPERTIES");
        return Chain(input, "pipe", [schema]);
    }

    /// <summary>Checks decimal divisibility without taking a floating-point remainder.</summary>
    /// <param name="schema">The schema for a number, bigint or lossless token.</param>
    /// <param name="multiple">The positive unit supplied by the contract.</param>
    /// <param name="reference">An optional path to the exported rule object.</param>
    /// <returns>The refined schema.</returns>
    private static ExpressionNode MultipleOf(ExpressionNode schema, decimal multiple, string? reference) =>
        Check(schema, "multipleOf", string.IsNullOrEmpty(reference)
            ? Text(multiple.ToString(CultureInfo.InvariantCulture)) : Ref(reference, "multipleOfExact"), "MULTIPLE_OF");

    /// <summary>Assigns a fixed diagnostic code to an external wire value predicate.</summary>
    /// <param name="schema">The base expression.</param>
    /// <param name="rule">The exported validation rule.</param>
    /// <param name="bound">A rule argument when required.</param>
    /// <param name="code">The safe code used by detailed validation.</param>
    /// <returns>The refined schema.</returns>
    private static ExpressionNode Check(ExpressionNode schema, string rule, ExpressionNode? bound, string code) =>
        Chain(schema, "refine", [ConstraintPredicates.Predicate(rule, bound), Text(code)]);

    /// <summary>Wraps a wire value so that the TypeScript renderer escapes it once.</summary>
    /// <param name="value">The source string.</param>
    /// <returns>The string literal.</returns>
    private static LiteralExpressionNode Text(string value) => new(value, LiteralKind.String);

    /// <summary>Emits an invariant numeric literal.</summary>
    /// <param name="value">The bound represented by a JavaScript number.</param>
    /// <returns>The numeric expression.</returns>
    private static ExpressionNode Lit(decimal value)
    {
        return new LiteralExpressionNode(value, ValIO.Core.Ast.Enums.LiteralKind.Number);
    }

    /// <summary>Creates an integer constraint literal.</summary>
    /// <param name="value">The exact integer value.</param>
    /// <returns>The literal expression.</returns>
    private static ExpressionNode Lit(int value)
    {
        return new LiteralExpressionNode(value, ValIO.Core.Ast.Enums.LiteralKind.Number);
    }

    /// <summary>Creates structured member access to a generated constraint constant.</summary>
    /// <param name="constraintsRef">The dotted owning object path.</param>
    /// <param name="field">The constraint field name.</param>
    /// <returns>The member-access expression.</returns>
    private static ExpressionNode Ref(string constraintsRef, string field)
    {
        var parts = constraintsRef.Split('.');
        ExpressionNode current = new IdentifierExpressionNode(new IdentifierNode(parts[0]));
        for (var i = 1; i < parts.Length; i++)
        {
            current = new MemberAccessExpressionNode(current, new IdentifierNode(parts[i]));
        }
        return new MemberAccessExpressionNode(current, new IdentifierNode(field));
    }

    /// <summary>Appends an ordinary method call to a schema expression.</summary>
    /// <param name="expr">The owning schema expression.</param>
    /// <param name="method">The method name.</param>
    /// <param name="args">The call arguments.</param>
    /// <returns>The method-call expression.</returns>
    private static ExpressionNode Chain(ExpressionNode expr, string method, IReadOnlyList<ExpressionNode> args)
    {
        var member = new MemberAccessExpressionNode(expr, new IdentifierNode(method));
        return new CallExpressionNode(member, args?.ToImmutableList() ?? ImmutableList<ExpressionNode>.Empty);
    }

    /// <summary>Creates a structured call to a schema factory.</summary>
    /// <param name="target">The called factory expression.</param>
    /// <param name="args">The call arguments.</param>
    /// <returns>The call expression.</returns>
    private static ExpressionNode Call(ExpressionNode target, IReadOnlyList<ExpressionNode> args)
    {
        return new CallExpressionNode(
            target,
            args?.ToImmutableList() ?? ImmutableList<ExpressionNode>.Empty);
    }

    /// <summary>Creates a schema namespace or constant identifier.</summary>
    /// <param name="name">The identifier name.</param>
    /// <returns>The identifier expression.</returns>
    private static ExpressionNode Identifier(string name)
    {
        return new IdentifierExpressionNode(new IdentifierNode(name));
    }

    /// <summary>Creates member access without embedding source code into an identifier.</summary>
    /// <param name="obj">The owning expression.</param>
    /// <param name="member">The member name.</param>
    /// <returns>The member-access expression.</returns>
    private static ExpressionNode MemberAccess(ExpressionNode obj, string member)
    {
        return new MemberAccessExpressionNode(obj, new IdentifierNode(member));
    }
}
