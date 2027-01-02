using System.Globalization;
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
using ValIO.Generators.Cpp.Ast.Nodes;
using ValIO.Generators.Cpp.Services;

namespace ValIO.Generators.Cpp.Ast.Builders;

/// <summary>Builds separate Unreal guards whose diagnostics identify the schema location and failed rule.</summary>
/// <param name="mapper">The operation's type mapper and declaration indexes.</param>
/// <param name="naming">The field identifiers used by the generated parameter and model structs.</param>
/// <param name="library">The operation's unique symbol prefix, including in Unreal unity builds.</param>
internal sealed partial class UEValidationAstBuilder(UETypeMapper mapper, UENamingConvention naming, string library)
{
    /// <summary>Determines the early return used by a JSON predicate.</summary>
    private enum GuardTarget
    {
        /// <summary>An input validator or shared DTO decoder returns a static diagnostic.</summary>
        Diagnostic,
        /// <summary>The response parser returns its typed failure.</summary>
        Response,
        /// <summary>A schema alternative returns false without mutating the caller's result.</summary>
        Alternative
    }

    /// <summary>Reuses equal branch predicates within one endpoint while retaining all oneOf occurrences.</summary>
    private readonly List<(IrType Schema, IdentifierExpressionNode Name)> _schemas = [];
    /// <summary>Orders matchers after their dependencies.</summary>
    private readonly List<CppFreeFunctionNode> _definitions = [];
    /// <summary>Declares recursive matchers before their first use.</summary>
    private readonly Dictionary<string, CppFreeFunctionNode> _forwards = new(StringComparer.Ordinal);

    /// <summary>Gets the endpoint's file-local JSON predicates in dependency order.</summary>
    /// <value>Only the functions actually referenced by request and response validators.</value>
    public IReadOnlyList<AstNode> Matchers => [.. _forwards.Values, .. _definitions];

    /// <summary>Indicates that at least one predicate uses an OpenAPI string pattern.</summary>
    /// <value>True when the source needs Unreal's regular expression and internationalization headers.</value>
    public bool UsesPattern { get; private set; }

    /// <summary>Returns a static schema diagnostic without allocating a DTO or copying user input.</summary>
    /// <param name="test">The failure predicate.</param>
    /// <param name="diagnostic">The fixed field path and failed check.</param>
    /// <returns>A branch returning a non-null diagnostic pointer from Validate.</returns>
    private static IfStatementNode InvalidField(ExpressionNode test, string diagnostic) =>
        new(test, new BlockNode([new ReturnStatementNode(Text(diagnostic))]));

    /// <summary>Preserves the operation identity when a Blueprint action completes before acquiring a client.</summary>
    /// <param name="requestName">The same static name used by the native request builder.</param>
    /// <param name="requestId">The active Blueprint proxy's request ID.</param>
    /// <returns>Statements initializing the local request metadata without reading any supplied arguments.</returns>
    internal static IReadOnlyList<StatementNode> LocalRequestMeta(string requestName, ExpressionNode requestId) =>
    [
        new VariableDeclarationStatementNode(new("Meta"), new SimpleTypeNode(new("FValIORequestMeta")),
            new CppListInitializationNode([])),
        Assign(Member(Id("Meta"), "RequestId"), requestId),
        Assign(Member(Id("Meta"), "RequestName"), Text(requestName))
    ];

    /// <summary>Converts one header token without accepting the text null as an absent or null value.</summary>
    /// <param name="kind">The selected JSON token class suffix.</param>
    /// <param name="raw">The unquoted HTTP text.</param>
    /// <param name="field">The shared JSON pointer being initialized.</param>
    /// <param name="pointer">The common JSON pointer type.</param>
    /// <param name="path">The static diagnostic path.</param>
    /// <returns>Strict boolean guards when needed and the initialized token.</returns>
    private static IEnumerable<StatementNode> HeaderToken(string kind, ExpressionNode raw, IdentifierExpressionNode field,
        TypeNode pointer, string path)
    {
        if (kind == "Boolean")
        {
            var truth = TextMatch(raw, ["true"]);
            yield return FailedRead(new BinaryExpressionNode(Not(truth), BinaryOperator.LogicalAnd,
                Not(TextMatch(raw, ["false"]))), path + ".expected_boolean");
            raw = truth;
        }
        yield return new VariableDeclarationStatementNode(field.Identifier, pointer, new CallExpressionNode(Id("MakeShared"),
            [raw], genericTypeArgument: new SimpleTypeNode(new("FJsonValue" + kind))));
    }

