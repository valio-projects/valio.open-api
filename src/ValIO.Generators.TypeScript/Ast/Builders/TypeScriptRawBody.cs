using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.IR;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Core.IR.Utilities;
using ValIO.Generators.TypeScript.Ast.Nodes;
using ValIO.Generators.TypeScript.Ast.Nodes.Expressions;
using static ValIO.Generators.TypeScript.Validation.ValidationAst;

namespace ValIO.Generators.TypeScript.Ast.Builders;

/// <summary>Shares the wire representation of plain text and raw files across HTTP adapters.</summary>
internal static class TypeScriptRawBody
{
    /// <summary>Compares media names separately from optional parameters.</summary>
    /// <param name="name">The declared Content-Type.</param>
    /// <returns>The lowercase type and subtype without parameters.</returns>
    internal static string Media(string? name) => name?.Split(';', 2)[0].Trim().ToLowerInvariant() ?? string.Empty;

    /// <summary>Identifies a text request even when its schema is a number or boolean.</summary>
    /// <param name="body">The selected request representation.</param>
    /// <returns>Whether the value needs text encoding.</returns>
    internal static bool IsText(IrRequestBody? body) => Media(body?.ContentType) == "text/plain";

    /// <summary>Identifies a binary request, including typed media such as a PDF.</summary>
    /// <param name="body">The selected request representation.</param>
    /// <returns>Whether the bytes must pass through unchanged.</returns>
    internal static bool IsBinary(IrRequestBody? body) => body is not null &&
        (Media(body.ContentType) == "application/octet-stream" || IsBinaryMedia(body.ContentType, body.Type));

    /// <summary>Recognizes direct file or byte representations outside JSON envelopes.</summary>
    /// <param name="name">The declared MIME type.</param>
    /// <param name="type">The typed schema supplied by the IR.</param>
    /// <returns>Whether the schema describes binary wire data.</returns>
    internal static bool IsBinaryMedia(string? name, IrType? type) =>
        Media(name) is not ("" or "application/json" or "text/json" or "text/plain" or "multipart/form-data" or "application/x-www-form-urlencoded")
        && !Media(name).EndsWith("+json", StringComparison.Ordinal)
        && Kind(type) is IrPrimitiveKind.Binary or IrPrimitiveKind.File or IrPrimitiveKind.ByteArray;

    /// <summary>Converts text values explicitly, so empty strings, zero and false do not disappear.</summary>
    /// <param name="body">The selected request contract.</param>
    /// <param name="value">The validated request value.</param>
    /// <returns>The native request payload or undefined for a missing optional value.</returns>
    internal static ExpressionNode Encode(IrRequestBody body, ExpressionNode value)
    {
        if (!IsText(body))
            return value;
        var text = Call(Id("String"), value);
        return body.IsRequired ? text : new ConditionalExpressionNode(
            new BinaryExpressionNode(value, BinaryOperator.Equal, Id("undefined")), Id("undefined"), text);
    }

    /// <summary>Passes the selected bytes to Axios without exposing a larger backing buffer or letting a Blob replace the declared MIME type.</summary>
    /// <param name="body">The selected request representation.</param>
    /// <param name="value">The validated request source.</param>
    /// <returns>Text, a bounded byte buffer, or an untouched native payload.</returns>
    internal static ExpressionNode EncodeAxios(IrRequestBody body, ExpressionNode value)
    {
        var kind = Kind(body.Type);
        if (!IsBinary(body) || kind is not (IrPrimitiveKind.ByteArray or IrPrimitiveKind.Binary or IrPrimitiveKind.File))
            return Encode(body, value);
        ExpressionNode buffer = kind == IrPrimitiveKind.ByteArray
            ? Member(Call(Member(Id("Uint8Array"), "from"), value), "buffer")
            : new AwaitExpressionNode(Call(Member(value, "arrayBuffer")));
        var present = new BinaryExpressionNode(new BinaryExpressionNode(value, BinaryOperator.NotEqual, Id("undefined")),
            BinaryOperator.LogicalAnd, new BinaryExpressionNode(value, BinaryOperator.NotEqual, Id("null")));
        return new ConditionalExpressionNode(present, buffer, Id("undefined"));
    }

    /// <summary>Reads a byte response as text only on statuses that need text or JSON.</summary>
    /// <param name="data">The untouched Axios adapter payload.</param>
    /// <returns>A UTF-8 decoder accepting a native buffer or a custom adapter's string.</returns>
    internal static ExpressionNode AxiosText(ExpressionNode data)
    {
        var decoder = new CallExpressionNode(Id("TextDecoder"), [], isNewExpression: true);
        var isString = new BinaryExpressionNode(new UnaryExpressionNode(UnaryOperator.TypeOf, data),
            BinaryOperator.Equal, new LiteralExpressionNode("string", LiteralKind.String));
        return new ConditionalExpressionNode(isString, data, Call(Member(decoder, "decode"), data));
    }

