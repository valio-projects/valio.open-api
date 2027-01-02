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

/// <summary>Plans shared response headers independently of the payload selected by the HTTP status.</summary>
internal sealed partial class UEValidationAstBuilder
{
    /// <summary>A unique header contract and the response declarations to which it applies.</summary>
    /// <param name="Header">The original wire metadata.</param>
    /// <param name="Codes">Exact statuses, ranges or the default selector sharing this declaration.</param>
    private sealed record HeaderRule(IrResponseHeader Header, HashSet<string> Codes);

    /// <summary>Reads each distinct header contract once, while retaining per-response failure order.</summary>
    /// <param name="responses">All declared status mappings, including bodyless responses and HEAD.</param>
    /// <param name="head">Whether this operation returns metadata only, without selecting a representation.</param>
    /// <returns>The checks for completed HTTP exchanges. Undeclared statuses do not acquire header requirements.</returns>
    public BlockNode ReadHeaders(IReadOnlyList<IrResponse> responses, bool head)
    {
        // Merge identical reads without changing the first failing header within any response.
        // Prefer a head that is not waiting behind another check elsewhere. In a cycle only
        // advance matching heads, so conflicting declaration orders remain independent.
        var pending = responses.Select(r => (r.StatusCode, Items: new Queue<IrResponseHeader>(
            r.Headers.Where(h => h.IsRequired || h.Type is not null)))).Where(r => r.Items.Count > 0).ToList();
        var ordered = new List<HeaderRule>();
        while (pending.Count != 0)
        {
            var next = pending.Select(row => row.Items.Peek()).FirstOrDefault(candidate =>
                !pending.Any(row => row.Items.Skip(1).Any(h => UEContractRules.SameHeader(h, candidate))))
                ?? pending[0].Items.Peek();
            var codes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in pending)
            {
                if (!UEContractRules.SameHeader(row.Items.Peek(), next)) continue;
                codes.Add(row.StatusCode);
                row.Items.Dequeue();
            }
            pending.RemoveAll(row => row.Items.Count == 0);
            ordered.Add(new HeaderRule(next, codes));
        }

