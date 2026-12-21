using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.Ast.Nodes.Statements;
using ValIO.Core.Ast.Nodes.Types;
using ValIO.Core.IR;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Core.IR.Utilities;
using ValIO.Generators.TypeScript.Ast.Nodes;
using ValIO.Generators.TypeScript.Ast.Nodes.Expressions;
using static ValIO.Generators.TypeScript.Validation.ValidationAst;

namespace ValIO.Generators.TypeScript.Ast.Builders;

/// <summary>Adapts the common wire codecs to stream readers and transports that buffer their replies.</summary>
internal static class TypeScriptNativePayload
{
    /// <summary>Identifies operations that must bypass an automatic JSON decoder.</summary>
    /// <param name="operation">The endpoint's wire contract.</param>
    /// <returns>Whether raw response data is needed.</returns>
    internal static bool IsRaw(IrOperation operation) =>
        TypeScriptRawBody.HasBinary(operation) || TypeScriptRawBody.HasText(operation);

    /// <summary>Encodes raw request values for Node, Angular or a Fetch-compatible transport.</summary>
    /// <param name="body">The selected request schema and representation.</param>
    /// <param name="value">The validated request expression.</param>
    /// <param name="node">Whether a binary upload needs a Node Buffer.</param>
    /// <param name="angular">Whether typed arrays need conversion to standalone ArrayBuffers.</param>
    /// <returns>The transport payload, retaining the supplied view's exact byte range.</returns>
    internal static ExpressionNode Encode(IrRequestBody body, ExpressionNode value, bool node = false, bool angular = false)
    {
        if (!TypeScriptRawBody.IsBinary(body))
            return TypeScriptRawBody.Encode(body, value);
        var bytes = IrTypeQueries.UnwrapNullableOptional(body.Type) is IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.ByteArray };
        ExpressionNode encoded;
        if (node)
        {
            ExpressionNode source = bytes ? value : new AwaitExpressionNode(Call(Member(value, "arrayBuffer")));
            encoded = Call(Member(Id("Buffer"), "from"), source);
        }
        else if (bytes)
        {
            encoded = new CallExpressionNode(Id("Uint8Array"), [value], isNewExpression: true);
            if (angular)
                encoded = Member(encoded, "buffer");
        }
        else
            encoded = value;
        if (body.IsRequired && body.Type is not (IrNullableType or IrOptionalType))
            return encoded;
        var present = new BinaryExpressionNode(new BinaryExpressionNode(value, BinaryOperator.NotEqual, Id("undefined")),
            BinaryOperator.LogicalAnd, new BinaryExpressionNode(value, BinaryOperator.NotEqual, Id("null")));
        return new ConditionalExpressionNode(present, encoded, Id("undefined"));
    }

    /// <summary>Reads the selected native response once, guarding negotiated media before decoding.</summary>
    /// <param name="operation">The operation declaring the available representations.</param>
    /// <param name="statements">The response scope to receive the optional Content-Type check.</param>
    /// <param name="json">The transport's standard JSON decoder.</param>
    /// <param name="node">Whether the response uses statusCode and lower-case Node header keys.</param>
    /// <param name="buffered">The native field holding a buffered reply, or null for a stream reader.</param>
    /// <returns>A decoder respecting bodyless responses and the requested binary shape.</returns>
    internal static ExpressionNode Read(IrOperation operation, List<StatementNode> statements, ExpressionNode json,
        bool node = false, string? buffered = null)
    {
        var response = Id("response");
        var statusMember = node ? "statusCode" : "status";
        var status = Member(response, statusMember);
        var headers = Member(response, "headers");
        var contentType = new LiteralExpressionNode("content-type", LiteralKind.String);
        ExpressionNode header = node ? new IndexAccessExpressionNode(headers, contentType) : Call(Member(headers, "get"), contentType);
        TypeScriptResponseMedia.AddContentTypeGuards(operation, response, header, statements, statusMember: statusMember);
        if (!IsRaw(operation))
            return TypeScriptResponseBody.Read(operation, status, json);

        ExpressionNode text;
        ExpressionNode blob;
        ExpressionNode bytes;
        if (buffered == null)
        {
            var stream = node ? Member(response, "body") : (ExpressionNode)response;
            text = new AwaitExpressionNode(Call(Member(stream, "text")));
            blob = new AwaitExpressionNode(Call(Member(stream, "blob")));
            bytes = new CallExpressionNode(Id("Uint8Array"),
                [new AwaitExpressionNode(Call(Member(stream, "arrayBuffer")))], isNewExpression: true);
        }
        else
        {
            var binary = TypeScriptRawBody.HasBinary(operation);
            var data = Member(response, buffered);
            var source = new CastExpressionNode(new SimpleTypeNode(new IdentifierNode(binary ? "ArrayBuffer" : "string"), isPrimitive: !binary),
                new CastExpressionNode(new SimpleTypeNode(new IdentifierNode("unknown"), isPrimitive: true), data, useAsOperator: true),
                useAsOperator: true);
            bytes = new CallExpressionNode(Id("Uint8Array"), [source], isNewExpression: true);
            var mime = Call(Id("String"), new BinaryExpressionNode(header, BinaryOperator.NullishCoalescing,
                new LiteralExpressionNode("application/octet-stream", LiteralKind.String)));
            var options = new ObjectLiteralExpressionNode([new PropertyAssignmentNode(new IdentifierNode("type"), mime)]);
            blob = new CallExpressionNode(Id("Blob"), [new ArrayLiteralExpressionNode([bytes]), options], isNewExpression: true);
            text = binary
                ? Call(Member(new CallExpressionNode(Id("TextDecoder"), [], isNewExpression: true), "decode"), bytes)
                : source;
            json = data;
            foreach (var item in operation.Responses.Where(item => item.Type != null && int.TryParse(item.StatusCode, out _)))
            {
                if (TypeScriptResponseMedia.Alternatives(operation, item).Count == 0 &&
                    (TypeScriptRawBody.Media(item.ContentTypes.FirstOrDefault()) == "text/plain" ||
                     TypeScriptRawBody.IsBinaryMedia(item.ContentTypes.FirstOrDefault(), item.Type)))
                    continue;
                json = new ConditionalExpressionNode(TypeScriptResponseMedia.StatusMatches(status, item.StatusCode),
                    Call(Member(Id("JSON"), "parse"), text), json);
            }
        }
        return TypeScriptResponseBody.Read(operation, status,
            TypeScriptRawBody.Select(operation, status, json, text, blob, bytes));
    }
}
