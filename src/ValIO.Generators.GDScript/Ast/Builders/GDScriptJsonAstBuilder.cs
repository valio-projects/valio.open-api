using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.Ast.Nodes.Statements;
using ValIO.Core.Ast.Nodes.Types;
using ValIO.Core.IR;
using ValIO.Core.IR.Constraints;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Core.IR.Utilities;
using ValIO.Generators.GDScript.Ast.Nodes;
using static ValIO.Generators.GDScript.Ast.Nodes.Gd;

namespace ValIO.Generators.GDScript.Ast.Builders;

/// <summary>Builds the same JSON conversions for model fields and HTTP payloads.</summary>
/// <param name="document">The indexed IR supplying model and enum definitions.</param>
/// <param name="modelScript">Resolves a model to a script expression in the caller's scope.</param>
internal sealed class GDScriptJsonAstBuilder(IrDocumentContext document, Func<IrModel, ExpressionNode> modelScript)
{
    /// <summary>Keeps temporary declarations unique when a caller emits several conversions in one scope.</summary>
    private int _nextVariable;

    /// <summary>Writes a value into the JSON representation of an outgoing payload.</summary>
    /// <param name="type">The IR type of the value.</param>
    /// <param name="source">An expression that reads the value without side effects.</param>
    /// <param name="target">The writable destination.</param>
    /// <param name="path">The JSON path passed to nested model writers, or null for a standalone conversion.</param>
    /// <returns>A statement assigning the encoded value.</returns>
    public StatementNode Encode(IrType type, ExpressionNode source, ExpressionNode target, ExpressionNode? path = null) =>
        ConvertValue(type, source, target, onInvalid: null, depth: 0, path) ?? Assign(target, source);

    /// <summary>Decodes a field, returning null from the enclosing factory for invalid JSON.</summary>
    /// <param name="type">The expected IR type.</param>
    /// <param name="source">An expression that reads JSON without side effects.</param>
    /// <param name="target">The writable field.</param>
    /// <param name="path">The JSON path to report to the current validation object, or null for a silent probe.</param>
    /// <returns>A statement validating and assigning the decoded value.</returns>
    public StatementNode Decode(IrType type, ExpressionNode source, ExpressionNode target, ExpressionNode? path = null) =>
        ConvertValue(type, source, target, new BlockNode([new ReturnStatementNode(Null())]), depth: 0, path)
            ?? Assign(target, source);

    /// <summary>Decodes a response directly in its existing payload slot after validation.</summary>
    /// <param name="type">The expected IR response type.</param>
    /// <param name="value">The readable and writable payload slot.</param>
    /// <param name="onInvalid">Statements that return the original response with a decoding error.</param>
    /// <param name="path">The root path of the payload, or null to skip diagnostic collection.</param>
    /// <returns>The conversion block, or null when the JSON value is already usable.</returns>
    public BlockNode? DecodeInPlace(IrType type, ExpressionNode value, IReadOnlyList<StatementNode> onInvalid,
        ExpressionNode? path = null) =>
        ConvertValue(type, value, value, new BlockNode(onInvalid), depth: 0, path) is { } statement
            ? new BlockNode([statement])
            : null;