    /// <summary>Applies byte-count limits to unencoded binary payloads, including explicit empty buffers.</summary>
    /// <param name="constraints">Length constraints on the binary schema.</param>
    /// <param name="bytes">The native byte array.</param>
    /// <param name="path">The static diagnostic path.</param>
    /// <param name="target">The caller that handles an unsuccessful predicate.</param>
    /// <returns>The applicable byte-length guards.</returns>
    private IEnumerable<StatementNode> BinaryChecks(IrPropertyConstraints? constraints, ExpressionNode bytes,
        string path, GuardTarget target)
    {
        var count = Invoke(bytes, "Num");
        if (constraints?.MinLength is { } min)
            yield return FailedValue(target, new BinaryExpressionNode(count, BinaryOperator.LessThan,
                mapper.Rules.Reference(constraints, UEFieldRule.MinLength, Number(min))), path + ".min_length");
        if (constraints?.MaxLength is { } max)
            yield return FailedValue(target, new BinaryExpressionNode(count, BinaryOperator.GreaterThan,
                mapper.Rules.Reference(constraints, UEFieldRule.MaxLength, Number(max))), path + ".max_length");
    }

    /// <summary>Checks and decodes each declared response representation without exposing partial values.</summary>
    /// <param name="response">The schema for the body being decoded.</param>
    /// <param name="target">The destination property in the result struct.</param>
    /// <param name="success">Whether an untyped media choice has no result slot.</param>
    /// <returns>The applicable decoder, guarded when the selector also covers bodyless statuses.</returns>
    /// <exception cref="NotSupportedException">The target type cannot be represented in a reflected property.</exception>
    public BlockNode ReadBody(IrResponse response, string target, bool success = false)
    {
        if (UEResponseStatus.IsBodyless(response.StatusCode))
            return new BlockNode([new ReturnStatementNode(Id("Out"))]);

        var decoder = ReadNegotiatedBody(response, target, success);
        if (!UEResponseStatus.RequiresBodyStatusCheck(response.StatusCode))
            return decoder;

        return new BlockNode([
            new IfStatementNode(Not(ResponseStatusAllowsBody()), new BlockNode([new ReturnStatementNode(Id("Out"))])),
            .. decoder.Statements
        ]);
    }

    /// <summary>Uses the runtime's HTTP body predicate for class ranges and the default declaration.</summary>
    /// <returns>A call testing the received status without reading response data.</returns>
    private static CallExpressionNode ResponseStatusAllowsBody() =>
        new(Member(Id("FValIOResponse"), "StatusAllowsBody", scope: true), [Member(Id("Response"), "StatusCode")]);

    /// <summary>Selects and decodes the representation declared for a response that can carry content.</summary>
    /// <param name="response">The selected response declaration.</param>
    /// <param name="target">The destination property in the result struct.</param>
    /// <param name="success">Whether an untyped media choice has no result slot.</param>
    /// <returns>The typed decoder or a direct assignment for raw bytes and text.</returns>
    /// <exception cref="NotSupportedException">The target type cannot be represented in a reflected property.</exception>
    private BlockNode ReadNegotiatedBody(IrResponse response, string target, bool success)
    {
        // Untyped errors have only the raw FString slot, even when several media names are advertised.
        if (response.MediaTypes.Count < 2 || response.Type is null && response.MediaTypes.All(m => m.Type is null))
            return ReadRepresentation(response, target, UETypeMapper.PrimaryMediaType(response));

        var path = "response." + target;
        var branches = ReadFailure(path + ".unsupported_media_type");
        // Resolve a qualified media type before the unqualified type or a wildcard, regardless
        // of declaration order. The original index identifies the reflected result slot.
        var order = Enumerable.Range(0, response.MediaTypes.Count)
            .OrderByDescending(index => MediaPriority(response.MediaTypes[index].Name));
        foreach (var index in order.Reverse())
        {
            var media = response.MediaTypes[index];
            var matches = Invoke(Id("Response"), "MatchesContentType", Text(media.Name));
            var slot = UEResultAstBuilder.MediaField(response, target, index);
            var decode = success && response.Type is null && media.Type is null
                ? new BlockNode([new ReturnStatementNode(Id("Out"))])
                : ReadRepresentation(new IrResponse(response) { Type = media.Type }, slot, media.Name);
            branches = new BlockNode([new IfStatementNode(matches, decode, branches)]);
        }
        if (response.Type is null || !UETypeMapper.IsOptional(response.Type)) return branches;

        // Missing optional content is not a request for the default representation.
        var omitted = Id("bResponseBodyOmitted");
        var missing = new BinaryExpressionNode(
            Invoke(Invoke(Id("Response"), "GetContentType"), "IsEmpty"), BinaryOperator.LogicalAnd,
            Invoke(Member(Id("Response"), "BodyBytes"), "IsEmpty"));
        return new BlockNode([
            new VariableDeclarationStatementNode(omitted.Identifier,
                new CppQualifiedTypeNode(new SimpleTypeNode(new("bool"), isPrimitive: true), isConst: true), missing),
            new IfStatementNode(omitted, new BlockNode([new ReturnStatementNode(Id("Out"))])),
            .. branches.Statements
        ]);
    }

