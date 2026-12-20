using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.Ast.Nodes.Statements;
using ValIO.Core.Ast.Nodes.Types;
using ValIO.Core.Interfaces;
using ValIO.Core.IR;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Core.IR.Utilities;
using ValIO.Generators.GDScript.Ast.Nodes;
using static ValIO.Generators.GDScript.Ast.Nodes.Gd;

namespace ValIO.Generators.GDScript.Ast.Builders;

/// <summary>Builds typed views over a single JSON value, with independent branch readers and a shared writer.</summary>
/// <param name="naming">The identifier policy used for public branch accessors.</param>
/// <param name="document">The indexed declarations, including lifted inline compositions.</param>
/// <param name="models">The owner of file-relative script imports and recursive reference resolution.</param>
internal sealed class GDScriptCompositionAstBuilder(
    INamingConverter naming, IrDocumentContext document, GDScriptModelAstBuilder models)
{
    /// <summary>Emits one typed property per alternative, preserving duplicate branches for exclusive matching.</summary>
    /// <param name="model">The script identity and source documentation.</param>
    /// <param name="composition">The matching rule of this declaration.</param>
    /// <returns>The script for a union or an intersection that cannot be flattened into one object.</returns>
    /// <exception cref="InvalidOperationException">A common property has an unsupported or recursive default.</exception>
    public GDScriptFileNode BuildFile(IrModel model, IrComposition composition)
    {
        var imports = new Dictionary<string, GDScriptConstantNode>(StringComparer.Ordinal);
        Func<IrModel, ExpressionNode> resolve = reference => models.ResolveScript(model, reference, imports);
        var json = new GDScriptJsonAstBuilder(document, resolve);
        var fields = new List<DeclarationNode>
        {
            new PropertyDeclarationNode(new("_matches"), new DictionaryTypeNode(TypeOf("String"), TypeOf("bool")),
                defaultValue: new GDScriptDictionaryExpressionNode()),
            new PropertyDeclarationNode(new("_original"), TypeOf("Dictionary"), defaultValue: new GDScriptDictionaryExpressionNode(),
                documentation: new CommentNode("Retains extension keys and discriminator tags outside the typed views."))
        };
        var methods = new List<DeclarationNode>();
        var decode = new List<StatementNode>
        {
            new VariableDeclarationStatementNode(new("model"), TypeOf("RefCounted"), Call("new")),
            new VariableDeclarationStatementNode(new("_rejected"), TypeOf("Validation"), Invoke(Id("validation"), "fork"))
        };
        var encode = new List<StatementNode>();
        CheckCount(encode, composition, Id("_matches"), includeRejected: false);
        encode.Add(new VariableDeclarationStatementNode(new("result"), TypeOf("Variant"), Invoke(Id("_original"), "duplicate", Bool(true))));
        if (model.Properties.Count > 0 || composition.DiscriminatorPropertyName is not null)
            decode.Add(Reject(Not(Is(Id("data"), "Dictionary")), Id("path"), "TYPE_MISMATCH", "Dictionary"));
        if (composition.DiscriminatorPropertyName is { } property)
            CheckDiscriminator(decode, composition, property);
        if (model.Properties.Count > 0)
            models.AddProperties(model, imports, fields, encode, decode);
        var names = fields.Select(field => field.Name.Name)
            .Where(name => name.StartsWith("as_", StringComparison.Ordinal) || name.StartsWith("has_", StringComparison.Ordinal))
            .Select(name => name[(name.IndexOf('_') + 1)..]).ToHashSet(StringComparer.Ordinal);
        foreach (var type in composition.Types)
        {
            var name = GDScriptNames.Unique(BranchName(type), names);
            var field = "as_" + name;
            fields.Add(new GDScriptPropertyNode(new(field), GDScriptIrTypeMapper.MapValueType(type, document, resolve),
                new BlockNode([
                    Assign(Id(field), Id("_incoming")),
                    Assign(Index(Id("_matches"), Str(name)), Bool(true))
                ]), new CommentNode($"Use has_{name}() to distinguish a match from an unset value.")));
            methods.Add(new MethodDeclarationNode(new("has_" + name), TypeOf("bool"), body: new BlockNode([
                new ReturnStatementNode(Invoke(Id("_matches"), "has", Str(name)))
            ]), documentation: new CommentNode($"Returns whether the {name} branch was matched or explicitly assigned.")));
            var tags = DiscriminatorTags(composition, type);
            methods.Add(BranchReader(composition, type, field, tags, json));
            decode.Add(Expr(Invoke(Id("model"), "_read_" + field, Id("data"), Id("_rejected"), Id("path"))));
            encode.Add(BranchWriter(composition, type, name, tags, json));
        }
        CheckCount(decode, composition, Member(Id("model"), "_matches"), includeRejected: true);
        decode.Add(new IfStatementNode(Is(Id("data"), "Dictionary"), new BlockNode([
            Assign(Member(Id("model"), "_original"), Invoke(Id("data"), "duplicate", Bool(true)))
        ])));
        decode.Add(new ReturnStatementNode(Id("model")));
        // A manually populated branch may violate a constraint or match a different alternative.
        encode.Add(new VariableDeclarationStatementNode(new("_verified"), TypeOf("RefCounted"),
            Call("from_dict", Id("result"), Id("validation"), Id("path"))));
        encode.Add(new IfStatementNode(new BinaryExpressionNode(Id("_verified"), BinaryOperator.Equal, Null()),
            new BlockNode([new ReturnStatementNode(Null())])));
        encode.Add(Reject(Not(Invoke(Member(Id("_verified"), "_matches"), "has_all", Invoke(Id("_matches"), "keys"))),
            Id("path"), "COMPOSITION_CONFLICT", Expected(composition)));
        encode.Add(new ReturnStatementNode(Id("result")));
        methods.Add(new MethodDeclarationNode(new("from_dict"), TypeOf("RefCounted"),
            [new(new("data"), TypeOf("Variant"))], new BlockNode(decode), isStatic: true,
            documentation: new CommentNode($"Reads {model.Name}, returning null when {composition.Kind} matching fails.")));
        methods.Add(new MethodDeclarationNode(new("to_dict"), TypeOf("Variant"), body: new BlockNode(encode),
            documentation: new CommentNode("Combines the matched views into their original JSON shape.")));
        methods.Add(MergeFields(composition));
        methods.Add(SameValue());
        return new GDScriptFileNode([.. imports.Values, .. fields, .. methods],
            documentation: new CommentNode(model.Description ?? $"{composition.Kind} alternatives for {model.Name}."));
    }

    /// <summary>Isolates one conversion so a failed nested field rejects only its own alternative.</summary>
    /// <param name="composition">The enclosing schema and its optional discriminator.</param>
    /// <param name="type">The expected shape of the branch.</param>
    /// <param name="field">The property set only after successful conversion.</param>
    /// <param name="tags">The explicit or implicit discriminator values selecting this branch.</param>
    /// <param name="json">The shared JSON reader with ordinary model and collection validation.</param>
    /// <returns>The private reader that leaves unmatched fields unset.</returns>
    private MethodDeclarationNode BranchReader(IrComposition composition, IrType type, string field, string[] tags,
        GDScriptJsonAstBuilder json)
    {
        var data = Id("data");
        var target = Member(Id("model"), field);
        var skip = new BlockNode([new ReturnStatementNode()]);
        var read = new List<StatementNode>();
        if (composition.DiscriminatorPropertyName is { } property)
        {
            var allowed = new GDScriptArrayExpressionNode(tags.Select(Str).ToArray());
            read.Add(new IfStatementNode(Not(Invoke(allowed, "has", Invoke(data, "get", Str(property)))), skip));
        }
        // A text branch must receive quoted numbers as text before the ordinary numeric coercion runs.
        if (PrimitiveKind(type) is IrPrimitiveKind.Integer or IrPrimitiveKind.Long or IrPrimitiveKind.Number &&
            composition.Types.Any(other => PrimitiveKind(other) == IrPrimitiveKind.String))
            read.Add(new IfStatementNode(Is(data, "String"), skip));

        // A failed probe must not invalidate another branch that accepts the same payload.
        var failed = new BlockNode([Expr(Invoke(Id("rejected"), "merge", Id("validation"))), new ReturnStatementNode()]);
        var conversion = json.ConvertValue(type, data, target, failed, 0, Id("path"));
        read.Add(new VariableDeclarationStatementNode(new("model"), TypeOf("RefCounted"), Id("self")));
        if (conversion is not null)
            read.Add(new VariableDeclarationStatementNode(new("validation"), TypeOf("Validation"), Invoke(Id("rejected"), "fork")));
        read.Add(conversion ?? Assign(target, data));
        return new MethodDeclarationNode(new("_read_" + field), TypeOf("void"), [
            new(new("data"), TypeOf("Variant")),
            new(new(conversion is null ? "_rejected" : "rejected"), TypeOf("Validation")),
            new(new(conversion is null ? "_path" : "path"), TypeOf("String"))
        ], new BlockNode(read));
    }

    /// <summary>Writes a selected branch without adding the generated property name to the JSON payload.</summary>
    /// <param name="composition">The optional discriminator key.</param>
    /// <param name="type">The declared type to serialize.</param>
    /// <param name="name">The unique stem of the branch accessors.</param>
    /// <param name="tags">The implicit or mapped tags allowed for this view.</param>
    /// <param name="json">The shared JSON writer for nested data.</param>
    /// <returns>A conditional merge for dictionaries or direct assignment for other JSON kinds.</returns>
    private static IfStatementNode BranchWriter(IrComposition composition, IrType type, string name, string[] tags,
        GDScriptJsonAstBuilder json)
    {
        var value = Id("_encoded");
        var result = Id("result");
        var merge = new List<StatementNode>
        {
            new IfStatementNode(Not(Call("_merge_fields", result, value, Id("_original"), Id("validation"), Id("path"))),
                new BlockNode([new ReturnStatementNode(Null())]))
        };
        if (composition.DiscriminatorPropertyName is { } property && tags.Length > 0)
        {
            var key = Str(property);
            merge.Add(new IfStatementNode(new BinaryExpressionNode(
                new UnaryExpressionNode(UnaryOperator.LogicalNot, Invoke(result, "has", key)), BinaryOperator.LogicalOr,
                Call("is_same", Invoke(result, "get", key), Str(""))),
                new BlockNode([Assign(Index(result, key), Str(tags[0]))])));
            var allowed = new GDScriptArrayExpressionNode(tags.Select(Str).ToArray());
            merge.Add(Reject(Not(Invoke(allowed, "has", Index(result, key))),
                Invoke(Id("Validation"), "field", Id("path"), key), "DISCRIMINATOR_INVALID", "String discriminator"));
        }
        return new IfStatementNode(Call("has_" + name), new BlockNode([
            new VariableDeclarationStatementNode(new("_encoded"), TypeOf("Variant")),
            json.Encode(type, Member(Id("self"), "as_" + name), value, Id("path")),
            new IfStatementNode(Not(Member(Id("validation"), "ok")), new BlockNode([new ReturnStatementNode(Null())])),
            new IfStatementNode(new BinaryExpressionNode(Is(result, "Dictionary"), BinaryOperator.LogicalAnd, Is(value, "Dictionary")),
                new BlockNode(merge), new BlockNode([Assign(result, value)]))
        ]));
    }

    /// <summary>Merges edits from overlapping object views and preserves undeclared nested dictionary keys.</summary>
    /// <remarks>A stale unmodified view cannot overwrite a change. Divergent edits to the same key reject serialization.</remarks>
    /// <param name="composition">The declared type labels safe to include in a conflict diagnostic.</param>
    /// <returns>The generated helper recursively comparing each field with the original wire value.</returns>
    private static MethodDeclarationNode MergeFields(IrComposition composition)
    {
        var key = Id("key");
        var output = Id("output");
        var current = Id("current");
        var value = Id("incoming_value");
        var before = Id("previous");
        var child = Id("child_path");
        var nested = new BinaryExpressionNode(Is(current, "Dictionary"), BinaryOperator.LogicalAnd, Is(value, "Dictionary"));
        var mergeNested = new BlockNode([
            new VariableDeclarationStatementNode(new("prior_fields"), TypeOf("Dictionary"),
                new ConditionalExpressionNode(Is(before, "Dictionary"), before, new GDScriptDictionaryExpressionNode())),
            new IfStatementNode(Not(Invoke(Id("validation"), "enter", child)), new BlockNode([new ReturnStatementNode(Bool(false))])),
            new VariableDeclarationStatementNode(new("merged"), TypeOf("bool"),
                Call("_merge_fields", current, value, Id("prior_fields"), Id("validation"), child)),
            Expr(Invoke(Id("validation"), "leave")),
            new IfStatementNode(Not(Id("merged")), new BlockNode([new ReturnStatementNode(Bool(false))]))
        ]);
        var canWrite = new BinaryExpressionNode(Not(Invoke(output, "has", key)),
            BinaryOperator.LogicalOr, Call("_same_value", current, before));
        var conflict = new BinaryExpressionNode(Not(Call("_same_value", value, before)),
            BinaryOperator.LogicalAnd, Not(Call("_same_value", value, current)));
        var assign = Assign(Index(output, key), new ConditionalExpressionNode(Is(value, "Dictionary"),
            Invoke(value, "duplicate", Bool(true)), value));
        var update = new IfStatementNode(canWrite, new BlockNode([assign]), new BlockNode([
            new IfStatementNode(conflict, new BlockNode([
                Report(child, "COMPOSITION_CONFLICT", Expected(composition)),
                new ReturnStatementNode(Bool(false))
            ]))
        ]));
        return new MethodDeclarationNode(new("_merge_fields"), TypeOf("bool"), [
            new(new("output"), TypeOf("Dictionary")), new(new("incoming"), TypeOf("Dictionary")),
            new(new("original"), TypeOf("Dictionary")), new(new("validation"), TypeOf("Validation")),
            new(new("path"), TypeOf("String"))
        ], new BlockNode([
            new ForEachStatementNode(new("key"), Id("incoming"), new BlockNode([
                new IfStatementNode(Not(Is(key, "String")), new BlockNode([
                    Report(Id("path"), "TYPE_MISMATCH", "String key"), new ReturnStatementNode(Bool(false))
                ])),
                new VariableDeclarationStatementNode(new("child_path"), TypeOf("String"), Invoke(Id("Validation"), "field", Id("path"), key)),
                new VariableDeclarationStatementNode(new("current"), TypeOf("Variant"), Invoke(output, "get", key)),
                new VariableDeclarationStatementNode(new("incoming_value"), TypeOf("Variant"), Index(Id("incoming"), key)),
                new VariableDeclarationStatementNode(new("previous"), TypeOf("Variant"), Invoke(Id("original"), "get", key)),
                new IfStatementNode(nested, mergeNested, new BlockNode([update]))
            ])),
            new ReturnStatementNode(Bool(true))
        ]), isStatic: true);
    }

    /// <summary>Compares compatible JSON values without invoking equality on unrelated Godot types.</summary>
    /// <returns>A helper that accepts the two possible in-memory representations of a JSON number.</returns>
    private static MethodDeclarationNode SameValue()
    {
        var left = Id("left");
        var right = Id("right");
        var compare = new BlockNode([new ReturnStatementNode(new BinaryExpressionNode(left, BinaryOperator.Equal, right))]);
        return new MethodDeclarationNode(new("_same_value"), TypeOf("bool"), [
            new(new("left"), TypeOf("Variant")), new(new("right"), TypeOf("Variant"))
        ], new BlockNode([
            new IfStatementNode(new BinaryExpressionNode(Call("typeof", left), BinaryOperator.Equal, Call("typeof", right)), compare),
            new IfStatementNode(new BinaryExpressionNode(Is(left, "int"), BinaryOperator.LogicalAnd, Is(right, "float")), compare),
            new IfStatementNode(new BinaryExpressionNode(Is(left, "float"), BinaryOperator.LogicalAnd, Is(right, "int")), compare),
            new ReturnStatementNode(Bool(false))
        ]), isStatic: true);
    }

    /// <summary>Reports missing or unrecognized discriminator tags before checking common fields and branches.</summary>
    /// <param name="decode">The enclosing reader statements.</param>
    /// <param name="composition">The discriminator and matching rule.</param>
    /// <param name="property">The discriminator's original JSON key.</param>
    private static void CheckDiscriminator(List<StatementNode> decode, IrComposition composition, string property)
    {
        var key = Str(property);
        var path = Invoke(Id("Validation"), "field", Id("path"), key);
        var tag = Invoke(Id("data"), "get", key);
        var allowed = new GDScriptArrayExpressionNode(composition.Types.SelectMany(type => DiscriminatorTags(composition, type))
            .Distinct(StringComparer.Ordinal).Select(Str).ToArray());
        decode.Add(Reject(Not(Invoke(Id("data"), "has", key)), path, "DISCRIMINATOR_REQUIRED", "String"));
        decode.Add(Reject(Not(Is(tag, "String")), path, "DISCRIMINATOR_INVALID", "String"));
        decode.Add(Reject(Not(Invoke(allowed, "has", tag)), path, "DISCRIMINATOR_INVALID", "String discriminator"));
    }

    /// <summary>Reports failed cardinality separately from exact paths of rejected branch values.</summary>
    /// <param name="statements">The reader or writer statements receiving the guards.</param>
    /// <param name="composition">The declared kind and complete member list.</param>
    /// <param name="matches">The set populated by successful branch assignments.</param>
    /// <param name="includeRejected">Whether diagnostics from failed readers are available.</param>
    private static void CheckCount(List<StatementNode> statements, IrComposition composition, ExpressionNode matches, bool includeRejected)
    {
        var count = Invoke(matches, "size");
        var expected = Expected(composition);
        if (composition.Kind == IrCompositionKind.AllOf)
        {
            statements.Add(Reject(new BinaryExpressionNode(count, BinaryOperator.NotEqual, Num(composition.Types.Count)),
                Id("path"), "ALL_OF_MISMATCH", expected, includeRejected));
            return;
        }
        var exclusive = composition.Kind == IrCompositionKind.OneOf;
        statements.Add(Reject(new BinaryExpressionNode(count, BinaryOperator.Equal, Num(0)), Id("path"),
            exclusive ? "ONE_OF_NO_MATCH" : "ANY_OF_NO_MATCH", expected, includeRejected));
        if (exclusive)
            statements.Add(Reject(new BinaryExpressionNode(count, BinaryOperator.GreaterThan, Num(1)),
                Id("path"), "ONE_OF_AMBIGUOUS", expected));
    }

    /// <summary>Builds a schema-only expectation without recording any actual wire values.</summary>
    /// <param name="composition">The alternatives contributing to the constraint.</param>
    /// <returns>The matching rule with its candidate type names.</returns>
    private static string Expected(IrComposition composition)
    {
        var kind = composition.Kind switch
        {
            IrCompositionKind.AllOf => "allOf",
            IrCompositionKind.OneOf => "oneOf",
            _ => "anyOf"
        };
        return $"{kind}({string.Join(", ", composition.Types.Select(TypeLabel))})";
    }

    /// <summary>Preserves the shape of typed containers and source declarations in diagnostics.</summary>
    /// <param name="type">A declared branch type.</param>
    /// <returns>The expected type, independent of the rejected input.</returns>
    private static string TypeLabel(IrType type) => type switch
    {
        IrModelReference reference => reference.OriginalModelName,
        IrNullableType nullable => TypeLabel(nullable.InnerType) + " or null",
        IrOptionalType optional => TypeLabel(optional.InnerType),
        IrArrayType array => $"Array[{TypeLabel(array.ElementType)}]",
        IrDictionaryType map => $"Dictionary[String, {TypeLabel(map.ValueType)}]",
        IrPrimitiveType primitive => primitive.PrimitiveKind switch
        {
            IrPrimitiveKind.Integer or IrPrimitiveKind.Long => "int",
            IrPrimitiveKind.Number => "float",
            IrPrimitiveKind.Boolean => "bool",
            IrPrimitiveKind.Null => "null",
            IrPrimitiveKind.Binary => "PackedByteArray",
            IrPrimitiveKind.Any or IrPrimitiveKind.File => "Variant",
            _ => "String"
        },
        _ => "Variant"
    };

    /// <summary>Returns control immediately after describing a rejected wire shape.</summary>
    /// <param name="invalid">The condition that prevents conversion.</param>
    /// <param name="path">The absolute location in the caller's payload.</param>
    /// <param name="code">The stable machine-readable failure reason.</param>
    /// <param name="expected">The expected shape, containing no payload data.</param>
    /// <param name="includeRejected">Whether to include the failed probes after the summary issue.</param>
    /// <returns>A validation statement ending with an explicit null return.</returns>
    private static IfStatementNode Reject(ExpressionNode invalid, ExpressionNode path, string code, string expected,
        bool includeRejected = false)
    {
        var failure = new List<StatementNode> { Report(path, code, expected) };
        if (includeRejected)
            failure.Add(Expr(Invoke(Id("validation"), "merge", Id("_rejected"))));
        failure.Add(new ReturnStatementNode(Null()));
        return new IfStatementNode(invalid, new BlockNode(failure));
    }

    /// <summary>Records a structural diagnostic without embedding the offending value.</summary>
    /// <param name="path">The absolute JSON path.</param>
    /// <param name="code">The stable issue identifier.</param>
    /// <param name="expected">A description of the required schema shape.</param>
    /// <returns>The call to the current validation result.</returns>
    private static ExpressionStatementNode Report(ExpressionNode path, string code, string expected) =>
        Expr(Invoke(Id("validation"), "add", path, Str(code), Str(expected)));

    /// <summary>Turns a positive check into an early failure condition.</summary>
    /// <param name="condition">The condition to negate.</param>
    /// <returns>The negated expression.</returns>
    private static UnaryExpressionNode Not(ExpressionNode condition) => new(UnaryOperator.LogicalNot, condition);

    /// <summary>Uses explicit mappings when provided, otherwise the component's unprefixed name.</summary>
    /// <param name="composition">The mapping indexed by serialized discriminator values.</param>
    /// <param name="type">The type whose accepted tags are needed.</param>
    /// <returns>Accepted wire tags in source order.</returns>
    private static string[] DiscriminatorTags(IrComposition composition, IrType type)
    {
        if (composition.DiscriminatorPropertyName is null || IrTypeQueries.UnwrapNullableOptional(type) is not IrModelReference reference)
            return [];
        var tags = composition.DiscriminatorMapping?.Where(pair => pair.Value == reference.ModelName)
            .Select(pair => pair.Key).ToArray();
        if (tags is { Length: > 0 })
            return tags;
        return composition.DiscriminatorMapping?.ContainsKey(reference.OriginalModelName) == true ? [] : [reference.OriginalModelName];
    }

    /// <summary>Resolves primitive kinds through scalar aliases and enums for distinguishing wire values.</summary>
    /// <param name="type">The branch, possibly wrapped for nullability.</param>
    /// <returns>The underlying kind or null for a structured branch.</returns>
    private IrPrimitiveKind? PrimitiveKind(IrType type) => IrTypeQueries.UnwrapNullableOptional(type) switch
    {
        IrPrimitiveType primitive => primitive.PrimitiveKind,
        IrModelReference reference when document.EnumsByName.TryGetValue(reference.ModelName, out var enumeration) =>
            enumeration.BaseType == IrEnumBaseType.Integer ? IrPrimitiveKind.Integer : IrPrimitiveKind.String,
        IrModelReference reference when document.ModelsByName.TryGetValue(reference.ModelName, out var model)
            && model.ScalarType is IrPrimitiveType scalar => scalar.PrimitiveKind,
        _ => null
    };

    /// <summary>Derives a stable public accessor name from the source branch shape.</summary>
    /// <param name="type">The type whose value the branch holds.</param>
    /// <returns>The property stem before duplicate disambiguation.</returns>
    private string BranchName(IrType type)
    {
        var name = naming.ToSnakeCase(IrTypeQueries.UnwrapNullableOptional(type) switch
        {
            IrModelReference reference => reference.OriginalModelName,
            IrPrimitiveType primitive => primitive.PrimitiveKind.ToString(),
            IrArrayType => "Array",
            IrDictionaryType => "Dictionary",
            _ => "Value"
        });
        // A schema named Method, Signal or Meta must not shadow Object.has_method(), etc.
        var accessor = "has_" + name;
        return GDScriptNames.Identifier(naming, accessor) == accessor ? name : name + "_";
    }
}