    /// <summary>Applies JSON shape checks before typed assignments and propagates nested failures.</summary>
    /// <param name="type">The current IR type, possibly wrapped for nullability or presence.</param>
    /// <param name="source">The value being converted.</param>
    /// <param name="target">The destination of the converted value.</param>
    /// <param name="onInvalid">The early return block for readers, or null when writing JSON.</param>
    /// <param name="depth">The number of enclosing collection scopes.</param>
    /// <param name="path">The full field or element path, or null when the caller only needs a match result.</param>
    /// <returns>The conversion, or null when the value can pass through unchanged.</returns>
    internal StatementNode? ConvertValue(IrType type, ExpressionNode source, ExpressionNode target, BlockNode? onInvalid, int depth,
        ExpressionNode? path = null)
    {
        if (type is IrOptionalType optional)
            return ConvertValue(WithBounds(optional.InnerType, type), source, target, onInvalid, depth, path);

        if (type is IrNullableType nullable && onInvalid is not null)
        {
            var inner = ConvertValue(WithBounds(nullable.InnerType, type), source, target, onInvalid, depth, path);
            return inner is null ? null : new IfStatementNode(
                new BinaryExpressionNode(source, BinaryOperator.NotEqual, Null()), new BlockNode([inner]),
                ReferenceEquals(target, source) ? null : new BlockNode([Assign(target, Null())]));
        }

        switch (IrTypeQueries.UnwrapNullableOptional(type))
        {
            case IrArrayType array:
                return ConvertCollection(array.ElementType, source, target, onInvalid, depth, isArray: true, path);
            case IrDictionaryType dictionary:
                return ConvertCollection(dictionary.ValueType, source, target, onInvalid, depth, isArray: false, path);
            case IrModelReference reference when document.ModelsByName.TryGetValue(reference.ModelName, out var model):
                if (model.ScalarType is not null)
                    return ConvertValue(model.ScalarType, source, target, onInvalid, depth, path);
                // Open JSON may contain dictionaries, never callable model objects.
                if (model.Properties.Count == 0 && model.Composition is null)
                    return CheckOpenJson(source, target, onInvalid, path);
                if (onInvalid is null)
                    return new IfStatementNode(
                        new BinaryExpressionNode(Is(source, "Object"), BinaryOperator.LogicalAnd,
                            Invoke(source, "has_method", Str("to_dict"))),
                        new BlockNode([Assign(target, path is null
                            ? Invoke(source, "to_dict")
                            : Invoke(source, "to_dict", Id("validation"), path))]),
                        new BlockNode([Assign(target, source)]));
                // Compositions inspect the original JSON kind, including scalar, collection and null branches.
                ExpressionNode invalidShape = model.Composition is null
                    ? Not(Is(source, "Dictionary"))
                    : Is(source, "Object");
                var decoded = Id($"_decoded_{_nextVariable++}");
                var script = modelScript(model);
                var read = path is null
                    ? Invoke(script, "from_dict", source)
                    : Invoke(script, "from_dict", source, Id("validation"), path);
                return new GDScriptStatementBlockNode([
                    new IfStatementNode(invalidShape, Failure(onInvalid, path, "TYPE_MISMATCH",
                        model.Composition is null ? "Dictionary" : model.Name)),
                    new VariableDeclarationStatementNode(decoded.Identifier,
                        GDScriptIrTypeMapper.MapValueType(reference, document, modelScript), read),
                    // The nested reader already reported the precise failing field.
                    new IfStatementNode(new BinaryExpressionNode(decoded, BinaryOperator.Equal, Null()), onInvalid),
                    Assign(target, decoded)
                ]);
            case IrModelReference reference when onInvalid is not null &&
                document.EnumsByName.TryGetValue(reference.ModelName, out var enumeration):
                var enumType = new IrPrimitiveType
                {
                    PrimitiveKind = enumeration.BaseType == IrEnumBaseType.Integer ? IrPrimitiveKind.Integer : IrPrimitiveKind.String,
                    Constraints = reference.Constraints
                };
                return ReadPrimitive(enumType, source, target, onInvalid, path, enumeration);
            case IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Any }:
                return CheckOpenJson(source, target, onInvalid, path);
            case IrPrimitiveType primitive when onInvalid is not null:
                return ReadPrimitive(primitive, source, target, onInvalid, path);
            default:
                return null;
        }
    }

    /// <summary>Guards unrestricted JSON fields while preserving their original values.</summary>
    /// <param name="source">The value being checked.</param>
    /// <param name="target">The decoded field, or the same slot for in-place response validation.</param>
    /// <param name="onInvalid">The enclosing reader's failure branch.</param>
    /// <param name="path">An absolute path, when the caller provides diagnostics.</param>
    /// <returns>A checked assignment or null for a pass-through conversion.</returns>
    private static StatementNode? CheckOpenJson(ExpressionNode source, ExpressionNode target, BlockNode? onInvalid,
        ExpressionNode? path)
    {
        if (path is null || onInvalid is null)
            return null;
        var guard = new IfStatementNode(Not(Invoke(Id("validation"), "check_json", source, path)), onInvalid);
        return ReferenceEquals(source, target) ? guard : new GDScriptStatementBlockNode([guard, Assign(target, source)]);
    }

    /// <summary>Propagates constraints stored on a wrapper by the shared OpenAPI reader.</summary>
    /// <param name="inner">The nullable or optional value type.</param>
    /// <param name="wrapper">The schema owning the outer constraints.</param>
    /// <returns>The inner type carrying its local or inherited validation metadata.</returns>
    private static IrType WithBounds(IrType inner, IrType wrapper) =>
        inner.Constraints is null && wrapper.Constraints is not null ? inner.WithConstraints(wrapper.Constraints) : inner;

    /// <summary>Inserts a diagnostic before the caller's early return without including the rejected payload.</summary>
    /// <param name="onInvalid">The caller's failure statements, including the return.</param>
    /// <param name="path">The JSON path, or null for a probe that must not publish diagnostics.</param>
    /// <param name="code">The stable machine-readable reason for rejection.</param>
    /// <param name="expected">The type or declaration expected at that location.</param>
    /// <returns>A failure block that records at most one issue.</returns>
    private static BlockNode Failure(BlockNode onInvalid, ExpressionNode? path, string code, string expected) =>
        path is null ? onInvalid : new BlockNode([
            Expr(Invoke(Id("validation"), "add", path, Str(code), Str(expected))),
            .. onInvalid.Statements
        ]);

    /// <summary>Negates a predicate for use in an early return guard.</summary>
    /// <param name="condition">The predicate establishing that a value is usable.</param>
    /// <returns>The predicate rejecting the value.</returns>
    private static UnaryExpressionNode Not(ExpressionNode condition) => new(UnaryOperator.LogicalNot, condition);

    /// <summary>Checks each primitive constraint separately before assigning the converted value.</summary>
    /// <param name="primitive">The underlying primitive and its constraints.</param>
    /// <param name="source">The incoming JSON value.</param>
    /// <param name="target">The destination when the value is valid.</param>
    /// <param name="onInvalid">The early return for invalid input.</param>
    /// <param name="path">The complete field or element path, or null for a silent probe.</param>
    /// <param name="enumeration">The optional set of permitted wire values.</param>
    /// <returns>The guards and assignment, or null for unconstrained values.</returns>
    private GDScriptStatementBlockNode? ReadPrimitive(IrPrimitiveType primitive, ExpressionNode source,
        ExpressionNode target, BlockNode onInvalid, ExpressionNode? path, IrEnum? enumeration = null)
    {
        var kind = primitive.PrimitiveKind;
        // Multipart files may be bytes or transport-owned objects and are checked at the form boundary.
        if (kind is IrPrimitiveKind.Any or IrPrimitiveKind.Void or IrPrimitiveKind.File)
            return null;

        var statements = new List<StatementNode>();
        var value = source;
        if (kind is IrPrimitiveKind.Integer or IrPrimitiveKind.Long or IrPrimitiveKind.Number)
        {
            value = ReadNumber(primitive, source, onInvalid, path, statements);
        }
        else
        {
            var expected = kind switch
            {
                IrPrimitiveKind.Boolean => "bool",
                IrPrimitiveKind.Null => "null",
                IrPrimitiveKind.Binary => "PackedByteArray",
                _ => "String"
            };
            ExpressionNode mismatch = kind == IrPrimitiveKind.Null
                ? new BinaryExpressionNode(source, BinaryOperator.NotEqual, Null())
                : Not(Is(source, expected));
            statements.Add(new IfStatementNode(mismatch, Failure(onInvalid, path, "TYPE_MISMATCH", expected)));
            if (expected == "String")
            {
                if (primitive.Constraints?.MinLength is { } min)
                    statements.Add(new IfStatementNode(
                        new BinaryExpressionNode(Invoke(source, "length"), BinaryOperator.LessThan, Num(min)),
                        Failure(onInvalid, path, "MIN_LENGTH", expected)));
                if (primitive.Constraints?.MaxLength is { } max)
                    statements.Add(new IfStatementNode(
                        new BinaryExpressionNode(Invoke(source, "length"), BinaryOperator.GreaterThan, Num(max)),
                        Failure(onInvalid, path, "MAX_LENGTH", expected)));
            }
        }

        if (enumeration is not null)
        {
            var allowed = new GDScriptArrayExpressionNode(
                [.. enumeration.Values.Select(member => GDScriptEnumAstBuilder.Literal(enumeration, member))]);
            statements.Add(new IfStatementNode(Not(Invoke(allowed, "has", value)),
                Failure(onInvalid, path, "ENUM", enumeration.Name)));
        }
        if (!ReferenceEquals(value, target))
            statements.Add(Assign(target, value));
        return new GDScriptStatementBlockNode(statements);
    }

    /// <summary>Separates type, syntax, precision, conversion and range checks for incoming numbers.</summary>
    /// <remarks>Godot reads unquoted JSON numbers as doubles. Larger exact integers can travel as decimal strings.</remarks>
    /// <param name="primitive">The numeric schema, including the requested width and limits.</param>
    /// <param name="source">The original JSON value.</param>
    /// <param name="onInvalid">The statements to run after rejection.</param>
    /// <param name="path">The JSON path to report, or null when testing a candidate.</param>
    /// <param name="statements">The statements emitted in order before assignment.</param>
    /// <returns>The local containing the validated number.</returns>
    private IdentifierExpressionNode ReadNumber(IrPrimitiveType primitive, ExpressionNode source,
        BlockNode onInvalid, ExpressionNode? path, List<StatementNode> statements)
    {
        var integer = primitive.PrimitiveKind is IrPrimitiveKind.Integer or IrPrimitiveKind.Long;
        var expected = integer ? "int" : "float";
        var invalid = Failure(onInvalid, path, integer ? "INVALID_INTEGER" : "INVALID_NUMBER", expected);
        var outside = Failure(onInvalid, path, "OUT_OF_RANGE", expected);
        var kinds = new GDScriptArrayExpressionNode([Id("TYPE_INT"), Id("TYPE_FLOAT"), Id("TYPE_STRING")]);
        statements.Add(new IfStatementNode(Not(Invoke(kinds, "has", Call("typeof", source))),
            Failure(onInvalid, path, "TYPE_MISMATCH", expected)));
        statements.Add(new IfStatementNode(Is(source, "String"), new BlockNode([
            new IfStatementNode(Not(Invoke(source, integer ? "is_valid_int" : "is_valid_float")), invalid)
        ])));

        if (integer)
        {
            statements.Add(new IfStatementNode(Is(source, "float"), new BlockNode([
                new IfStatementNode(Not(Call("is_finite", source)), invalid),
                new IfStatementNode(new BinaryExpressionNode(Call("absf", source),
                    BinaryOperator.GreaterThan, Num(9007199254740991L)), outside),
                new IfStatementNode(new BinaryExpressionNode(Call("floorf", source), BinaryOperator.NotEqual, source), invalid)
            ])));
        }

        var number = Id($"_number_{_nextVariable++}");
        statements.Add(new VariableDeclarationStatementNode(number.Identifier, TypeOf(expected), Call(expected, source)));
        if (integer)
        {
            // Comparing the canonical string detects silent overflow while retaining the legal spelling -0.
            statements.Add(new IfStatementNode(Is(source, "String"), new BlockNode([
                new IfStatementNode(new BinaryExpressionNode(source, BinaryOperator.NotEqual, Str("-0")), new BlockNode([
                    new IfStatementNode(new BinaryExpressionNode(Call("str", number), BinaryOperator.NotEqual, source), invalid)
                ]))
            ])));
            if (IntegerRange(primitive.Format) is { } range)
            {
                statements.Add(new IfStatementNode(new BinaryExpressionNode(number, BinaryOperator.LessThan, Num(range.Min)), outside));
                statements.Add(new IfStatementNode(new BinaryExpressionNode(number, BinaryOperator.GreaterThan, Num(range.Max)), outside));
            }
        }
        else
        {
            statements.Add(new IfStatementNode(Not(Call("is_finite", number)), invalid));
        }
        CheckBounds(statements, number, primitive.Constraints, outside);
        return number;
    }

    /// <summary>Finds the signed or unsigned width when the source explicitly constrains an integer.</summary>
    /// <param name="format">The normalized OpenAPI numeric format.</param>
    /// <returns>The representable inclusive range, or null for the full Godot integer range.</returns>
    internal static (long Min, long Max)? IntegerRange(string? format) => format switch
    {
        "int8" or "sbyte" => (sbyte.MinValue, sbyte.MaxValue),
        "uint8" => (byte.MinValue, byte.MaxValue),
        "int16" or "short" => (short.MinValue, short.MaxValue),
        "uint16" or "ushort" => (ushort.MinValue, ushort.MaxValue),
        "int32" => (int.MinValue, int.MaxValue),
        "uint32" => (uint.MinValue, uint.MaxValue),
        "uint64" => (0, long.MaxValue),
        _ => null
    };

    /// <summary>Rejects each violated numeric bound independently after conversion.</summary>
    /// <param name="statements">The surrounding sequence of guards.</param>
    /// <param name="value">The converted number.</param>
    /// <param name="constraints">The optional validation metadata.</param>
    /// <param name="outside">The early return used for an out-of-range value.</param>
    private static void CheckBounds(List<StatementNode> statements, ExpressionNode value, IrPropertyConstraints? constraints,
        BlockNode outside)
    {
        if (constraints?.Min is { } min)
            statements.Add(new IfStatementNode(new BinaryExpressionNode(value, BinaryOperator.LessThan, Bound(min)), outside));
        if (constraints?.Max is { } max)
            statements.Add(new IfStatementNode(new BinaryExpressionNode(value, BinaryOperator.GreaterThan, Bound(max)), outside));
        if (constraints?.ExclusiveMin is { } exclusiveMin)
            statements.Add(new IfStatementNode(new BinaryExpressionNode(value, BinaryOperator.LessThanOrEqual, Bound(exclusiveMin)), outside));
        if (constraints?.ExclusiveMax is { } exclusiveMax)
            statements.Add(new IfStatementNode(new BinaryExpressionNode(value, BinaryOperator.GreaterThanOrEqual, Bound(exclusiveMax)), outside));
    }

    /// <summary>Keeps integer limits exact even beyond the mantissa of a Godot float.</summary>
    /// <param name="value">The decimal bound from the shared IR.</param>
    /// <returns>An integer literal when representable, otherwise a floating-point bound.</returns>
    private static LiteralExpressionNode Bound(decimal value) =>
        decimal.IsInteger(value) && value is >= long.MinValue and <= long.MaxValue ? Num((long)value) : Num(value);

    /// <summary>Rebuilds changed collections without mutating caller data or losing null elements.</summary>
    /// <param name="element">The IR type of an element or dictionary value.</param>
    /// <param name="source">The source collection.</param>
    /// <param name="target">The destination of the complete result.</param>
    /// <param name="onInvalid">The early return block for readers, or null when writing JSON.</param>
    /// <param name="depth">The scope index used to avoid shadowing outer loop variables.</param>
    /// <param name="isArray">Whether iteration yields values directly instead of dictionary keys.</param>
    /// <param name="path">The owning collection path, or null when no diagnostics are requested.</param>
    /// <returns>The guarded loop, or null for a collection of unchanged values.</returns>
    private StatementNode? ConvertCollection(IrType element, ExpressionNode source, ExpressionNode target,
        BlockNode? onInvalid, int depth, bool isArray, ExpressionNode? path)
    {
        var item = $"_item_{depth}";
        var value = $"_value_{depth}";
        var converted = Id($"_converted_{_nextVariable++}");
        var input = isArray ? (ExpressionNode)Id(item) : Index(source, Id(item));
        // The output array contains exactly the preceding elements until this iteration appends its value.
        var elementPath = path is null ? null : isArray
            ? Invoke(Id("Validation"), "index", path, Invoke(converted, "size"))
            : Invoke(Id("Validation"), "field", path, Id(item));
        var conversion = ConvertValue(element, input, Id(value), onInvalid, depth + 1, elementPath);
        var kind = isArray ? "Array" : "Dictionary";
        if (conversion is null && onInvalid is null)
            return null;

        var valueType = onInvalid is null ? TypeOf("Variant") : GDScriptIrTypeMapper.MapValueType(element, document, modelScript);
        TypeNode collectionType = onInvalid is null ? TypeOf(kind) :
            isArray ? new ArrayTypeNode(valueType) : new DictionaryTypeNode(TypeOf("String"), valueType);
        var loop = new List<StatementNode>();
        if (!isArray && onInvalid is not null)
            loop.Add(new IfStatementNode(Not(Is(Id(item), "String")), Failure(onInvalid, path, "TYPE_MISMATCH", "String")));
        loop.Add(new VariableDeclarationStatementNode(new(value), valueType));
        loop.Add(conversion ?? Assign(Id(value), input));
        loop.Add(isArray ? Expr(Invoke(converted, "append", Id(value))) : Assign(Index(converted, Id(item)), Id(value)));
        // A caller can supply an untyped dictionary. Never pass a rejected key to Validation.field.
        if (!isArray && onInvalid is null && path is not null)
            loop = [new IfStatementNode(Is(Id(item), "String"), new BlockNode(loop),
                Failure(new BlockNode(), path, "TYPE_MISMATCH", "String"))];
        StatementNode[] body = [
            new VariableDeclarationStatementNode(converted.Identifier, collectionType,
                isArray ? new GDScriptArrayExpressionNode() : new GDScriptDictionaryExpressionNode()),
            new ForEachStatementNode(new(item), source, new BlockNode(loop)),
            Assign(target, converted)
        ];
        if (onInvalid is null)
            return new IfStatementNode(Is(source, kind), new BlockNode(body), new BlockNode([Assign(target, source)]));
        return new GDScriptStatementBlockNode([
            new IfStatementNode(Not(Is(source, kind)), Failure(onInvalid, path, "TYPE_MISMATCH", kind)),
            .. body
        ]);
    }
}