    /// <summary>Ranks exact media types above type ranges and global wildcards.</summary>
    /// <param name="value">One media key from the response schema.</param>
    /// <returns>Specificity followed by the number of required parameters, respecting quoted values.</returns>
    private static (int Specificity, int Parameters) MediaPriority(string value)
    {
        if (!System.Net.Http.Headers.MediaTypeHeaderValue.TryParse(value, out var media)) return (0, 0);
        var type = media.MediaType ?? string.Empty;
        var specificity = type == "*/*" ? 0 : type.EndsWith("/*", StringComparison.Ordinal) ? 1 : 2;
        return (specificity, media.Parameters.Count);
    }

    /// <summary>Reads one selected response representation into its reflected result slot.</summary>
    /// <param name="response">The schema for the selected representation.</param>
    /// <param name="target">The result field name.</param>
    /// <param name="media">The selected media type including optional parameters.</param>
    /// <returns>The decoder for text, raw bytes or JSON.</returns>
    private BlockNode ReadRepresentation(IrResponse response, string target, string? media)
    {
        var destination = Member(Id("Out"), target);
        if (response.Type is null)
            return new BlockNode([Assign(destination, Invoke(Id("Response"), "GetBodyAsString"))]);
        var schema = UETypeMapper.ValueType(response.Type);
        var stateName = UETypeMapper.PresenceName(target, response.Type, required: true);
        var text = media is not null && UETypeMapper.IsTextMedia(media);
        var binary = schema is IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Binary or IrPrimitiveKind.ByteArray or IrPrimitiveKind.File };
        if (text || binary)
        {
            var raw = new List<StatementNode>();
            var bytes = Member(Id("Response"), "BodyBytes");
            var limits = response.Type.Constraints ?? schema.Constraints;
            if (binary)
            {
                raw.AddRange(BinaryChecks(limits, bytes, "response." + target, GuardTarget.Response));
                raw.Add(Assign(destination, bytes));
            }
            else
            {
                var decoded = Id("DecodedText");
                raw.Add(FailedRead(new BinaryExpressionNode(Not(Invoke(bytes, "IsEmpty")), BinaryOperator.LogicalAnd,
                    Not(Invoke(Id("Response"), "IsTextBody"))), "response." + target + ".invalid_text"));
                raw.Add(new VariableDeclarationStatementNode(decoded.Identifier, new SimpleTypeNode(new("FString")),
                    Invoke(Id("Response"), "GetBodyAsString")));
                if (schema is not IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.String or IrPrimitiveKind.Date
                    or IrPrimitiveKind.Time or IrPrimitiveKind.DateTime } primitive)
                {
                    if (HeaderKind(schema) is not { } kind)
                        return ReadFailure("response." + target + ".unsupported_type");
                    raw.AddRange(ReadProperty(response.Type, target, kind).Statements);
                    return new BlockNode(raw);
                }
                foreach (var (test, reason) in Rules(primitive, decoded, limits))
                    raw.Add(FailedRead(test, "response." + target + "." + reason));
                raw.Add(Assign(destination, new CallExpressionNode(Id("MoveTemp"), [decoded])));
            }
            if (stateName != null)
                raw.Add(Assign(Member(Id("Out"), stateName), State("Value")));
            return new BlockNode(raw);
        }
        if (stateName != null || schema is not IrModelReference reference
            || !mapper.DocumentContext.ModelsByName.TryGetValue(reference.ModelName, out var model))
            return ReadProperty(response.Type, target);

        var type = mapper.MapType(reference);
        var path = "response." + target;
        var modelLimits = response.Type.Constraints ?? schema.Constraints;
        var key = (reference.ModelName, modelLimits);
        IdentifierExpressionNode? decoder;
        if (modelLimits is null && mapper.Rules.SharedModels.ContainsKey(reference.ModelName))
        {
            UsesSharedDecoders = true;
            decoder = new IdentifierExpressionNode(mapper.Rules.Decoder(reference.ModelName));
        }
        else if (!_decoders.TryGetValue(key, out decoder))
            return ReadObject(model, type, destination, path, modelLimits, GuardTarget.Response);

        if (decoder is null)
        {
            // The common decoder returns a static suffix. Each branch supplies its own result
            // field and path, so Body403 stays distinct from Body404 in Blueprint and in errors.
            var name = library + "Decode" + UEContractRules.Identifier(reference.ModelName);
            decoder = Id(name);
            for (var index = 2; _decoders.Values.Any(item => item?.Identifier.Name == decoder.Identifier.Name); index++)
                decoder = Id(name + index.ToString(CultureInfo.InvariantCulture));
            _decoders[key] = decoder;
            _definitions.Add(BuildDecoder(decoder.Identifier, model, type, modelLimits));
        }
        var error = Id("DecodeError");
        return new BlockNode([
            new VariableDeclarationStatementNode(error.Identifier, UEApiAstBuilder.DiagnosticType(),
                new CallExpressionNode(decoder, [Id("Response"), destination])),
            new ReturnStatementNode(new CallExpressionNode(Member(Id("ValIO"), "FinishDecode", scope: true),
                [Id("Out"), Text(path), error]))
        ]);
    }

    /// <summary>Indicates that this endpoint needs the module-private decoder declarations.</summary>
    /// <value>True once at least one branch calls a shared function.</value>
    internal bool UsesSharedDecoders { get; private set; }

    /// <summary>Creates a decoder which reports only the failing suffix, leaving the full path to its caller.</summary>
    /// <param name="name">The unique function symbol.</param>
    /// <param name="model">The object schema.</param>
    /// <param name="type">The destination struct type.</param>
    /// <param name="limits">Local constraints, or null for a common decoder.</param>
    /// <returns>A definition that publishes its destination only after successful conversion.</returns>
    internal CppFreeFunctionNode BuildDecoder(IdentifierNode name, IrModel model, TypeNode type, IrPropertyConstraints? limits)
    {
        var body = ReadObject(model, type, Id("Destination"), string.Empty, limits, GuardTarget.Diagnostic);
        return new CppFreeFunctionNode(name, UEApiAstBuilder.DiagnosticType(),
            [new CppParameterNode(new("Response"), new SimpleTypeNode(new("FValIOResponse")), isConst: true, isReference: true),
             new CppParameterNode(new("Destination"), type, isReference: true)],
            UEConditionLocals.Rewrite(new BlockNode([.. body.Statements,
                new ReturnStatementNode(new LiteralExpressionNode(null, LiteralKind.Null))])));
    }

    /// <summary>Stores only repeated JSON model contracts. Definitions are emitted on first use.</summary>
    private readonly Dictionary<(string Model, IrPropertyConstraints? Limits), IdentifierExpressionNode?> _decoders = [];

    /// <summary>Finds model payloads reused across statuses or negotiated media without merging distinct wrapper states.</summary>
    /// <param name="responses">The normalized response contracts of this operation.</param>
    public void PlanDecoders(IReadOnlyList<IrResponse> responses)
    {
        var seen = new HashSet<(string Model, IrPropertyConstraints? Limits)>();
        foreach (var response in responses.Where(response => !UEResponseStatus.IsBodyless(response.StatusCode)))
        {
            IEnumerable<IrType?> schemas = response.MediaTypes.Count > 1
                ? response.MediaTypes.Select(media => media.Type) : [response.Type];
            foreach (var schema in schemas.OfType<IrModelReference>())
            {
                var key = (schema.ModelName, schema.Constraints);
                if (!seen.Add(key)) _decoders.TryAdd(key, null);
            }
        }
    }

    /// <summary>Validates and converts an object into a temporary before publishing the complete value.</summary>
    /// <param name="model">The declared DTO schema.</param>
    /// <param name="type">Reflected native DTO type.</param>
    /// <param name="destination">The caller's actual result slot or a helper's output reference.</param>
    /// <param name="path">A full diagnostic path or the empty prefix for a shared reader.</param>
    /// <param name="constraints">Limits at this use site.</param>
    /// <param name="guard">Whether failure returns an operation result or a static diagnostic suffix.</param>
    /// <returns>Guarded object read and final assignment.</returns>
    private BlockNode ReadObject(IrModel model, TypeNode type, ExpressionNode destination, string path,
        IrPropertyConstraints? constraints, GuardTarget guard)
    {
        var json = Id("JsonObject");
        var dto = Id("DecodedBody");
        var convert = new CallExpressionNode(Member(Id("FValIOJsonSerializer"), "JsonObjectToStruct", scope: true), [
            json, new CallExpressionNode(Member(new CppTypeExpressionNode(type), "StaticStruct", scope: true)),
            new UnaryExpressionNode(UnaryOperator.AddressOf, dto)
        ]);
        return new BlockNode([
            FailedValue(guard, Invoke(Member(Id("Response"), "BodyBytes"), "IsEmpty"), path + ".empty"),
            new VariableDeclarationStatementNode(new("JsonObject"),
                new CppQualifiedTypeNode(new GenericTypeNode(new("TSharedPtr"), [new SimpleTypeNode(new("FJsonObject"))]), isConst: true),
                Invoke(Id("Response"), "GetBodyAsJson")),
            FailedValue(guard, Not(Invoke(json, "IsValid")), path + ".invalid_json_object"),
            .. ObjectChecks(model, json, path, new HashSet<string>(StringComparer.Ordinal),
                guard, constraints: constraints),
            new VariableDeclarationStatementNode(new("DecodedBody"), type, new CppListInitializationNode([])),
            FailedValue(guard, Not(convert), path + ".conversion"),
            Assign(destination, new CallExpressionNode(Id("MoveTemp"), [dto]))
        ]);
    }

    /// <summary>Reads scalar and collection roots through reflection without requiring a UStruct on the payload.</summary>
    /// <param name="schema">The response payload type.</param>
    /// <param name="target">The reflected result field that describes the target type.</param>
    /// <param name="textKind">The scalar token class for unquoted text, or null for a JSON response.</param>
    /// <returns>The guarded property decoder with a separate temporary for conversion.</returns>
    private BlockNode ReadProperty(IrType schema, string target, string? textKind = null)
    {
        var path = "response." + target;
        var value = Id("JsonValue");
        var property = Id("BodyProperty");
        var propertyType = new SimpleTypeNode(new("FProperty"));
        var parse = Invoke(Id("Response"), "GetBodyAsJsonValue");
        var lookup = new CallExpressionNode(Id("FindFProperty"), [Invoke(Id("Out"), "StaticStruct"), Text(target)],
            genericTypeArgument: propertyType);
        var convert = new CallExpressionNode(Member(Id("FValIOJsonSerializer"), "JsonValueToProperty", scope: true),
            [value, property, new UnaryExpressionNode(UnaryOperator.AddressOf, Id("DecodedBody"))]);
        var stateName = UETypeMapper.PresenceName(target, schema, required: true);
        var statements = new List<StatementNode>();
        var pointer = new GenericTypeNode(new("TSharedPtr"), [new SimpleTypeNode(new("FJsonValue"))]);
        if (textKind != null)
            statements.AddRange(HeaderToken(textKind, Id("DecodedText"), value, pointer, path));
        else
        {
            var empty = Invoke(Member(Id("Response"), "BodyBytes"), "IsEmpty");
            if (UETypeMapper.IsOptional(schema))
                statements.Add(new IfStatementNode(empty, new BlockNode([new ReturnStatementNode(Id("Out"))])));
            else
                statements.Add(FailedRead(empty, path + ".empty"));
            statements.Add(new VariableDeclarationStatementNode(value.Identifier, pointer, parse));
            statements.Add(FailedRead(Not(Invoke(value, "IsValid")), path + ".invalid_json"));
        }
        if (stateName != null && UETypeMapper.IsNullable(schema))
        {
            var onNull = new List<StatementNode>();
            if (UETypeMapper.UsesJsonValue(schema))
                onNull.Add(Assign(Member(Id("Out"), target), new CallExpressionNode(Member(Id("FValIOJsonValue"), "Null", scope: true))));
            onNull.Add(Assign(Member(Id("Out"), stateName), State("Null")));
            onNull.Add(new ReturnStatementNode(Id("Out")));
            var isNull = new CallExpressionNode(Member(value, "IsNull", arrow: true));
            if (UETypeMapper.ValueType(schema) is IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Null })
            {
                statements.Add(FailedRead(Not(isNull), path + ".expected_null"));
                statements.AddRange(onNull);
                return new BlockNode(statements);
            }
            statements.Add(new IfStatementNode(isNull, new BlockNode(onNull)));
        }
        statements.AddRange(ValueChecks(schema, schema.Constraints, value, path, new HashSet<string>(StringComparer.Ordinal)));
        statements.AddRange([
            new VariableDeclarationStatementNode(property.Identifier, new CppQualifiedTypeNode(propertyType, isPointer: true), lookup),
            FailedRead(Not(property), path + ".missing_property"),
            new VariableDeclarationStatementNode(new("DecodedBody"), mapper.MapType(schema), new CppListInitializationNode([])),
            FailedRead(Not(convert), path + ".conversion"),
            Assign(Member(Id("Out"), target), new CallExpressionNode(Id("MoveTemp"), [Id("DecodedBody")]))
        ]);
        if (stateName != null)
            statements.Add(Assign(Member(Id("Out"), stateName), State("Value")));
        return new BlockNode(statements);
    }

    /// <summary>Applies integer wire ranges and rounds fractional schema limits without conversion to floating point.</summary>
    /// <param name="primitive">The integer schema and its declared format.</param>
    /// <param name="value">The reflected integer or losslessly parsed JSON token.</param>
    /// <param name="constraints">Additional bounds imposed by the schema.</param>
    /// <returns>Invalid range predicates, omitting bounds guaranteed by the storage type.</returns>
    private IEnumerable<(ExpressionNode Test, string Reason)> IntegerRules(
        IrPrimitiveType primitive, ExpressionNode value, IrPropertyConstraints? constraints)
    {
        var range = UETypeMapper.IntegerRange(primitive.Format);
        if (UETypeMapper.NarrowInteger(primitive.Format) is { } wire)
        {
            yield return (new BinaryExpressionNode(value, BinaryOperator.LessThan, Id("MIN_" + wire)), "format_minimum");
            yield return (new BinaryExpressionNode(value, BinaryOperator.GreaterThan, Id("MAX_" + wire)), "format_maximum");
        }
        if (constraints is null)
            yield break;
        (decimal min, decimal max) = range ?? (UETypeMapper.IsUInt64(primitive) ? (0m, (decimal)ulong.MaxValue)
            : primitive.PrimitiveKind == IrPrimitiveKind.Long ? (long.MinValue, long.MaxValue) : (int.MinValue, int.MaxValue));
        if (constraints.Min is { } minimum && minimum > min)
            yield return (minimum > max ? Boolean(true) : new BinaryExpressionNode(value, BinaryOperator.LessThan,
                mapper.Rules.Reference(constraints, UEFieldRule.IntegerMin, Number(decimal.Ceiling(minimum)))), "minimum");
        if (constraints.Max is { } maximum && maximum < max)
            yield return (maximum < min ? Boolean(true) : new BinaryExpressionNode(value, BinaryOperator.GreaterThan,
                mapper.Rules.Reference(constraints, UEFieldRule.IntegerMax, Number(decimal.Floor(maximum)))), "maximum");
        if (constraints.ExclusiveMin is { } lower && lower >= min)
            yield return (lower >= max ? Boolean(true) : new BinaryExpressionNode(value, BinaryOperator.LessThanOrEqual,
                mapper.Rules.Reference(constraints, UEFieldRule.IntegerExclusiveMin, Number(decimal.Floor(lower)))), "exclusive_minimum");
        if (constraints.ExclusiveMax is { } upper && upper <= max)
            yield return (upper <= min ? Boolean(true) : new BinaryExpressionNode(value, BinaryOperator.GreaterThanOrEqual,
                mapper.Rules.Reference(constraints, UEFieldRule.IntegerExclusiveMax, Number(decimal.Ceiling(upper)))), "exclusive_maximum");
    }

    /// <summary>Builds independent numeric and length comparisons shared by requests and responses.</summary>
    /// <param name="primitive">The primitive schema of the current value.</param>
    /// <param name="value">The typed expression to validate.</param>
    /// <param name="constraints">Field-level limits overriding the underlying schema limits.</param>
    /// <param name="dom">The original JSON value for precise decimal checks, or null for a native argument.</param>
    /// <returns>Failure predicates paired with stable diagnostic suffixes.</returns>
    /// <exception cref="NotSupportedException">The pattern cannot be embedded or the numeric divisor is not positive.</exception>
    private IEnumerable<(ExpressionNode Test, string Reason)> Rules(
        IrPrimitiveType primitive, ExpressionNode value, IrPropertyConstraints? constraints, ExpressionNode? dom = null)
    {
        constraints ??= primitive.Constraints;
        if (constraints?.MultipleOf is { } divisor &&
            primitive.PrimitiveKind is IrPrimitiveKind.Integer or IrPrimitiveKind.Long or IrPrimitiveKind.Number)
        {
            if (divisor <= 0)
                throw new NotSupportedException("OpenAPI multipleOf must be positive.");
            var multiple = new CallExpressionNode(Member(Id("FValIOJsonSerializer"), "IsMultipleOf", scope: true),
                [dom ?? value, mapper.Rules.Reference(constraints, UEFieldRule.MultipleOf, Text(divisor.ToString(CultureInfo.InvariantCulture)))]);
            yield return (Not(multiple), "multiple_of");
        }
        if (primitive.PrimitiveKind is IrPrimitiveKind.Integer or IrPrimitiveKind.Long)
        {
            foreach (var check in IntegerRules(primitive, value, constraints))
                yield return check;
            yield break;
        }
        if (primitive.PrimitiveKind == IrPrimitiveKind.Number)
            yield return (Not(new CallExpressionNode(Member(Id("FMath"), "IsFinite", scope: true), [value])), "non_finite");
        var format = primitive.PrimitiveKind switch
        {
            IrPrimitiveKind.Date => "date",
            IrPrimitiveKind.DateTime => "date-time",
            IrPrimitiveKind.Time => "time",
            IrPrimitiveKind.ByteArray when dom is not null => "byte",
            IrPrimitiveKind.String when UETypeMapper.IsByteString(primitive) => "byte",
            IrPrimitiveKind.String => primitive.Format?.Trim().ToLowerInvariant(),
            _ => null
        };
        if (format == "byte")
            yield return (Not(new CallExpressionNode(Member(Id("FValIOJsonSerializer"), "IsBase64", scope: true), [value])),
                "invalid_base64");
        if (format is "date" or "date-time" or "time" or "timespan" or "duration" or "time-span")
            yield return (Not(new CallExpressionNode(Member(Id("FValIOTemporal"), "IsValid", scope: true), [value, Text(format)])),
                "invalid_" + format.Replace('-', '_'));
        if (constraints is null)
            yield break;
        if (primitive.PrimitiveKind == IrPrimitiveKind.Number)
        {
            if (constraints.Min is { } min)
                yield return (new BinaryExpressionNode(value, BinaryOperator.LessThan,
                    mapper.Rules.Reference(constraints, UEFieldRule.Min, Number(min))), "minimum");
            if (constraints.Max is { } max)
                yield return (new BinaryExpressionNode(value, BinaryOperator.GreaterThan,
                    mapper.Rules.Reference(constraints, UEFieldRule.Max, Number(max))), "maximum");
            if (constraints.ExclusiveMin is { } lower)
                yield return (new BinaryExpressionNode(value, BinaryOperator.LessThanOrEqual,
                    mapper.Rules.Reference(constraints, UEFieldRule.ExclusiveMin, Number(lower))), "exclusive_minimum");
            if (constraints.ExclusiveMax is { } upper)
                yield return (new BinaryExpressionNode(value, BinaryOperator.GreaterThanOrEqual,
                    mapper.Rules.Reference(constraints, UEFieldRule.ExclusiveMax, Number(upper))), "exclusive_maximum");
        }
        if (format == "byte" || primitive.PrimitiveKind is IrPrimitiveKind.String or IrPrimitiveKind.Uuid or IrPrimitiveKind.Date
            or IrPrimitiveKind.Time or IrPrimitiveKind.DateTime)
        {
            if (dom is null && primitive.PrimitiveKind == IrPrimitiveKind.Uuid)
                value = Invoke(value, "ToString", Member(Id("EGuidFormats"), "DigitsWithHyphens", scope: true));
            var length = new CallExpressionNode(Member(Id("FValIOJsonSerializer"), "CountCodePoints", scope: true), [value]);
            if (constraints.MinLength is { } min)
                yield return (new BinaryExpressionNode(length, BinaryOperator.LessThan,
                    mapper.Rules.Reference(constraints, UEFieldRule.MinLength, Number(min))), "min_length");
            else if (constraints.MaxLength is not null)
                yield return (new BinaryExpressionNode(length, BinaryOperator.LessThan, Number(0)), "invalid_unicode");
            if (constraints.MaxLength is { } max)
                yield return (new BinaryExpressionNode(length, BinaryOperator.GreaterThan,
                    mapper.Rules.Reference(constraints, UEFieldRule.MaxLength, Number(max))), "max_length");
            if (constraints.Pattern is { Length: > 0 } pattern)
            {
                if (pattern.Any(character => char.IsControl(character) && character is not ('\r' or '\n' or '\t')))
                    throw new NotSupportedException("Unreal requires escaped control characters in OpenAPI patterns.");
                UsesPattern = true;
                yield return (new BinaryExpressionNode(Not(Id("UE_ENABLE_ICU")), BinaryOperator.LogicalOr,
                    Not(new CallExpressionNode(Member(Id("FInternationalization"), "IsAvailable", scope: true)))),
                    "pattern_unavailable");
                var compiled = new CallExpressionNode(Id("FRegexPattern"),
                    [mapper.Rules.Reference(constraints, UEFieldRule.Pattern, Text(pattern))]);
                var matcher = new CallExpressionNode(Id("FRegexMatcher"), [compiled, value]);
                yield return (Not(Invoke(matcher, "FindNext")), "pattern");
            }
        }
    }

    /// <summary>Preserves the raw response and transport error while identifying the exact failed check.</summary>
    /// <param name="test">The failure predicate.</param>
    /// <param name="diagnostic">The fixed schema path and rule.</param>
    /// <returns>A branch returning the operation result immediately.</returns>
    private static IfStatementNode FailedRead(ExpressionNode test, string diagnostic) => new(test, ReadFailure(diagnostic));

    /// <summary>Marks an unsuccessful typed decode on the response copy and returns the partially initialized result.</summary>
    /// <param name="diagnostic">The fixed schema path and rule.</param>
    /// <returns>The terminal read failure block, with no supplied response data in the diagnostic.</returns>
    internal static BlockNode ReadFailure(string diagnostic) => Reject(Text(diagnostic));

    /// <summary>Returns a typed failure while preserving HTTP and schema errors independently.</summary>
    /// <param name="diagnostic">The generated path and rule. No request or response values are included.</param>
    /// <returns>A single return statement using the plugin's common result adapter.</returns>
    private static BlockNode Reject(ExpressionNode diagnostic) =>
        new([new ReturnStatementNode(new CallExpressionNode(Member(Id("ValIO"), "RejectResponse", scope: true),
            [Id("Out"), diagnostic]))]);

    /// <summary>Builds an identifier expression without embedding C++ syntax.</summary>
    /// <param name="name">The identifier spelling.</param>
    /// <returns>The identifier expression.</returns>
    private static IdentifierExpressionNode Id(string name) => new(new IdentifierNode(name));

    /// <summary>Selects a field or method through a value, shared pointer or class scope.</summary>
    /// <param name="owner">The receiver or class.</param>
    /// <param name="name">The member identifier.</param>
    /// <param name="arrow">Whether to dereference a pointer.</param>
    /// <param name="scope">Whether to select a static member.</param>
    /// <returns>The member reference.</returns>
    private static MemberAccessExpressionNode Member(ExpressionNode owner, string name, bool arrow = false, bool scope = false) =>
        new(owner, new IdentifierNode(name), useArrowOperator: arrow, useScopeOperator: scope);

    /// <summary>Invokes a member on a value.</summary>
    /// <param name="owner">The receiver expression.</param>
    /// <param name="name">The member identifier.</param>
    /// <param name="args">The arguments in source order.</param>
    /// <returns>The invocation.</returns>
    private static CallExpressionNode Invoke(ExpressionNode owner, string name, params ExpressionNode[] args) =>
        new(Member(owner, name), args);

    /// <summary>Assigns a value only after validation has completed.</summary>
    /// <param name="target">The writable destination.</param>
    /// <param name="value">The replacement value.</param>
    /// <returns>The assignment statement.</returns>
    private static ExpressionStatementNode Assign(ExpressionNode target, ExpressionNode value) =>
        new ExpressionStatementNode(new BinaryExpressionNode(target, BinaryOperator.Assign, value, isAssignment: true));

    /// <summary>Negates an individual success predicate.</summary>
    /// <param name="value">The predicate.</param>
    /// <returns>Its logical negation.</returns>
    private static UnaryExpressionNode Not(ExpressionNode value) => new(UnaryOperator.LogicalNot, value);

    /// <summary>Wraps a wire name or diagnostic in the Unreal platform text macro.</summary>
    /// <param name="value">The unescaped constant.</param>
    /// <returns>The macro invocation containing a string literal.</returns>
    private static CallExpressionNode Text(string value) => new(Id("TEXT"), [new LiteralExpressionNode(value, LiteralKind.String)]);

    /// <summary>Formats a schema bound independently of the current generation culture.</summary>
    /// <param name="value">The numeric bound.</param>
    /// <returns>The C++ decimal literal.</returns>
    private static ExpressionNode Number(decimal value)
    {
        if (value == long.MinValue)
            return Id("MIN_int64");
        var literal = value.ToString(CultureInfo.InvariantCulture);
        if (value > long.MaxValue && value <= ulong.MaxValue && decimal.Truncate(value) == value)
            literal = value.ToString("0", CultureInfo.InvariantCulture) + "ULL";
        else if ((value < long.MinValue || value > ulong.MaxValue) && decimal.Truncate(value) == value)
            literal = value.ToString("0", CultureInfo.InvariantCulture) + ".0";
        return new LiteralExpressionNode(literal, LiteralKind.Number);
    }
}
