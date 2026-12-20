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
    /// <summary>Writes a value into the JSON representation of an outgoing payload.</summary>
    /// <param name="type">The IR type of the value.</param>
    /// <param name="source">An expression that reads the value without side effects.</param>
    /// <param name="target">The writable destination.</param>
    /// <returns>A statement assigning the encoded value.</returns>
    public StatementNode Encode(IrType type, ExpressionNode source, ExpressionNode target) =>
        ConvertValue(type, source, target, onInvalid: null, depth: 0) ?? Assign(target, source);

    /// <summary>Decodes a field, returning null from the enclosing factory for invalid JSON.</summary>
    /// <param name="type">The expected IR type.</param>
    /// <param name="source">An expression that reads JSON without side effects.</param>
    /// <param name="target">The writable field.</param>
    /// <returns>A statement validating and assigning the decoded value.</returns>
    public StatementNode Decode(IrType type, ExpressionNode source, ExpressionNode target) =>
        ConvertValue(type, source, target, new BlockNode([new ReturnStatementNode(Null())]), depth: 0)
            ?? Assign(target, source);

    /// <summary>Decodes a response directly in its existing payload slot after validation.</summary>
    /// <param name="type">The expected IR response type.</param>
    /// <param name="value">The readable and writable payload slot.</param>
    /// <param name="onInvalid">Statements that return the original response with a decoding error.</param>
    /// <returns>The conversion block, or null when the JSON value is already usable.</returns>
    public BlockNode? DecodeInPlace(IrType type, ExpressionNode value, IReadOnlyList<StatementNode> onInvalid) =>
        ConvertValue(type, value, value, new BlockNode(onInvalid), depth: 0) is { } statement
            ? new BlockNode([statement])
            : null;

    /// <summary>Applies JSON shape checks before typed assignments and propagates nested failures.</summary>
    /// <param name="type">The current IR type, possibly wrapped for nullability or presence.</param>
    /// <param name="source">The value being converted.</param>
    /// <param name="target">The destination of the converted value.</param>
    /// <param name="onInvalid">The early return block for readers, or null when writing JSON.</param>
    /// <param name="depth">The number of enclosing collection scopes.</param>
    /// <returns>The conversion, or null when the value can pass through unchanged.</returns>
    internal StatementNode? ConvertValue(IrType type, ExpressionNode source, ExpressionNode target, BlockNode? onInvalid, int depth)
    {
        if (type is IrOptionalType optional)
            return ConvertValue(WithBounds(optional.InnerType, type), source, target, onInvalid, depth);

        if (type is IrNullableType nullable && onInvalid is not null)
        {
            var inner = ConvertValue(WithBounds(nullable.InnerType, type), source, target, onInvalid, depth);
            return inner is null ? null : new IfStatementNode(
                new BinaryExpressionNode(source, BinaryOperator.NotEqual, Null()), new BlockNode([inner]),
                ReferenceEquals(target, source) ? null : new BlockNode([Assign(target, Null())]));
        }

        switch (IrTypeQueries.UnwrapNullableOptional(type))
        {
            case IrArrayType array:
                return ConvertCollection(array.ElementType, source, target, onInvalid, depth, isArray: true);
            case IrDictionaryType dictionary:
                return ConvertCollection(dictionary.ValueType, source, target, onInvalid, depth, isArray: false);
            case IrModelReference reference when document.ModelsByName.TryGetValue(reference.ModelName, out var model):
                if (model.ScalarType is not null)
                    return ConvertValue(model.ScalarType, source, target, onInvalid, depth);
                if (onInvalid is null)
                    return Assign(target, new ConditionalExpressionNode(
                        And(Is(source, "Object"), Invoke(source, "has_method", Str("to_dict"))),
                        Invoke(source, "to_dict"), source));
                // Open JSON schemas (e.g. JsonElement) retain the original value and all its keys.
                if (model.Properties.Count == 0 && model.Composition is null)
                    return null;
                // Compositions inspect the original JSON kind, including scalar, collection and null branches.
                ExpressionNode shape = model.Composition is null
                    ? Is(source, "Dictionary")
                    : new UnaryExpressionNode(UnaryOperator.LogicalNot, Is(source, "Object"));
                return new IfStatementNode(shape, new BlockNode([
                    new VariableDeclarationStatementNode(new("_decoded"),
                        GDScriptIrTypeMapper.MapValueType(reference, document, modelScript),
                        Invoke(modelScript(model), "from_dict", source)),
                    new IfStatementNode(new BinaryExpressionNode(Id("_decoded"), BinaryOperator.Equal, Null()), onInvalid),
                    Assign(target, Id("_decoded"))
                ]), onInvalid);
            case IrModelReference reference when onInvalid is not null &&
                document.EnumsByName.TryGetValue(reference.ModelName, out var enumeration):
                var enumType = new IrPrimitiveType
                {
                    PrimitiveKind = enumeration.BaseType == IrEnumBaseType.Integer ? IrPrimitiveKind.Integer : IrPrimitiveKind.String,
                    Constraints = reference.Constraints
                };
                return ReadPrimitive(enumType, source, target, onInvalid, enumeration);
            case IrPrimitiveType primitive when onInvalid is not null:
                return ReadPrimitive(primitive, source, target, onInvalid);
            default:
                return null;
        }
    }

    /// <summary>Propagates constraints stored on a wrapper by the shared OpenAPI reader.</summary>
    /// <param name="inner">The nullable or optional value type.</param>
    /// <param name="wrapper">The schema owning the outer constraints.</param>
    /// <returns>The inner type carrying its local or inherited validation metadata.</returns>
    private static IrType WithBounds(IrType inner, IrType wrapper) =>
        inner.Constraints is null && wrapper.Constraints is not null ? inner.WithConstraints(wrapper.Constraints) : inner;

    /// <summary>Validates JSON primitives before Godot can coerce a wrong type or throw a script error.</summary>
    /// <param name="primitive">The underlying primitive and its constraints.</param>
    /// <param name="source">The incoming JSON value.</param>
    /// <param name="target">The destination when the value is valid.</param>
    /// <param name="onInvalid">The early return for invalid input.</param>
    /// <param name="enumeration">The optional set of permitted wire values.</param>
    /// <returns>The guarded assignment, or null for unconstrained values.</returns>
    private static IfStatementNode? ReadPrimitive(
        IrPrimitiveType primitive, ExpressionNode source, ExpressionNode target, BlockNode onInvalid, IrEnum? enumeration = null)
    {
        var kind = primitive.PrimitiveKind;
        var integer = kind is IrPrimitiveKind.Integer or IrPrimitiveKind.Long;
        var numeric = integer || kind == IrPrimitiveKind.Number;
        ExpressionNode? valid = kind switch
        {
            // Multipart files may be bytes or transport-owned objects and are checked at the form boundary.
            IrPrimitiveKind.Any or IrPrimitiveKind.Void or IrPrimitiveKind.File => null,
            IrPrimitiveKind.Boolean => Is(source, "bool"),
            IrPrimitiveKind.Null => new BinaryExpressionNode(source, BinaryOperator.Equal, Null()),
            IrPrimitiveKind.Binary => Is(source, "PackedByteArray"),
            IrPrimitiveKind.Integer or IrPrimitiveKind.Long or IrPrimitiveKind.Number =>
                ValidNumber(source, integer),
            _ => Is(source, "String")
        };
        if (valid is null)
            return null;
        var value = numeric ? Call(integer ? "int" : "float", source) : source;
        if (numeric)
        {
            if (integer && IntegerRange(primitive.Format) is { } range)
            {
                valid = And(valid, new BinaryExpressionNode(value, BinaryOperator.GreaterThanOrEqual, Num(range.Min)));
                valid = And(valid, new BinaryExpressionNode(value, BinaryOperator.LessThanOrEqual, Num(range.Max)));
            }
            valid = CheckBounds(valid, value, primitive.Constraints);
        }
        else if (primitive.Constraints is { } constraints && kind is IrPrimitiveKind.String or IrPrimitiveKind.Uuid
            or IrPrimitiveKind.Date or IrPrimitiveKind.Time or IrPrimitiveKind.DateTime or IrPrimitiveKind.ByteArray)
        {
            if (constraints.MinLength is { } min)
                valid = And(valid, new BinaryExpressionNode(Invoke(value, "length"), BinaryOperator.GreaterThanOrEqual, Num(min)));
            if (constraints.MaxLength is { } max)
                valid = And(valid, new BinaryExpressionNode(Invoke(value, "length"), BinaryOperator.LessThanOrEqual, Num(max)));
        }

        if (enumeration is not null)
        {
            var allowed = new GDScriptArrayExpressionNode(
                [.. enumeration.Values.Select(member => GDScriptEnumAstBuilder.Literal(enumeration, member))]);
            valid = And(valid, Invoke(allowed, "has", value));
        }
        if (!numeric && ReferenceEquals(source, target))
            return new IfStatementNode(new UnaryExpressionNode(UnaryOperator.LogicalNot, valid), onInvalid);

        return new IfStatementNode(valid, new BlockNode([Assign(target, value)]), onInvalid);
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

    /// <summary>Tests the converted number against each declared inclusive and exclusive bound.</summary>
    /// <param name="valid">The predicate establishing that conversion is safe.</param>
    /// <param name="value">The converted number.</param>
    /// <param name="constraints">The optional validation metadata.</param>
    /// <returns>A predicate evaluating the bounds after the type check.</returns>
    private static ExpressionNode CheckBounds(ExpressionNode valid, ExpressionNode value, IrPropertyConstraints? constraints)
    {
        if (constraints?.Min is { } min)
            valid = And(valid, new BinaryExpressionNode(value, BinaryOperator.GreaterThanOrEqual, Bound(min)));
        if (constraints?.Max is { } max)
            valid = And(valid, new BinaryExpressionNode(value, BinaryOperator.LessThanOrEqual, Bound(max)));
        if (constraints?.ExclusiveMin is { } exclusiveMin)
            valid = And(valid, new BinaryExpressionNode(value, BinaryOperator.GreaterThan, Bound(exclusiveMin)));
        if (constraints?.ExclusiveMax is { } exclusiveMax)
            valid = And(valid, new BinaryExpressionNode(value, BinaryOperator.LessThan, Bound(exclusiveMax)));
        return valid;
    }

    /// <summary>Keeps integer limits exact even beyond the mantissa of a Godot float.</summary>
    /// <param name="value">The decimal bound from the shared IR.</param>
    /// <returns>An integer literal when representable, otherwise a floating-point bound.</returns>
    private static LiteralExpressionNode Bound(decimal value) =>
        decimal.IsInteger(value) && value is >= long.MinValue and <= long.MaxValue ? Num((long)value) : Num(value);

    /// <summary>Rejects fractional integers, unsafe JSON floats and overflowing integer strings.</summary>
    /// <remarks>Godot parses JSON numbers as doubles. Larger exact integers can travel as decimal strings.</remarks>
    /// <param name="source">The incoming wire value.</param>
    /// <param name="integer">Whether an integer is required.</param>
    /// <returns>A short-circuiting predicate that avoids casts on incompatible values.</returns>
    private static BinaryExpressionNode ValidNumber(ExpressionNode source, bool integer)
    {
        var validFloat = integer
            ? And(new BinaryExpressionNode(Call("absf", source), BinaryOperator.LessThanOrEqual, Num(9007199254740991L)),
                new BinaryExpressionNode(Call("floorf", source), BinaryOperator.Equal, source))
            : (ExpressionNode)Call("is_finite", source);
        var valid = Or(Is(source, "int"), And(Is(source, "float"), validFloat));
        var validText = integer
            ? And(Invoke(source, "is_valid_int"), Or(
                new BinaryExpressionNode(Call("str", Call("int", source)), BinaryOperator.Equal, source),
                new BinaryExpressionNode(source, BinaryOperator.Equal, Str("-0"))))
            : And(Invoke(source, "is_valid_float"), Call("is_finite", Call("float", source)));
        return Or(valid, And(Is(source, "String"), validText));
    }

    /// <summary>Guards a value-dependent check with a short-circuiting prerequisite.</summary>
    /// <param name="left">The prerequisite.</param>
    /// <param name="right">The guarded expression.</param>
    /// <returns>The conjunction node.</returns>
    private static BinaryExpressionNode And(ExpressionNode left, ExpressionNode right) =>
        new(left, BinaryOperator.LogicalAnd, right);

    /// <summary>Accepts either of two legal representations.</summary>
    /// <param name="left">The first representation.</param>
    /// <param name="right">The fallback representation.</param>
    /// <returns>The disjunction node.</returns>
    private static BinaryExpressionNode Or(ExpressionNode left, ExpressionNode right) =>
        new(left, BinaryOperator.LogicalOr, right);

    /// <summary>Rebuilds changed collections without mutating caller data or losing null elements.</summary>
    /// <param name="element">The IR type of an element or dictionary value.</param>
    /// <param name="source">The source collection.</param>
    /// <param name="target">The destination of the complete result.</param>
    /// <param name="onInvalid">The early return block for readers, or null when writing JSON.</param>
    /// <param name="depth">The scope index used to avoid shadowing outer loop variables.</param>
    /// <param name="isArray">Whether iteration yields values directly instead of dictionary keys.</param>
    /// <returns>The guarded loop, or null for a collection of unchanged values.</returns>
    private IfStatementNode? ConvertCollection(
        IrType element, ExpressionNode source, ExpressionNode target, BlockNode? onInvalid, int depth, bool isArray)
    {
        var item = $"_item_{depth}";
        var value = $"_value_{depth}";
        var converted = $"_converted_{depth}";
        var input = isArray ? (ExpressionNode)Id(item) : Index(source, Id(item));
        var conversion = ConvertValue(element, input, Id(value), onInvalid, depth + 1);
        var kind = isArray ? "Array" : "Dictionary";
        if (conversion is null && onInvalid is null)
            return null;

        var valueType = onInvalid is null ? TypeOf("Variant") : GDScriptIrTypeMapper.MapValueType(element, document, modelScript);
        TypeNode collectionType = onInvalid is null ? TypeOf(kind) :
            isArray ? new ArrayTypeNode(valueType) : new DictionaryTypeNode(TypeOf("String"), valueType);
        var loop = new List<StatementNode>();
        if (!isArray && onInvalid is not null)
            loop.Add(new IfStatementNode(new UnaryExpressionNode(UnaryOperator.LogicalNot, Is(Id(item), "String")), onInvalid));
        loop.Add(new VariableDeclarationStatementNode(new(value), valueType));
        loop.Add(conversion ?? Assign(Id(value), input));
        loop.Add(isArray ? Expr(Invoke(Id(converted), "append", Id(value))) : Assign(Index(Id(converted), Id(item)), Id(value)));
        return new IfStatementNode(Is(source, kind), new BlockNode([
            new VariableDeclarationStatementNode(new(converted), collectionType,
                isArray ? new GDScriptArrayExpressionNode() : new GDScriptDictionaryExpressionNode()),
            new ForEachStatementNode(new(item), source, new BlockNode(loop)),
            Assign(target, Id(converted))
        ]), onInvalid ?? new BlockNode([Assign(target, source)]));
    }
}
