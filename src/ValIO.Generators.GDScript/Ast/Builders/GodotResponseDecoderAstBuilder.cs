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

    /// <summary>Selectors for statuses with different JSON schemas per media type.</summary>
    private readonly List<MethodDeclarationNode> _selectors = [];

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
        // A custom transport may provide just the non-success status and payload.
        statements.Add(new IfStatementNode(new UnaryExpressionNode(UnaryOperator.LogicalNot, Member(response, "ok")),
            new BlockNode([Assign(Member(response, "error"), Str("HTTP_ERROR"))])));
        statements.Add(GodotClientValidationAstBuilder.Enter("DESERIALIZATION", response: true));

        var head = operation.HttpMethod.Equals("HEAD", StringComparison.OrdinalIgnoreCase);
        foreach (var item in operation.Responses)
            if (int.TryParse(item.StatusCode, out var exact) && exact is >= 100 and < 600)
                statements.Add(new IfStatementNode(new BinaryExpressionNode(status, BinaryOperator.Equal, Num(exact)),
                    Complete(item, head)));

        foreach (var item in operation.Responses)
        {
            if (item.StatusCode.Length != 3 || !item.StatusCode.EndsWith("XX", StringComparison.OrdinalIgnoreCase)
                || item.StatusCode[0] is < '1' or > '5') continue;
            var first = (item.StatusCode[0] - '0') * 100;
            var upper = new IfStatementNode(new BinaryExpressionNode(status, BinaryOperator.LessThan, Num(first + 100)),
                Complete(item, head));
            statements.Add(new IfStatementNode(new BinaryExpressionNode(status, BinaryOperator.GreaterThanOrEqual, Num(first)),
                new BlockNode([upper])));
        }

        var fallback = operation.Responses.FirstOrDefault(r => r.StatusCode.Equals("default", StringComparison.OrdinalIgnoreCase));
        if (fallback is null)
            statements.Add(finish);
        else
            statements.AddRange(Complete(fallback, head).Statements);
    }

    /// <summary>Selects a shared decoder, keeping explicitly empty statuses out of fallback processing.</summary>
    /// <param name="contract">The selected status and its available representations.</param>
    /// <param name="head">Whether the operation only returns headers regardless of its declared representation.</param>
    /// <returns>Required header guards followed by completion with the original or validated response.</returns>
    private BlockNode Complete(IrResponse contract, bool head)
    {
        var response = Id("response");
        var finish = GodotClientValidationAstBuilder.Report(response);
        var statements = new List<StatementNode>();
        foreach (var header in contract.Headers.Where(item => item.IsRequired))
            statements.Add(new IfStatementNode(new UnaryExpressionNode(UnaryOperator.LogicalNot,
                Invoke(response, "require_header", Str(header.Name))), new BlockNode([finish])));

        var media = GodotResponseSelection.MediaTypes(contract);
        var type = GodotResponseSelection.JsonType(contract);
        var json = media.Count == 0 || media.Any(GodotResponseSelection.IsJson);
        var bytes = media.Any(m => !GodotResponseSelection.IsJson(m));
        if (type is IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Void }) type = null;
        if (head || type == null && media.Count == 0)
            return new BlockNode([.. statements, finish]);
        // A range or default schema must not impose a payload on a bodyless HTTP status.
        foreach (var status in GodotResponseSelection.BodylessMatches(contract))
        {
            if (int.TryParse(contract.StatusCode, out _))
                return new BlockNode([.. statements, finish]);
            statements.Add(new IfStatementNode(new BinaryExpressionNode(Member(response, "status"), BinaryOperator.Equal,
                Num(status)), new BlockNode([finish])));
        }
        var method = contract.MediaTypes.Any(item => GodotResponseSelection.IsJson(item.Name) &&
            !IrTypeComparer.AreSemanticallyEqual(item.Type, type, ignorePresence: false))
            ? SelectMedia(contract, bytes)
            : ReaderMethod(type, json, bytes);
        statements.Add(GodotClientValidationAstBuilder.Report(Invoke(Id("ResponseDecoder"), method, response)));
        return new BlockNode(statements);
    }

    /// <summary>Chooses a schema by the HTTP Content-Type before decoding any fields.</summary>
    /// <param name="contract">The selected status and its available representations.</param>
    /// <param name="bytes">Whether the operation also accepts non-JSON bytes.</param>
    /// <returns>The generated dispatch method name.</returns>
    private string SelectMedia(IrResponse contract, bool bytes)
    {
        var response = Id("response");
        var mime = Id("mime");
        var body = new List<StatementNode>();
        if (bytes)
            body.Add(new IfStatementNode(Is(Member(response, "data"), "PackedByteArray"),
                new BlockNode([new ReturnStatementNode(Call(ReaderMethod(null, false, true), response))])));
        body.Add(new VariableDeclarationStatementNode(mime.Identifier, TypeOf("String"), Invoke(response, "media_type")));
        foreach (var item in contract.MediaTypes.Where(item => GodotResponseSelection.IsJson(item.Name)))
        {
            var name = item.Name.Split(';', 2)[0].Trim().ToLowerInvariant();
            body.Add(new IfStatementNode(new BinaryExpressionNode(mime, BinaryOperator.Equal, Str(name)),
                new BlockNode([new ReturnStatementNode(Call(ReaderMethod(item.Type, true, false), response))])));
        }
        body.Add(Expr(Invoke(Member(response, "validation"), "add", Str("response.headers.content-type"),
            Str("UNSUPPORTED_MEDIA_TYPE"), Str("declared JSON media type"))));
        body.Add(new ReturnStatementNode(Call("_invalid_response", response)));
        var method = GDScriptNames.Unique("decode_by_media_type", _names);
        _selectors.Add(new MethodDeclarationNode(new(method), TypeOf("Transport.Response"),
            [new(new("response"), TypeOf("Transport.Response"))], new BlockNode(body), isStatic: true,
            documentation: new CommentNode("Selects the declared schema matching the response Content-Type.")));
        return method;
    }

    /// <summary>Registers a decoder once per schema and representation policy.</summary>
    /// <param name="type">The JSON type, if declared.</param>
    /// <param name="json">Whether the decoder accepts JSON values.</param>
    /// <param name="bytes">Whether the decoder accepts raw bytes.</param>
    /// <returns>The shared decoder method name.</returns>
    private string ReaderMethod(IrType? type, bool json, bool bytes)
    {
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
        return reader.Method;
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
            .. _imports.Values, .. _selectors, .. methods, GodotClientValidationAstBuilder.InvalidResponse()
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
        else if (reader.Type == null && !reader.Bytes)
        {
            checks.Add(new IfStatementNode(Is(value, "PackedByteArray"),
                new BlockNode([Expr(Invoke(validation, "add", path, Str("TYPE_MISMATCH"), Str("JSON"))), invalid])));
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
            new IfStatementNode(new UnaryExpressionNode(UnaryOperator.LogicalNot, Invoke(response, "has_body")),
                new BlockNode([new ReturnStatementNode(response)])),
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