    /// <summary>Restores typed binary payloads from Axios array buffers without a lossy string conversion.</summary>
    /// <param name="operation">The endpoint's response declarations.</param>
    /// <param name="status">The received status.</param>
    /// <param name="data">The original untransformed response payload.</param>
    /// <param name="contentType">The Content-Type reported by the HTTP adapter.</param>
    /// <param name="json">The JSON fallback, including configured parse behavior.</param>
    /// <param name="text">The decoded string representation.</param>
    /// <returns>The selected typed representation.</returns>
    internal static ExpressionNode SelectAxios(IrOperation operation, ExpressionNode status, ExpressionNode data,
        ExpressionNode contentType, ExpressionNode json, ExpressionNode text)
    {
        var mime = new BinaryExpressionNode(contentType, BinaryOperator.NullishCoalescing,
            new LiteralExpressionNode("application/octet-stream", LiteralKind.String));
        var options = new ObjectLiteralExpressionNode([new PropertyAssignmentNode(new("type"), mime)]);
        var blob = new CallExpressionNode(Id("Blob"), [new ArrayLiteralExpressionNode([data]), options], isNewExpression: true);
        var bytes = new CallExpressionNode(Id("Uint8Array"), [data], isNewExpression: true);
        return Select(operation, status, json, text, blob, bytes);
    }

    /// <summary>Finds operations for which a transport must retain the original response bytes.</summary>
    /// <param name="operation">The endpoint's response declarations.</param>
    /// <returns>True when a binary response can be selected.</returns>
    internal static bool HasBinary(IrOperation operation) => Representations(operation)
        .Any(item => IsBinaryMedia(item.Name, item.Type));

    /// <summary>Finds operations accepting raw text that an adapter must not parse as JSON.</summary>
    /// <param name="operation">The endpoint's response declarations.</param>
    /// <returns>True when at least one typed response is plain text.</returns>
    internal static bool HasText(IrOperation operation) => Representations(operation)
        .Any(item => Media(item.Name) == "text/plain");

    /// <summary>Selects a single decoder lazily by status and negotiated representation.</summary>
    /// <param name="operation">The response declarations.</param>
    /// <param name="status">The received status.</param>
    /// <param name="json">The adapter's ordinary JSON or fallback path.</param>
    /// <param name="text">The decoded UTF-8 text.</param>
    /// <param name="blob">The native Blob decoder.</param>
    /// <param name="bytes">The Uint8Array decoder.</param>
    /// <returns>An expression that consumes the chosen response body once.</returns>
    internal static ExpressionNode Select(IrOperation operation, ExpressionNode status, ExpressionNode json,
        ExpressionNode text, ExpressionNode blob, ExpressionNode bytes)
    {
        var result = json;
        foreach (var item in Representations(operation))
        {
            var kind = Kind(item.Type);
            ExpressionNode decoder;
            if (IsBinaryMedia(item.Name, item.Type))
                decoder = kind == IrPrimitiveKind.ByteArray ? bytes : blob;
            else if (Media(item.Name) == "text/plain")
                decoder = kind is IrPrimitiveKind.Integer or IrPrimitiveKind.Long or IrPrimitiveKind.Number or IrPrimitiveKind.Boolean
                    ? Call(Member(Id("JSON"), "parse"), text) : text;
            else
                continue;
            ExpressionNode matches = TypeScriptResponseMedia.StatusMatches(status, item.Status);
            if (item.Negotiated)
                matches = new BinaryExpressionNode(matches, BinaryOperator.LogicalAnd, TypeScriptResponseMedia.Matches(item.Name));
            result = new ConditionalExpressionNode(matches, decoder, result);
        }
        return result;
    }

    /// <summary>Enumerates consumable status and media pairs under the same policy as schema dispatch.</summary>
    /// <param name="operation">The current HTTP operation.</param>
    /// <returns>The primary response or each explicitly negotiated variant of a status.</returns>
    private static IEnumerable<(string Status, string Name, IrType Type, bool Negotiated)> Representations(IrOperation operation)
    {
        if (operation.HttpMethod.Equals("HEAD", StringComparison.OrdinalIgnoreCase))
            yield break;
        foreach (var response in operation.Responses)
        {
            if (!int.TryParse(response.StatusCode, out var status) || status is 204 or 205 or 304)
                continue;
            var variants = TypeScriptResponseMedia.Alternatives(operation, response);
            if (variants.Count == 0 && response.Type is { } type)
                yield return (response.StatusCode, response.MediaTypes.FirstOrDefault()?.Name ?? response.ContentTypes.FirstOrDefault() ?? "", type, false);
            foreach (var variant in variants)
                yield return (response.StatusCode, variant.Name, variant.Type!, true);
        }
    }

    /// <summary>Reads the underlying transport primitive independently of presence and nullability.</summary>
    /// <param name="type">A potentially wrapped schema.</param>
    /// <returns>The primitive kind, or null for a model or untyped response.</returns>
    private static IrPrimitiveKind? Kind(IrType? type) =>
        type is null ? null : (IrTypeQueries.UnwrapNullableOptional(type) as IrPrimitiveType)?.PrimitiveKind;
}