        var statements = new List<StatementNode>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < ordered.Count;)
        {
            var codes = ordered[index].Codes;
            var checks = new List<StatementNode>();
            do
            {
                checks.AddRange(ReadHeader(ordered[index++].Header, names));
            } while (index < ordered.Count && ordered[index].Codes.SetEquals(codes));

            if (HeaderCondition(responses, codes) is { } guard)
                statements.Add(new IfStatementNode(guard, new BlockNode(checks)));
            else
                statements.AddRange(checks);
        }
        // Single representations never enter the multi-media dispatcher. A received type
        // must still agree with the schema, especially when a file could hide a JSON error.
        if (!head)
        {
            var single = responses.Where(r => !UEResponseStatus.IsBodyless(r.StatusCode)
                && r.Type is not null && r.MediaTypes.Count < 2 && r.ContentTypes.Count < 2)
                .GroupBy(UETypeMapper.PrimaryMediaType, StringComparer.Ordinal);
            foreach (var group in single)
            {
                if (string.IsNullOrWhiteSpace(group.Key)) continue;
                var codes = group.Select(r => r.StatusCode).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var matches = Invoke(Id("Response"), "MatchesContentType", Text(group.Key), Boolean(true));
                var check = FailedRead(Not(matches), "response.header.Content-Type.unsupported_media_type");
                var guard = HeaderCondition(responses, codes);
                if (codes.Any(UEResponseStatus.RequiresBodyStatusCheck))
                    guard = guard is null ? ResponseStatusAllowsBody()
                        : new BinaryExpressionNode(guard, BinaryOperator.LogicalAnd, ResponseStatusAllowsBody());
                statements.Add(guard is null ? check : new IfStatementNode(guard, new BlockNode([check])));
            }
        }
        return new BlockNode(statements);
    }

    /// <summary>Selects only matching responses, applying exact overrides before class ranges and the default.</summary>
    /// <param name="responses">Every declaration, including those without this header.</param>
    /// <param name="codes">The declarations requiring this set of checks.</param>
    /// <returns>A status predicate, or null when all possible statuses are covered.</returns>
    private static ExpressionNode? HeaderCondition(IReadOnlyList<IrResponse> responses, HashSet<string> codes)
    {
        var status = Member(Id("Response"), "StatusCode");
        var fallback = codes.Contains("default");
        var ranges = responses.Select(r => r.StatusCode).Where(code => code.EndsWith("XX", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToDictionary(code => code[..1], codes.Contains);
        if (!fallback && ranges.Count == 0 && codes.Count >= 4
            && codes.All(code => int.TryParse(code, NumberStyles.None, CultureInfo.InvariantCulture, out _)))
        {
            var values = codes.Order(StringComparer.Ordinal)
                .Select(code => (ExpressionNode)Number(int.Parse(code, CultureInfo.InvariantCulture))).ToArray();
            return Invoke(Id("Response"), "HasAnyStatus", new CppListInitializationNode(values));
        }
        var compare = fallback ? BinaryOperator.NotEqual : BinaryOperator.Equal;
        var combine = fallback ? BinaryOperator.LogicalAnd : BinaryOperator.LogicalOr;
        ExpressionNode? selected = null;
        ExpressionNode? overrides = null;
        foreach (var (prefix, enabled) in ranges)
        {
            if (enabled == fallback) continue;
            var family = new BinaryExpressionNode(status, BinaryOperator.Divide, Number(100));
            var part = new BinaryExpressionNode(family, compare, Number(int.Parse(prefix, CultureInfo.InvariantCulture)));
            selected = selected is null ? part : new BinaryExpressionNode(selected, combine, part);
        }
        foreach (var response in responses)
        {
            if (!int.TryParse(response.StatusCode, out var number)) continue;
            var inherited = ranges.GetValueOrDefault(response.StatusCode[..1], fallback);
            if (codes.Contains(response.StatusCode) == inherited) continue;
            if (inherited == fallback)
            {
                var part = new BinaryExpressionNode(status, compare, Number(number));
                selected = selected is null ? part : new BinaryExpressionNode(selected, combine, part);
            }
            else
            {
                var except = new BinaryExpressionNode(status, BinaryOperator.Equal, Number(number));
                overrides = overrides is null ? except : new BinaryExpressionNode(overrides, BinaryOperator.LogicalOr, except);
            }
        }
        return overrides is null ? selected : new ConditionalExpressionNode(overrides, Boolean(fallback), selected!);
    }

    /// <summary>Uses the native scalar reader for text. Compound headers retain their declared wire codec.</summary>
    /// <param name="header">The wire contract.</param>
    /// <param name="names">Identifiers already used by this operation's header checks.</param>
    /// <returns>One set of guarded reads, without reparsing the same header on each status.</returns>
    private IEnumerable<StatementNode> ReadHeader(IrResponseHeader header, HashSet<string> names)
    {
        var path = "response.header." + header.Name;
        var stem = "Header" + UEContractRules.Identifier(header.Name);
        var name = stem;
        for (var index = 2; !names.Add(name); index++) name = stem + "_" + index.ToString(CultureInfo.InvariantCulture);
        var schema = header.Type is null ? null : mapper.ResolveType(header.Type);
        if (mapper.Rules.HeaderReader(header) is { } reader)
        {
            UsesSharedDecoders = true;
            var diagnostic = Id("Diagnostic" + name);
            var valid = Id("bRead" + name);
            yield return new VariableDeclarationStatementNode(diagnostic.Identifier, new SimpleTypeNode(new("FString")));
            yield return new VariableDeclarationStatementNode(valid.Identifier,
                new CppQualifiedTypeNode(new SimpleTypeNode(new("bool"), isPrimitive: true), isConst: true),
                new CallExpressionNode(Id(reader), [Id("Response"), diagnostic]));
            yield return new IfStatementNode(Not(valid), Reject(diagnostic));
            yield break;
        }
        if (UEContractRules.TextHeader(header, schema) is { } scalar)
        {
            foreach (var statement in ScalarHeader(header, name, scalar, schema!.Constraints, shared: false))
                yield return statement;
            yield break;
        }

        var values = Id("Values" + name);
        yield return new VariableDeclarationStatementNode(values.Identifier,
            new GenericTypeNode(new("TArray"), [new SimpleTypeNode(new("FString"))]),
            Invoke(Id("Response"), "GetHeaderValues", Text(header.Name)));
        var missing = Invoke(values, "IsEmpty");
        var validation = schema is null ? null : new BlockNode(HeaderChecks(header, schema, values, path).ToArray());
        if (header.IsRequired)
            yield return new IfStatementNode(missing, ReadFailure(path + ".missing"), validation);
        else if (validation is not null)
            yield return new IfStatementNode(Not(missing), validation);
    }

    /// <summary>Builds one module-private scalar check with no operation-specific result dependency.</summary>
    /// <param name="name">A native function name unique within this generated module.</param>
    /// <param name="header">The canonical shared header contract.</param>
    /// <returns>A validator that preserves the first failing path in the supplied diagnostic.</returns>
    internal CppFreeFunctionNode BuildHeaderReader(string name, IrResponseHeader header)
    {
        var schema = mapper.ResolveType(header.Type!);
        var scalar = UEContractRules.TextHeader(header, schema)!;
        var body = ScalarHeader(header, "Header" + UEContractRules.Identifier(header.Name), scalar,
            schema.Constraints, shared: true);
        return new CppFreeFunctionNode(new IdentifierNode(name), new SimpleTypeNode(new("bool"), isPrimitive: true),
            [new CppParameterNode(new("Response"), new SimpleTypeNode(new("FValIOResponse")), isConst: true, isReference: true),
             new CppParameterNode(new("Diagnostic"), new SimpleTypeNode(new("FString")), isReference: true)],
            UEConditionLocals.Rewrite(new BlockNode([.. body, new ReturnStatementNode(Boolean(true))])));
    }

    /// <summary>Emits one strict scalar read, either inline or inside a module-private validator.</summary>
    /// <param name="header">The header name and presence constraint.</param>
    /// <param name="name">The unique stem for local debugger symbols.</param>
    /// <param name="scalar">The primitive representation of the header.</param>
    /// <param name="limits">Effective constraints on the declared header before unwrapping.</param>
    /// <param name="shared">Whether failure returns false with a diagnostic instead of a typed result.</param>
    /// <returns>The scalar read and ordered checks, only inspecting a value when present.</returns>
    private IEnumerable<StatementNode> ScalarHeader(IrResponseHeader header, string name, IrPrimitiveType scalar,
        IrPropertyConstraints? limits, bool shared)
    {
        var field = Id("Wire" + name);
        var outcome = Id("bRead" + name);
        var error = shared ? Id("Diagnostic") : Id("Diagnostic" + name);
        var read = Invoke(Id("Response"), "TryReadSingleHeader", Text(header.Name), Boolean(header.IsRequired), field, error);
        if (!shared)
            yield return new VariableDeclarationStatementNode(error.Identifier, new SimpleTypeNode(new("FString")));
        yield return new VariableDeclarationStatementNode(field.Identifier,
            new GenericTypeNode(new("TOptional"), [new SimpleTypeNode(new("FString"))]));
        yield return new VariableDeclarationStatementNode(outcome.Identifier,
            new CppQualifiedTypeNode(new SimpleTypeNode(new("bool"), isPrimitive: true), isConst: true), read);
        yield return new IfStatementNode(Not(outcome), shared
            ? new BlockNode([new ReturnStatementNode(Boolean(false))]) : Reject(error));

        var text = Invoke(field, "GetValue");
        var checks = new List<StatementNode>();
        if (scalar.PrimitiveKind == IrPrimitiveKind.Uuid)
        {
            var guid = Id("Parsed" + name);
            checks.Add(new VariableDeclarationStatementNode(guid.Identifier, mapper.MapType(scalar)));
            var parsed = new CallExpressionNode(Member(Id("FGuid"), "ParseExact", scope: true),
                [text, Member(Id("EGuidFormats"), "DigitsWithHyphens", scope: true), guid]);
            Check(Not(parsed), "invalid_guid");
        }
        foreach (var (test, reason) in Rules(scalar, text, limits ?? scalar.Constraints, field))
            Check(test, reason);
        if (checks.Count > 0) yield return new IfStatementNode(Invoke(field, "IsSet"), new BlockNode(checks));

        void Check(ExpressionNode failure, string reason)
        {
            var diagnostic = $"response.header.{header.Name}.{reason}";
            checks.Add(shared
                ? new IfStatementNode(failure, new BlockNode([Assign(error, Text(diagnostic)), new ReturnStatementNode(Boolean(false))]))
                : FailedRead(failure, diagnostic));
        }
    }

    /// <summary>Reads simple-style header values, splitting only declared arrays and preserving exact numeric tokens.</summary>
    /// <param name="header">The wire encoding declared on this response header.</param>
    /// <param name="schema">The resolved header schema.</param>
    /// <param name="values">All raw occurrences in transport order.</param>
    /// <param name="path">The static diagnostic path.</param>
    /// <returns>The wire conversion followed by the same checks as a JSON body.</returns>
    private IEnumerable<StatementNode> HeaderChecks(IrResponseHeader header, IrType schema,
        IdentifierExpressionNode values, string path)
    {
        var type = UETypeMapper.ValueType(schema);
        var array = type as IrArrayType;
        var kind = HeaderKind(array?.ElementType ?? schema);
        var field = Id("HeaderValue");
        var pointer = new GenericTypeNode(new("TSharedPtr"), [new SimpleTypeNode(new("FJsonValue"))]);
        var media = header.ContentType?.Split(';', 2)[0].Trim();
        var single = FailedRead(new BinaryExpressionNode(Invoke(values, "Num"), BinaryOperator.NotEqual, Number(1)),
            path + ".repeated");
        var first = new IndexAccessExpressionNode(values, Number(0));
        if (!string.IsNullOrEmpty(media) && UETypeMapper.IsJsonMedia(media))
        {
            yield return single;
            var parsed = Id("ParsedHeader");
            yield return new VariableDeclarationStatementNode(parsed.Identifier, new SimpleTypeNode(new("FValIOJsonValue")));
            var parse = new CallExpressionNode(Member(Id("FValIOJsonValue"), "TryParse", scope: true), [first, parsed]);
            yield return FailedRead(Not(parse), path + ".invalid_json");
            yield return new VariableDeclarationStatementNode(field.Identifier, pointer, Invoke(parsed, "GetValue"));
            yield return FailedRead(Not(Invoke(field, "IsValid")), path + ".invalid_json");
        }
        else if (media is null && header.Style == IrParameterStyle.Simple &&
            (type is IrDictionaryType || type is IrModelReference model && mapper.DocumentContext.ModelsByName.ContainsKey(model.ModelName)))
        {
            foreach (var check in HeaderObject(type, values, field, pointer, header.Explode, path))
                yield return check;
        }
        else if (kind is null || header.Style != IrParameterStyle.Simple ||
            media != null && (!media.Equals("text/plain", StringComparison.OrdinalIgnoreCase) || array != null))
        {
            foreach (var statement in ReadFailure(path + ".unsupported_type").Statements)
                yield return statement;
            yield break;
        }
        else if (array is null)
        {
            yield return single;
            foreach (var check in HeaderToken(kind, first, field, pointer, path))
                yield return check;
        }
        else
        {
            var items = Id("HeaderItems");
            var parts = Id("HeaderParts");
            var item = Id("HeaderItem");
            yield return new VariableDeclarationStatementNode(items.Identifier, new GenericTypeNode(new("TArray"), [pointer]));
            yield return new ForEachStatementNode(new("Line"), values, new BlockNode([
                new VariableDeclarationStatementNode(parts.Identifier, new GenericTypeNode(new("TArray"), [new SimpleTypeNode(new("FString"))])),
                new ExpressionStatementNode(Invoke(Id("Line"), "ParseIntoArray", parts, Text(","), Boolean(false))),
                new ForEachStatementNode(new("Part"), parts, new BlockNode([
                    .. HeaderToken(kind, Invoke(Id("Part"), "TrimStartAndEnd"), item, pointer, path + "[]"),
                    new ExpressionStatementNode(Invoke(items, "Add", item))
                ]))
            ]));
            yield return new VariableDeclarationStatementNode(field.Identifier, pointer, new CallExpressionNode(Id("MakeShared"),
                [new CallExpressionNode(Id("MoveTemp"), [items])], genericTypeArgument: new SimpleTypeNode(new("FJsonValueArray"))));
        }
        foreach (var check in ValueChecks(schema, schema.Constraints, field, path, []))
            yield return check;
    }

    /// <summary>Parses alternating key/value tokens or exploded assignments, rejecting incomplete pairs and duplicate keys.</summary>
    /// <param name="type">The declared flat object model or map.</param>
    /// <param name="values">All occurrences in transport order.</param>
    /// <param name="field">The output DOM pointer.</param>
    /// <param name="pointer">The common JSON pointer type.</param>
    /// <param name="explode">Whether each token is a key=value assignment.</param>
    /// <param name="path">The static diagnostic path.</param>
    /// <returns>Object construction statements preceding normal schema validation.</returns>
    private IEnumerable<StatementNode> HeaderObject(IrType type, IdentifierExpressionNode values, IdentifierExpressionNode field,
        TypeNode pointer, bool explode, string path)
    {
        var obj = Id("HeaderObject");
        var parts = Id("HeaderParts");
        var key = Id("HeaderKey");
        var text = Id("HeaderText");
        var pending = Id("ExpectHeaderValue");
        var raw = Invoke(Id("Part"), "TrimStartAndEnd");
        var strings = new SimpleTypeNode(new("FString"));
        var json = new SimpleTypeNode(new("FJsonObject"));
        yield return new VariableDeclarationStatementNode(obj.Identifier, new GenericTypeNode(new("TSharedPtr"), [json]),
            new CallExpressionNode(Id("MakeShared"), [], genericTypeArgument: json));
        var line = new List<StatementNode>
        {
            new VariableDeclarationStatementNode(parts.Identifier, new GenericTypeNode(new("TArray"), [strings])),
            new ExpressionStatementNode(Invoke(Id("Line"), "ParseIntoArray", parts, Text(","), Boolean(false))),
            FailedRead(Invoke(parts, "IsEmpty"), path + ".malformed_object"),
            new VariableDeclarationStatementNode(key.Identifier, strings)
        };
        var pair = new List<StatementNode>();
        if (explode)
        {
            pair.Add(new VariableDeclarationStatementNode(text.Identifier, strings));
            pair.Add(FailedRead(Not(Invoke(raw, "Split", Text("="), new UnaryExpressionNode(UnaryOperator.AddressOf, key),
                new UnaryExpressionNode(UnaryOperator.AddressOf, text))), path + ".malformed_object"));
            pair.Add(new ExpressionStatementNode(Invoke(key, "TrimStartAndEndInline")));
            pair.Add(new ExpressionStatementNode(Invoke(text, "TrimStartAndEndInline")));
        }
        else
        {
            line.Add(new VariableDeclarationStatementNode(pending.Identifier, new SimpleTypeNode(new("bool")), Boolean(false)));
            pair.Add(new VariableDeclarationStatementNode(text.Identifier, strings, raw));
            pair.Add(Assign(pending, Boolean(false)));
        }
        pair.Add(FailedRead(Invoke(key, "IsEmpty"), path + ".empty_key"));
        pair.Add(FailedRead(new CallExpressionNode(Member(obj, "HasField", arrow: true), [key]), path + ".duplicate_key"));
        pair.AddRange(HeaderMembers(type, obj, key, text, pointer, path).Statements);
        var iteration = explode ? new BlockNode(pair) : new BlockNode([
            new IfStatementNode(pending, new BlockNode(pair), new BlockNode([Assign(key, raw), Assign(pending, Boolean(true))]))
        ]);
        line.Add(new ForEachStatementNode(new("Part"), parts, iteration));
        if (!explode)
            line.Add(FailedRead(pending, path + ".malformed_object"));
        yield return new ForEachStatementNode(new("Line"), values, new BlockNode(line));
        yield return new VariableDeclarationStatementNode(field.Identifier, pointer,
            new CallExpressionNode(Id("MakeShared"), [obj], genericTypeArgument: new SimpleTypeNode(new("FJsonValueObject"))));
    }

    /// <summary>Resolves each header member's scalar representation by exact wire key, independently of field order.</summary>
    /// <param name="type">The flat model or map containing this member.</param>
    /// <param name="obj">The partially built JSON object.</param>
    /// <param name="key">The case-sensitive wire key.</param>
    /// <param name="text">The unquoted value token.</param>
    /// <param name="pointer">The common JSON pointer type.</param>
    /// <param name="path">The static diagnostic path.</param>
    /// <returns>A value conversion for a map or the member selection chain for an object.</returns>
    private BlockNode HeaderMembers(IrType type, IdentifierExpressionNode obj, IdentifierExpressionNode key,
        IdentifierExpressionNode text, TypeNode pointer, string path)
    {
        var branches = ReadFailure(path + ".unexpected_key");
        var members = type is IrDictionaryType map
            ? new[] { (Name: (string?)null, Type: map.ValueType) }
            : mapper.ResolveProperties(IrInheritancePlan.FlattenProperties(
                mapper.DocumentContext.ModelsByName[((IrModelReference)type).ModelName], mapper.DocumentContext.ModelsByName))
                .Select(property => (Name: (string?)property.OriginalName, property.Type)).Reverse().ToArray();
        foreach (var (name, member) in members)
        {
            var memberPath = path + (name is null ? "{}" : "." + name);
            var item = Id("HeaderMember");
            var body = HeaderKind(member) is { } kind ? new BlockNode([
                .. HeaderToken(kind, text, item, pointer, memberPath),
                new ExpressionStatementNode(new CallExpressionNode(Member(obj, "SetField", arrow: true), [key, item]))
            ]) : ReadFailure(memberPath + ".unsupported_type");
            if (name is null)
                return body;
            branches = new BlockNode([new IfStatementNode(TextMatch(key, [name]), body, branches)]);
        }
        return branches;
    }

    /// <summary>Determines the unique scalar representation for a simple-style HTTP header.</summary>
    /// <param name="schema">The header or array item type.</param>
    /// <returns>The JSON token class suffix or null for ambiguous or unsupported forms.</returns>
    private string? HeaderKind(IrType schema)
    {
        var type = UETypeMapper.ValueType(schema);
        if (type is UEVariantType variant)
            return HeaderKind(variant.Alternatives);
        var alternatives = (type as IrUnionType)?.Types ?? (type as IrIntersectionType)?.Types;
        if (alternatives != null)
        {
            var kinds = alternatives.Select(HeaderKind).Distinct().ToArray();
            return kinds.Length == 1 ? kinds[0] : null;
        }
        return type switch
        {
            IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Integer or IrPrimitiveKind.Long or IrPrimitiveKind.Number } => "NumberString",
            IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Boolean } => "Boolean",
            IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Null or IrPrimitiveKind.Void } => null,
            IrPrimitiveType => "String",
            UEEnumType { Declaration.BaseType: IrEnumBaseType.Integer } => "NumberString",
            UEEnumType => "String",
            IrModelReference reference when mapper.IsEnumReference(reference.ModelName) => "String",
            _ => null
        };
    }
}
