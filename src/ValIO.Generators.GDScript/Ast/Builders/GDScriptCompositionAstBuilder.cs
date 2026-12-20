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
            new VariableDeclarationStatementNode(new("model"), TypeOf("RefCounted"), Call("new"))
        };
        var encode = new List<StatementNode>
        {
            RejectWrongCount(composition, Id("_matches")),
            new VariableDeclarationStatementNode(new("result"), TypeOf("Variant"), Invoke(Id("_original"), "duplicate", Bool(true)))
        };
        if (model.Properties.Count > 0)
        {
            decode.Add(new IfStatementNode(new UnaryExpressionNode(UnaryOperator.LogicalNot, Is(Id("data"), "Dictionary")),
                new BlockNode([new ReturnStatementNode(Null())])));
            models.AddProperties(model, imports, fields, encode, decode);
        }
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
            decode.Add(Expr(Invoke(Id("model"), "_read_" + field, Id("data"))));
            encode.Add(BranchWriter(composition, type, name, tags, json));
        }
        decode.Add(RejectWrongCount(composition, Member(Id("model"), "_matches")));
        decode.Add(new IfStatementNode(Is(Id("data"), "Dictionary"), new BlockNode([
            Assign(Member(Id("model"), "_original"), Invoke(Id("data"), "duplicate", Bool(true)))
        ])));
        decode.Add(new ReturnStatementNode(Id("model")));
        // A manually populated branch may violate a constraint or match a different alternative.
        encode.Add(new VariableDeclarationStatementNode(new("_verified"), TypeOf("RefCounted"), Call("from_dict", Id("result"))));
        encode.Add(new IfStatementNode(new BinaryExpressionNode(
            new BinaryExpressionNode(Id("_verified"), BinaryOperator.Equal, Null()), BinaryOperator.LogicalOr,
            new UnaryExpressionNode(UnaryOperator.LogicalNot,
                Invoke(Member(Id("_verified"), "_matches"), "has_all", Invoke(Id("_matches"), "keys")))),
            new BlockNode([new ReturnStatementNode(Null())])));
        encode.Add(new ReturnStatementNode(Id("result")));
        methods.Add(new MethodDeclarationNode(new("from_dict"), TypeOf("RefCounted"),
            [new(new("data"), TypeOf("Variant"))], new BlockNode(decode), isStatic: true,
            documentation: new CommentNode($"Reads {model.Name}, returning null when {composition.Kind} matching fails.")));
        methods.Add(new MethodDeclarationNode(new("to_dict"), TypeOf("Variant"), body: new BlockNode(encode),
            documentation: new CommentNode("Combines the matched views into their original JSON shape.")));
        methods.Add(MergeFields());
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
            read.Add(new IfStatementNode(new UnaryExpressionNode(UnaryOperator.LogicalNot,
                new BinaryExpressionNode(Is(data, "Dictionary"), BinaryOperator.LogicalAnd,
                    Invoke(allowed, "has", Invoke(data, "get", Str(property))))), skip));
        }
        // A text branch must receive quoted numbers as text before the ordinary numeric coercion runs.
        if (PrimitiveKind(type) is IrPrimitiveKind.Integer or IrPrimitiveKind.Long or IrPrimitiveKind.Number &&
            composition.Types.Any(other => PrimitiveKind(other) == IrPrimitiveKind.String))
            read.Add(new IfStatementNode(Is(data, "String"), skip));

        read.Add(new VariableDeclarationStatementNode(new("model"), TypeOf("RefCounted"), Id("self")));
        read.Add(json.ConvertValue(type, data, target, skip, 0) ?? Assign(target, data));
        return new MethodDeclarationNode(new("_read_" + field), TypeOf("void"),
            [new(new("data"), TypeOf("Variant"))], new BlockNode(read));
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
            new IfStatementNode(new UnaryExpressionNode(UnaryOperator.LogicalNot,
                Call("_merge_fields", result, value, Id("_original"))), new BlockNode([new ReturnStatementNode(Null())]))
        };
        if (composition.DiscriminatorPropertyName is { } property && tags.Length > 0)
        {
            var key = Str(property);
            merge.Add(new IfStatementNode(new BinaryExpressionNode(
                new UnaryExpressionNode(UnaryOperator.LogicalNot, Invoke(result, "has", key)), BinaryOperator.LogicalOr,
                Call("is_same", Invoke(result, "get", key), Str(""))),
                new BlockNode([Assign(Index(result, key), Str(tags[0]))])));
            var allowed = new GDScriptArrayExpressionNode(tags.Select(Str).ToArray());
            merge.Add(new IfStatementNode(new UnaryExpressionNode(UnaryOperator.LogicalNot, Invoke(allowed, "has", Index(result, key))),
                new BlockNode([new ReturnStatementNode(Null())])));
        }
        return new IfStatementNode(Call("has_" + name), new BlockNode([
            new VariableDeclarationStatementNode(new("_encoded"), TypeOf("Variant")),
            json.Encode(type, Member(Id("self"), "as_" + name), value),
            new IfStatementNode(new BinaryExpressionNode(Is(result, "Dictionary"), BinaryOperator.LogicalAnd, Is(value, "Dictionary")),
                new BlockNode(merge), new BlockNode([Assign(result, value)]))
        ]));
    }

    /// <summary>Merges edits from overlapping object views and preserves undeclared nested dictionary keys.</summary>
    /// <remarks>A stale unmodified view cannot overwrite a change. Divergent edits to the same key reject serialization.</remarks>
    /// <returns>The generated helper recursively comparing each field with the original wire value.</returns>
    private static MethodDeclarationNode MergeFields()
    {
        var key = Id("key");
        var output = Id("output");
        var current = Index(output, key);
        var incoming = Index(Id("incoming"), key);
        var original = Invoke(Id("original"), "get", key);
        var fail = new BlockNode([new ReturnStatementNode(Bool(false))]);
        var nested = new BinaryExpressionNode(
            new BinaryExpressionNode(Invoke(output, "has", key), BinaryOperator.LogicalAnd, Is(current, "Dictionary")),
            BinaryOperator.LogicalAnd, Is(incoming, "Dictionary"));
        var mergeNested = new IfStatementNode(new UnaryExpressionNode(UnaryOperator.LogicalNot,
            Call("_merge_fields", current, incoming, new ConditionalExpressionNode(Is(original, "Dictionary"),
                original, new GDScriptDictionaryExpressionNode()))), fail);
        var canWrite = new BinaryExpressionNode(new UnaryExpressionNode(UnaryOperator.LogicalNot, Invoke(output, "has", key)),
            BinaryOperator.LogicalOr, SameValue(current, original));
        var conflict = new UnaryExpressionNode(UnaryOperator.LogicalNot, new BinaryExpressionNode(
            SameValue(incoming, original), BinaryOperator.LogicalOr, SameValue(incoming, current)));
        var assign = Assign(current, new ConditionalExpressionNode(Is(incoming, "Dictionary"),
            Invoke(incoming, "duplicate", Bool(true)), incoming));
        var update = new IfStatementNode(canWrite, new BlockNode([assign]),
            new BlockNode([new IfStatementNode(conflict, fail)]));
        return new MethodDeclarationNode(new("_merge_fields"), TypeOf("bool"), [
            new(new("output"), TypeOf("Dictionary")), new(new("incoming"), TypeOf("Dictionary")),
            new(new("original"), TypeOf("Dictionary"))
        ], new BlockNode([
            new ForEachStatementNode(new("key"), Id("incoming"), new BlockNode([
                new IfStatementNode(nested, new BlockNode([mergeNested]), new BlockNode([update]))
            ])),
            new ReturnStatementNode(Bool(true))
        ]), isStatic: true);
    }

    /// <summary>Compares compatible JSON values without invoking equality on unrelated Godot types.</summary>
    /// <param name="left">The first potentially dynamic JSON value.</param>
    /// <param name="right">The second potentially dynamic JSON value.</param>
    /// <returns>A guarded equality comparison, including Godot's integer and floating representations.</returns>
    private static BinaryExpressionNode SameValue(ExpressionNode left, ExpressionNode right)
    {
        var compatible = new BinaryExpressionNode(Call("typeof", left), BinaryOperator.Equal, Call("typeof", right));
        var numeric = new BinaryExpressionNode(
            new BinaryExpressionNode(Is(left, "int"), BinaryOperator.LogicalOr, Is(left, "float")),
            BinaryOperator.LogicalAnd, new BinaryExpressionNode(Is(right, "int"), BinaryOperator.LogicalOr, Is(right, "float")));
        return new BinaryExpressionNode(new BinaryExpressionNode(compatible, BinaryOperator.LogicalOr, numeric),
            BinaryOperator.LogicalAnd, new BinaryExpressionNode(left, BinaryOperator.Equal, right));
    }

    /// <summary>Enforces exclusive, inclusive or intersection cardinality after all branches have been checked.</summary>
    /// <param name="composition">The declared kind and complete member list.</param>
    /// <param name="matches">The set populated by successful branch assignments.</param>
    /// <returns>The early failure statement used by both conversions.</returns>
    private static IfStatementNode RejectWrongCount(IrComposition composition, ExpressionNode matches)
    {
        var count = Invoke(matches, "size");
        var invalid = composition.Kind switch
        {
            IrCompositionKind.OneOf => new BinaryExpressionNode(count, BinaryOperator.NotEqual, Num(1)),
            IrCompositionKind.AllOf => new BinaryExpressionNode(count, BinaryOperator.NotEqual, Num(composition.Types.Count)),
            _ => new BinaryExpressionNode(count, BinaryOperator.Equal, Num(0))
        };
        return new IfStatementNode(invalid, new BlockNode([new ReturnStatementNode(Null())]));
    }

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
