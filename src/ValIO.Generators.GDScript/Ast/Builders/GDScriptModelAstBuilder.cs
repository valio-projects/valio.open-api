using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.Ast.Nodes.Statements;
using ValIO.Core.Ast.Nodes.Types;
using ValIO.Core.Interfaces;
using ValIO.Core.IR;
using ValIO.Core.IR.Types;
using ValIO.Core.IR.Utilities;
using ValIO.Generators.GDScript.Ast.Nodes;
using static ValIO.Generators.GDScript.Ast.Nodes.Gd;

namespace ValIO.Generators.GDScript.Ast.Builders;

/// <summary>Builds a standalone RefCounted script with matching JSON readers and writers.</summary>
/// <param name="naming">The converter shared with client script imports.</param>
/// <param name="mapper">The built-in type and property presence rules.</param>
/// <param name="document">The full set of declarations available for composition and references.</param>
internal sealed class GDScriptModelAstBuilder(
    INamingConverter naming, GDScriptIrTypeMapper mapper, IrDocumentContext document)
{
    /// <summary>Only edges pointing to earlier declarations are safe for static preloads.</summary>
    private readonly Dictionary<string, int> _positions = document.ModelsInDependencyOrder
        .Select((model, index) => (model.Name, index)).ToDictionary(pair => pair.Name, pair => pair.index, StringComparer.Ordinal);

    /// <summary>Builds the public fields and both conversion methods in base-first order.</summary>
    /// <param name="model">The named schema to emit.</param>
    /// <returns>A script whose field identifiers remain independent of JSON keys.</returns>
    /// <exception cref="InvalidOperationException">A field has a recursive or unsupported default.</exception>
    public GDScriptFileNode BuildFile(IrModel model)
    {
        if (model.Properties.Count == 0)
            return BuildValueModel(model);

        var imports = new Dictionary<string, GDScriptConstantNode>(StringComparer.Ordinal);
        var members = new List<DeclarationNode>();
        var encode = new List<StatementNode>
        {
            new VariableDeclarationStatementNode(new("result"), TypeOf("Dictionary"), new GDScriptDictionaryExpressionNode())
        };
        var decode = new List<StatementNode>
        {
            new VariableDeclarationStatementNode(new("model"), TypeOf("RefCounted"), Call("new"))
        };
        AddProperties(model, imports, members, encode, decode);
        encode.Add(new ReturnStatementNode(Id("result")));
        decode.Add(new ReturnStatementNode(Id("model")));
        members.Add(new MethodDeclarationNode(new("to_dict"), TypeOf("Dictionary"), body: new BlockNode(encode),
            documentation: new CommentNode("Serializes the model using its JSON keys and omits unassigned optional fields.")));
        members.Add(new MethodDeclarationNode(new("from_dict"), TypeOf("RefCounted"),
            [new(new("data"), TypeOf("Dictionary"))], new BlockNode(decode), isStatic: true,
            documentation: new CommentNode($"Builds {model.Name} from JSON, returning null for missing or incompatible fields.")));
        return new GDScriptFileNode([.. imports.Values, .. members], documentation: Describe(model));
    }

    /// <summary>Appends typed object fields and their conversions to ordinary or composed scripts.</summary>
    /// <param name="model">The declaration after object intersections have been flattened.</param>
    /// <param name="imports">The script dependencies already collected for the owner.</param>
    /// <param name="members">The fields and reserved branch accessors of the enclosing script.</param>
    /// <param name="encode">The statements writing to the JSON result.</param>
    /// <param name="decode">The statements populating the model instance.</param>
    /// <exception cref="InvalidOperationException">A field has a recursive or unsupported default.</exception>
    internal void AddProperties(IrModel model, Dictionary<string, GDScriptConstantNode> imports,
        List<DeclarationNode> members, List<StatementNode> encode, List<StatementNode> decode)
    {
        var properties = model.Properties;
        var names = members.Select(member => member.Name.Name).ToHashSet(StringComparer.Ordinal);
        var json = new GDScriptJsonAstBuilder(document, reference => ResolveScript(model, reference, imports));
        var fallbackReaders = new List<(string Name, SimpleTypeNode Type)>();
        if (properties.Any(p => mapper.IsOptionalInLanguage(p) || p.Constraints?.DefaultValue is null))
        {
            names.Add("_present");
            members.Add(new PropertyDeclarationNode(new("_present"), new DictionaryTypeNode(TypeOf("String"), TypeOf("bool")),
                defaultValue: new GDScriptDictionaryExpressionNode(),
                documentation: new CommentNode("Distinguishes explicit values, including null, from implicit Godot defaults.")));
        }

        foreach (var property in properties)
        {
            var name = GDScriptNames.Unique(GDScriptNames.Identifier(naming, property.Name), names);
            var key = Str(property.OriginalName);
            var type = GDScriptIrTypeMapper.MapValueType(property.Type, document,
                reference => ResolveScript(model, reference, imports));
            var field = Member(Id("self"), name);
            var optional = mapper.IsOptionalInLanguage(property);
            var initializer = BuildInitializer(model, property, name, type, members, json, out var objectDefault);
            var target = Index(Id("result"), key);
            var path = Invoke(Id("Validation"), "field", Id("path"), key);
            var write = json.Encode(property.Type, field, target, path);
            var documentation = DescribeField(property, optional);
            if (type is SimpleTypeNode { Name.Name: "Variant" } &&
                GDScriptIrTypeMapper.MapValueType(IrTypeQueries.UnwrapNullableOptional(property.Type), document,
                    reference => ResolveScript(model, reference, imports)) is SimpleTypeNode
                    { Name.Name: "int" or "float" or "bool" or "String" } scalar)
                fallbackReaders.Add((name, scalar));

            if (optional || initializer is null)
            {
                // Never send Godot's implicit false, zero or null for a missing required key.
                // The client validates the serialized object before handing it to the transport.
                members.Add(new GDScriptPropertyNode(new(name), type, new BlockNode([
                    Assign(Id(name), Id("_incoming")),
                    Assign(Index(Id("_present"), key), Bool(true))
                ]), documentation, defaultValue: initializer));
                ExpressionNode present = Invoke(Id("_present"), "has", key);
                // In-place mutations bypass setters. Compare values on the wire, never object identities.
                if (objectDefault is not null)
                {
                    var encoded = "_encoded_" + name;
                    encode.Add(new VariableDeclarationStatementNode(new(encoded), TypeOf("Variant")));
                    encode.Add(json.Encode(property.Type, field, Id(encoded), path));
                    present = new BinaryExpressionNode(present, BinaryOperator.LogicalOr,
                        new BinaryExpressionNode(Id(encoded), BinaryOperator.NotEqual, objectDefault));
                    write = Assign(target, Id(encoded));
                }
                else if (type is ArrayTypeNode or DictionaryTypeNode ||
                    initializer is GDScriptArrayExpressionNode or GDScriptDictionaryExpressionNode)
                {
                    ExpressionNode changed = initializer is null
                        ? new UnaryExpressionNode(UnaryOperator.LogicalNot, Invoke(field, "is_empty"))
                        : new BinaryExpressionNode(field, BinaryOperator.NotEqual, initializer);
                    present = new BinaryExpressionNode(present, BinaryOperator.LogicalOr, changed);
                }
                encode.Add(new IfStatementNode(present, new BlockNode([write])));
            }
            else
            {
                members.Add(new PropertyDeclarationNode(new(name), type,
                    isRequired: true, defaultValue: initializer, documentation: documentation));
                encode.Add(write);
            }

            var schema = GDScriptDefaultValue.FieldType(property);
            var read = json.Decode(schema, Index(Id("data"), key), Member(Id("model"), name), Id("path"));
            var reader = GDScriptNames.Unique("_read_field_" + name, names);
            // Each helper has its own early returns. Failure in one field never masks the next field.
            members.Add(new MethodDeclarationNode(new(reader), TypeOf("RefCounted"), [
                new(new("data"), TypeOf("Dictionary")),
                new(new("model"), TypeOf("RefCounted")),
                new(new("validation"), TypeOf("Validation")),
                new(new("path"), TypeOf("String"))
            ], new BlockNode([read, new ReturnStatementNode(Id("model"))]), isStatic: true));
            decode.Add(new IfStatementNode(Invoke(Id("data"), "has", key), new BlockNode([
                Expr(Call(reader, Id("data"), Id("model"), Id("validation"), path))
            ]), optional ? null : new BlockNode([
                Expr(Invoke(Id("validation"), "add", path, Str("REQUIRED")))
            ])));
        }
        decode.Add(new IfStatementNode(new UnaryExpressionNode(UnaryOperator.LogicalNot, Member(Id("validation"), "ok")),
            new BlockNode([new ReturnStatementNode(Null())])));

        // Allocate helpers after all fields to keep property names stable on a collision.
        foreach (var (name, type) in fallbackReaders)
        {
            var field = Member(Id("self"), name);
            var value = new ConditionalExpressionNode(Is(field, type.Name.Name), field, Id("fallback"));
            members.Add(new MethodDeclarationNode(new(GDScriptNames.Unique("get_" + name + "_or", names)), type,
                [new ParameterDeclarationNode(new("fallback"), type)], new BlockNode([new ReturnStatementNode(value)]),
                documentation: new CommentNode($"Reads {name} as {type.Name.Name} or returns the supplied fallback without assigning it.")));
        }
    }

    /// <summary>Creates fresh typed defaults by passing object literals through the ordinary JSON reader.</summary>
    /// <remarks>Constructing a model on a back edge could recursively initialize its owner before any fields are set.</remarks>
    /// <param name="owner">The model owning the default.</param>
    /// <param name="property">The schema and the original JSON literal.</param>
    /// <param name="name">The unique field identifier.</param>
    /// <param name="type">The field's Godot type.</param>
    /// <param name="members">The script receiving private factory methods for nested collections.</param>
    /// <param name="json">The shared converter with the current script's imports.</param>
    /// <param name="objectDefault">The normalized wire representation used to detect in-place edits.</param>
    /// <returns>The initializer, or null when the schema declares no default.</returns>
    /// <exception cref="InvalidOperationException">The literal has an unsupported shape or requires a recursive initializer.</exception>
    private ExpressionNode? BuildInitializer(IrModel owner, IrProperty property, string name, TypeNode type,
        List<DeclarationNode> members, GDScriptJsonAstBuilder json, out ExpressionNode? objectDefault)
    {
        objectDefault = null;
        if (property.Constraints?.DefaultValue is not { } value)
            return null;

        var requiresModel = false;
        var literal = GDScriptDefaultValue.Build(GDScriptDefaultValue.FieldType(property), value, document, reference =>
        {
            if (_positions[reference.Name] >= _positions[owner.Name])
                throw new InvalidOperationException(
                    $"Recursive GDScript default for '{owner.Name}.{property.OriginalName}' would construct '{reference.Name}'.");
            requiresModel = true;
        }) ?? throw new InvalidOperationException(
            $"Unsupported GDScript default for '{owner.Name}.{property.OriginalName}'. Check the declared type, required fields and composition.");
        if (!requiresModel)
            return literal;

        objectDefault = literal;
        var factory = "_default_" + name;
        var source = Id("data");
        var result = Id("result");
        var invalid = new BlockNode([new ReturnStatementNode(result)]);
        members.Add(new MethodDeclarationNode(new(factory), type, body: new BlockNode([
            new VariableDeclarationStatementNode(new("data"), TypeOf("Variant"), literal),
            new VariableDeclarationStatementNode(new("result"), type),
            json.ConvertValue(property.Type, source, result, invalid, 0) ?? Assign(result, source),
            new ReturnStatementNode(result)
        ]), isStatic: true));
        return Call(factory);
    }

    /// <summary>Preloads acyclic dependencies and looks up recursive edges beside the active resource at runtime.</summary>
    /// <param name="owner">The model whose script owns these imports.</param>
    /// <param name="reference">The referenced declaration.</param>
    /// <param name="imports">The local constants collected for the current model.</param>
    /// <returns>A model alias or a runtime lookup for a recursive edge.</returns>
    internal ExpressionNode ResolveScript(IrModel owner, IrModel reference, Dictionary<string, GDScriptConstantNode> imports)
    {
        var file = Path.GetFileName(GDScriptNames.ModelPath(naming, reference));
        if (_positions[reference.Name] < _positions[owner.Name])
        {
            var alias = "Model" + naming.SanitizeIdentifier(reference.Name);
            imports.TryAdd(alias, Preload(alias, file));
            return Id(alias);
        }

        var path = Member(Invoke(Id("model"), "get_script"), "resource_path");
        return Call("load", Invoke(Invoke(path, "get_base_dir"), "path_join", Str(file)));
    }

    /// <summary>Keeps the schema description or supplies the model's identity for editor help.</summary>
    /// <param name="model">The schema owning the script.</param>
    /// <returns>The Godot class documentation.</returns>
    private static CommentNode Describe(IrModel model) =>
        new(string.IsNullOrWhiteSpace(model.Description) ? $"JSON model for {model.Name}." : model.Description);

    /// <summary>Keeps the schema's field description and documents the presence rules of unnamed fields.</summary>
    /// <param name="property">The declared JSON key and its presence wrappers.</param>
    /// <param name="optional">Whether omission of the key is allowed.</param>
    /// <returns>Documentation for the field shown in the Godot editor.</returns>
    private static CommentNode DescribeField(IrProperty property, bool optional)
    {
        if (!string.IsNullOrWhiteSpace(property.Description))
            return new CommentNode(property.Description);

        var presence = optional ? "Optional" : "Required";
        var type = property.Type is IrOptionalType wrapper ? wrapper.InnerType : property.Type;
        var nullable = type switch
        {
            IrNullableType { InnerType: IrModelReference reference } => $" Accepts {reference.ModelName} or null.",
            IrNullableType { InnerType: IrPrimitiveType primitive } => $" Accepts {primitive.PrimitiveKind} or null.",
            IrNullableType => " Accepts null.",
            _ => string.Empty
        };
        return new CommentNode($"{presence} JSON field \"{property.OriginalName}\".{nullable}");
    }

    /// <summary>Preserves the complete value of a scalar or an object without declared fields.</summary>
    /// <param name="model">The non-structural schema.</param>
    /// <returns>A script wrapping the payload without inventing a JSON property.</returns>
    private GDScriptFileNode BuildValueModel(IrModel model)
    {
        var type = model.ScalarType is null ? TypeOf("Dictionary") : mapper.MapType(model.ScalarType);
        var input = model.ScalarType is null ? type : TypeOf("Variant");
        var target = Member(Id("model"), "value");
        var read = model.ScalarType is null
            ? Assign(target, Id("data"))
            : new GDScriptJsonAstBuilder(document, _ => Id("model")).Decode(model.ScalarType, Id("data"), target, Id("path"));
        return new GDScriptFileNode([
            new PropertyDeclarationNode(new("value"), type,
                documentation: new CommentNode($"Original JSON value for {model.Name}.")),
            new MethodDeclarationNode(new("to_dict"), type, body: new BlockNode([new ReturnStatementNode(Id("value"))]),
                documentation: new CommentNode("Returns the original JSON value without adding wrapper keys.")),
            new MethodDeclarationNode(new("from_dict"), TypeOf("RefCounted"), [new(new("data"), input)], new BlockNode([
                new VariableDeclarationStatementNode(new("model"), TypeOf("RefCounted"), Call("new")),
                read,
                new ReturnStatementNode(Id("model"))
            ]), isStatic: true, documentation: new CommentNode($"Wraps the JSON value as {model.Name}."))
        ], documentation: Describe(model));
    }
}
