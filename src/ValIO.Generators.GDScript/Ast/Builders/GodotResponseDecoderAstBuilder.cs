using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.Ast.Nodes.Statements;
using ValIO.Core.Interfaces;
using ValIO.Core.IR;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Core.IR.Utilities;
using ValIO.Generators.GDScript.Ast.Nodes;
using static ValIO.Generators.GDScript.Ast.Nodes.Gd;

namespace ValIO.Generators.GDScript.Ast.Builders;

/// <summary>Builds explicit status dispatch and shares a single decoder for equivalent wire schemas.</summary>
/// <param name="naming">Name conversion and collision handling used by the rest of the client.</param>
/// <param name="typeMapper">Resolves model dependencies when model generation is disabled.</param>
/// <param name="document">The indexed types and compositions of this document.</param>
/// <param name="generateModels">Whether the API includes scripts for object models.</param>
/// <param name="clientImport">Registers each referenced model in the client's public type namespace.</param>
internal sealed class GodotResponseDecoderAstBuilder(
    INamingConverter naming, GDScriptIrTypeMapper typeMapper, IrDocumentContext document, bool generateModels,
    Func<IrModel, string> clientImport)
{
    /// <summary>One JSON schema and its independent binary representation policy.</summary>
    /// <param name="Type">The normalized JSON type, absent for untyped content.</param>
    /// <param name="Json">Whether JSON bodies are allowed.</param>
    /// <param name="Bytes">Whether binary payloads are allowed.</param>
    /// <param name="Method">The static decoder name for the schema.</param>
    private sealed record Reader(IrType? Type, bool Json, bool Bytes, string Method);

    /// <summary>Schema-specific decoders in order of first use.</summary>
    private readonly List<Reader> _readers = [];

    /// <summary>Method names already allocated to distinct schema and media combinations.</summary>
    private readonly HashSet<string> _names = new(StringComparer.Ordinal);

    /// <summary>Preloads used by the decoder only, independent of the client imports.</summary>
    private readonly Dictionary<string, GDScriptConstantNode> _imports = new(StringComparer.Ordinal);

    /// <summary>Checks exact HTTP codes first, then ranges and finally the OpenAPI default.</summary>
    /// <param name="operation">The contract that owns the returned status.</param>
    /// <param name="statements">The operation body immediately following the awaited transport call.</param>
    public void Dispatch(IrOperation operation, List<StatementNode> statements)
    {
        var response = Id("response");
        var status = Member(response, "status");
        var finish = GodotClientValidationAstBuilder.Report(response);
        statements.Add(new IfStatementNode(new BinaryExpressionNode(response, BinaryOperator.Equal, Null()),
            new BlockNode([GodotClientValidationAstBuilder.Report(Invoke(Member(Id("Transport"), "Response"), "missing"))])));
        statements.Add(new IfStatementNode(new UnaryExpressionNode(UnaryOperator.LogicalNot, Invoke(response, "can_decode")),
            new BlockNode([Expr(Invoke(response, "normalize_failure")), finish])));

        foreach (var item in operation.Responses)
            if (int.TryParse(item.StatusCode, out var exact) && exact is >= 100 and < 600)
                statements.Add(new IfStatementNode(new BinaryExpressionNode(status, BinaryOperator.Equal, Num(exact)),
                    new BlockNode([Complete(item)])));

        foreach (var item in operation.Responses)
        {
            if (item.StatusCode.Length != 3 || !item.StatusCode.EndsWith("XX", StringComparison.OrdinalIgnoreCase)
                || item.StatusCode[0] is < '1' or > '5') continue;
            var first = (item.StatusCode[0] - '0') * 100;
            var upper = new IfStatementNode(new BinaryExpressionNode(status, BinaryOperator.LessThan, Num(first + 100)),
                new BlockNode([Complete(item)]));
            statements.Add(new IfStatementNode(new BinaryExpressionNode(status, BinaryOperator.GreaterThanOrEqual, Num(first)),
                new BlockNode([upper])));
        }

        var fallback = operation.Responses.FirstOrDefault(r => r.StatusCode.Equals("default", StringComparison.OrdinalIgnoreCase));
        statements.Add(fallback is null ? finish : Complete(fallback));
    }

    /// <summary>Selects a shared decoder, keeping explicitly empty statuses out of fallback processing.</summary>
    /// <param name="contract">The selected status and its available representations.</param>
    /// <returns>One completion call with the original or validated transport response.</returns>
    private ReturnStatementNode Complete(IrResponse contract)
    {
        var response = Id("response");
        var media = GodotResponseSelection.MediaTypes(contract);
        var type = GodotResponseSelection.JsonType(contract);
        var json = media.Count == 0 || media.Any(GodotResponseSelection.IsJson);
        var bytes = media.Any(m => !GodotResponseSelection.IsJson(m));
        if (type is IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Void }) type = null;
        if (type == null && media.Count == 0)
            return GodotClientValidationAstBuilder.Report(response);
        if (!generateModels && type != null && typeMapper.GetImportTarget(type) != null)
            type = null;

        var reader = _readers.FirstOrDefault(r => r.Json == json && r.Bytes == bytes &&
            IrTypeComparer.AreSemanticallyEqual(r.Type, type, ignorePresence: false));
        if (reader == null)
        {
            var name = type switch
            {
                IrModelReference model => model.ModelName,
                IrPrimitiveType primitive => primitive.PrimitiveKind.ToString(),
                IrArrayType => "array",
                IrDictionaryType => "dictionary",
                null when !json => "bytes",
                _ => "value"
            };
            reader = new Reader(type, json, bytes,
                GDScriptNames.Unique("decode_" + GDScriptNames.Identifier(naming, name), _names));
            _readers.Add(reader);
        }
        return GodotClientValidationAstBuilder.Report(Invoke(Id("ResponseDecoder"), reader.Method, response));
    }

    /// <summary>Emits model references and pure status-specific decoders outside the transport client.</summary>
    /// <param name="transportPath">The injected transport contract path.</param>
    /// <returns>A standalone script, or null if every response is bodyless.</returns>
    public GDScriptFileNode? BuildFile(string transportPath)
    {
        if (_readers.Count == 0) return null;
        var json = new GDScriptJsonAstBuilder(document, Import);
        var methods = _readers.Select(reader => BuildReader(reader, json)).ToArray();
        return new GDScriptFileNode([
            Preload("Transport", transportPath),
            new GDScriptConstantNode(new("Validation"), Member(Id("Transport"), "Validation")),
            .. _imports.Values, .. methods, GodotClientValidationAstBuilder.InvalidResponse()
        ], documentation: new CommentNode("Validates one declared representation per HTTP call. Failed reads retain the wire payload."));
    }

    /// <summary>Decodes into a local so partial model reads cannot replace diagnostic data or error bodies.</summary>
    /// <param name="reader">The schema and media policy shared by all uses of this decoder.</param>
    /// <param name="json">Typed model, collection and scalar checks.</param>
    /// <returns>The static decoder invoked by status branches.</returns>
    private static MethodDeclarationNode BuildReader(Reader reader, GDScriptJsonAstBuilder json)
    {
        var response = Id("response");
        var data = Member(response, "data");
        var value = Id("decoded");
        var validation = Id("validation");
        var path = Str("response.body");
        var invalid = new ReturnStatementNode(Call("_invalid_response", response));
        var checks = new List<StatementNode>();
        if (!reader.Json)
        {
            checks.Add(new IfStatementNode(new BinaryExpressionNode(value, BinaryOperator.Equal, Null()),
                new BlockNode([new ReturnStatementNode(response)])));
            checks.Add(new IfStatementNode(new UnaryExpressionNode(UnaryOperator.LogicalNot, Is(value, "PackedByteArray")),
                new BlockNode([Expr(Invoke(validation, "add", path, Str("TYPE_MISMATCH"), Str("PackedByteArray"))), invalid])));
        }
        else if (reader.Type != null && json.DecodeInPlace(reader.Type, value, [invalid], path) is { } conversion)
        {
            if (reader.Bytes)
                checks.Add(new IfStatementNode(new UnaryExpressionNode(UnaryOperator.LogicalNot, Is(value, "PackedByteArray")), conversion));
            else
                checks.AddRange(conversion.Statements);
        }

        var body = new List<StatementNode> { new VariableDeclarationStatementNode(value.Identifier, TypeOf("Variant"), data) };
        if (checks.Count > 0)
        {
            body.Add(new VariableDeclarationStatementNode(validation.Identifier, TypeOf("Validation"), Member(response, "validation")));
            body.AddRange(checks);
        }
        body.Add(new IfStatementNode(Member(response, "ok"), new BlockNode([Assign(data, value)]), new BlockNode([
            Assign(Member(response, "error_data"), value),
            Assign(Member(response, "has_error_data"), Bool(true))
        ])));
        body.Add(new ReturnStatementNode(response));
        return new MethodDeclarationNode(new(reader.Method), TypeOf("Transport.Response"),
            [new(new("response"), TypeOf("Transport.Response"))], new BlockNode(body), isStatic: true,
            documentation: new CommentNode("Publishes the checked value only after all fields have passed validation."));
    }

    /// <summary>Resolves model scripts relative to the generated API root.</summary>
    /// <param name="model">An object model referenced by a reader.</param>
    /// <returns>The local script alias shared by readers of this model.</returns>
    private ExpressionNode Import(IrModel model)
    {
        var alias = clientImport(model);
        _imports.TryAdd(alias, Preload(alias, GDScriptNames.ModelPath(naming, model)));
        return Id(alias);
    }
}
