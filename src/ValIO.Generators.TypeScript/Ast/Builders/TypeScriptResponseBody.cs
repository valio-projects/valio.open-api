using System.Globalization;
using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.Ast.Nodes.Statements;
using ValIO.Core.Ast.Nodes.Types;
using ValIO.Core.IR;
using ValIO.Generators.TypeScript.Ast.Nodes.Expressions;
using static ValIO.Generators.TypeScript.Validation.ValidationAst;

namespace ValIO.Generators.TypeScript.Ast.Builders;

/// <summary>Builds response decoding that respects protocol and documented no-body responses.</summary>
public static class TypeScriptResponseBody
{
    /// <summary>Parses an exact OpenAPI HTTP status independently of the generator's locale.</summary>
    /// <param name="code">The response key as read from the specification.</param>
    /// <param name="status">A three-digit HTTP status on success, otherwise zero.</param>
    /// <returns>True only for a complete status code in the range 100 through 599.</returns>
    internal static bool TryStatusCode(string code, out int status)
    {
        if (code.Length == 3 && int.TryParse(code, NumberStyles.None, CultureInfo.InvariantCulture, out var value)
            && value is >= 100 and < 600)
        {
            status = value;
            return true;
        }

        status = 0;
        return false;
    }

    /// <summary>Reads exact response keys once without treating a status range or default as a number.</summary>
    /// <param name="variants">The response declarations in source order.</param>
    /// <returns>Declared status numbers, without reordering or expanding ranges.</returns>
    internal static IEnumerable<int> ExactStatuses(IEnumerable<IrResponse> variants)
    {
        foreach (var response in variants)
            if (TryStatusCode(response.StatusCode, out var value))
                yield return value;
    }

    /// <summary>Recognizes the successful response range independently of the spelling preserved by the OpenAPI reader.</summary>
    /// <param name="code">The documented response key.</param>
    /// <returns>True for the 2XX range.</returns>
    internal static bool IsSuccessRange(string code) => code.Equals("2XX", StringComparison.OrdinalIgnoreCase);

    /// <summary>Classifies numeric successes and the successful range for result discriminants.</summary>
    /// <param name="code">The documented response key.</param>
    /// <returns>Whether a matching response represents a documented success.</returns>
    internal static bool IsSuccess(string code) =>
        IsSuccessRange(code) || TryStatusCode(code, out var value) && value is >= 200 and < 300;

    /// <summary>Projects response contracts for result types, status dispatch and schema selection without modifying the IR.</summary>
    /// <remarks>Exact matches precede the range irrespective of declaration order. A schema cannot override a protocol-level prohibition on content.</remarks>
    /// <param name="operation">The endpoint that owns the response declarations.</param>
    /// <param name="includeOther">Whether to retain existing non-numeric declarations in the public result union.</param>
    /// <returns>Exact variants and, when declared, the remaining successful range.</returns>
    internal static IEnumerable<IrResponse> Variants(IrOperation operation, bool includeOther = false)
    {
        var head = operation.HttpMethod.Equals("HEAD", StringComparison.OrdinalIgnoreCase);
        IrResponse? range = null;
        foreach (var response in operation.Responses)
        {
            if (IsSuccessRange(response.StatusCode))
            {
                range = response;
                continue;
            }
            if (!TryStatusCode(response.StatusCode, out var status) && !includeOther)
                continue;
            yield return head || status is 204 or 205 or 304 ? WithoutBody(response, response.StatusCode) : response;
        }

        if (range == null)
            yield break;

        // The range's schema applies to the remaining statuses, except those that prohibit content.
        if (!head && range.Type != null)
            foreach (var code in new[] { "204", "205" })
                if (!operation.Responses.Any(response => response.StatusCode == code))
                    yield return WithoutBody(range, code);
        yield return head ? WithoutBody(range, range.StatusCode) : range;
    }

    /// <summary>Keeps status metadata without exposing or validating a forbidden payload.</summary>
    /// <param name="response">The original exact or range contract.</param>
    /// <param name="code">The status covered by the bodyless variant.</param>
    /// <returns>A projection with no consumable representation.</returns>
    private static IrResponse WithoutBody(IrResponse response, string code) =>
        new(response) { StatusCode = code, Type = null, ContentTypes = [], MediaTypes = [] };

    /// <summary>Retains the actual status for a range while keeping numeric branches literal.</summary>
    /// <param name="response">The status contract selected by the current branch.</param>
    /// <param name="status">The status returned by the native transport.</param>
    /// <returns>A numeric literal or a reference to the received status.</returns>
    internal static ExpressionNode ResultStatus(IrResponse response, ExpressionNode status) =>
        TryStatusCode(response.StatusCode, out var code) ? new LiteralExpressionNode(code, LiteralKind.Number) : status;

    /// <summary>Preserves the result union when TypeScript cannot narrow a range check to its remaining numeric literals.</summary>
    /// <param name="response">The status contract selected by the current branch.</param>
    /// <param name="result">The result built after matching an exact code or the remaining range.</param>
    /// <param name="typeName">The operation's public result type.</param>
    /// <returns>The original literal result or its range-specific assertion.</returns>
    internal static ExpressionNode Result(IrResponse response, ExpressionNode result, string typeName) =>
        IsSuccessRange(response.StatusCode)
            ? new CastExpressionNode(new SimpleTypeNode(new IdentifierNode(typeName)), result, useAsOperator: true)
            : result;

    /// <summary>Matches range-specific decoders only when no explicit declaration takes precedence.</summary>
    /// <param name="operation">The endpoint whose exact statuses reserve their own representations.</param>
    /// <param name="status">The actual HTTP status.</param>
    /// <param name="code">The numeric or 2XX response key.</param>
    /// <returns>The decoder selection condition before any response branch returns.</returns>
    internal static ExpressionNode MatchRepresentation(IrOperation operation, ExpressionNode status, string code)
    {
        var match = TypeScriptResponseMedia.StatusMatches(status, code);
        if (!IsSuccessRange(code))
            return match;
        var reserved = ExactStatuses(operation.Responses).Where(value => value is >= 200 and < 300)
            .Append(204).Append(205).Distinct().Order().ToArray();
        return new BinaryExpressionNode(match, BinaryOperator.LogicalAnd,
            new UnaryExpressionNode(UnaryOperator.LogicalNot, MatchesAnyStatus(status, reserved)));
    }

    /// <summary>Decodes declared responses and preserves HTTP failures without a matching representation.</summary>
    /// <remarks>An unreadable failure body cannot confirm a status-specific schema. Successful payloads and cancellation retain their original errors.</remarks>
    /// <param name="operation">The operation whose documented statuses determine how the body is read.</param>
    /// <param name="response">The native Response expression from the fetch transport.</param>
    /// <param name="decoder">The existing JSON decoder, including the exact-number variant when enabled.</param>
    /// <param name="fallback">The generated check for a documented failure without a supported body.</param>
    /// <param name="signal">The effective abort signal passed to the Fetch implementation.</param>
    /// <param name="preserveFailureMetadata">Whether unavailable failure bodies leave status and headers accessible.</param>
    /// <param name="preserveParseErrors">Whether configured parse policy decisions must reach the result boundary.</param>
    /// <param name="diagnostics">Whether to report interrupted failure bodies before returning the original HTTP status.</param>
    /// <returns>A bodyless, text, binary or JSON expression selected from the response contract.</returns>
    internal static ExpressionNode ReadFetch(IrOperation operation, ExpressionNode response, ExpressionNode decoder,
        ExpressionNode? fallback, ExpressionNode signal, bool preserveFailureMetadata, bool preserveParseErrors = false, bool diagnostics = false)
    {
        var status = new MemberAccessExpressionNode(response, new IdentifierNode("status"));
        var text = new AwaitExpressionNode(Call(Member(response, "text")));
        var blob = new AwaitExpressionNode(Call(Member(response, "blob")));
        var buffer = new AwaitExpressionNode(Call(Member(response, "arrayBuffer")));
        var bytes = new CallExpressionNode(Id("Uint8Array"), [buffer], isNewExpression: true);
        decoder = TypeScriptRawBody.Select(operation, status, decoder, text, blob, bytes);

        var undocumentedFailure = UndocumentedFailure(operation, response, status);
        var isRawError = new BinaryExpressionNode(undocumentedFailure, BinaryOperator.LogicalAnd,
            new UnaryExpressionNode(UnaryOperator.LogicalNot, IsJsonResponse(response)));

        if (!preserveFailureMetadata)
            decoder = new ConditionalExpressionNode(isRawError, text, decoder);

        ExpressionNode skipBody = new BinaryExpressionNode(undocumentedFailure, BinaryOperator.LogicalAnd, IsMissingBody(response));
        ExpressionNode skipped = Id("undefined");
        if (preserveFailureMetadata)
        {
            skipBody = Or(Or(fallback, isRawError), skipBody);
            var cancel = new MemberAccessExpressionNode(Member(response, "body"), new IdentifierNode("cancel"), useOptionalChaining: true);
            skipped = new AwaitExpressionNode(Call(cancel));
        }
        decoder = new ConditionalExpressionNode(skipBody, skipped, decoder);

        var read = Read(operation, status, decoder);
        if (!preserveFailureMetadata || operation.HttpMethod.Equals("HEAD", StringComparison.OrdinalIgnoreCase))
            return read;

        var error = Id("error");
        var aborted = new MemberAccessExpressionNode(signal, new IdentifierNode("aborted"), useOptionalChaining: true);
        var objectError = new BinaryExpressionNode(
            new BinaryExpressionNode(new UnaryExpressionNode(UnaryOperator.TypeOf, error), BinaryOperator.Equal, Str("object")),
            BinaryOperator.LogicalAnd, new BinaryExpressionNode(error, BinaryOperator.NotEqual, new LiteralExpressionNode(null, LiteralKind.Null)));
        var name = Call(Member(Id("Reflect"), "get"), error, Str("name"));
        var abortError = new BinaryExpressionNode(objectError, BinaryOperator.LogicalAnd,
            new BinaryExpressionNode(name, BinaryOperator.Equal, Str("AbortError")));
        var propagate = Or(Member(response, "ok"), Or(aborted, abortError));
        if (preserveParseErrors)
            propagate = Or(propagate, Call(Id("isValioResponseParseFailure"), error));
        var onFailure = new List<StatementNode>
        {
            new IfStatementNode(propagate, new BlockNode([new ThrowStatementNode(error)]))
        };
        if (diagnostics)
            onFailure.Add(TypeScriptCallDiagnostics.Mark("failure", error));
        onFailure.Add(new ReturnStatementNode(Id("undefined")));
        var decode = new ArrowFunctionExpressionNode([], new BlockNode([
            new TryCatchStatementNode(new BlockNode([new ReturnStatementNode(read)]), [
                new CatchClauseNode(new BlockNode(onFailure), exceptionVariable: new IdentifierNode("error"))
            ])
        ]), isAsync: true);
        return new AwaitExpressionNode(Call(decode));
    }

    /// <summary>Declares when a documented failure has no usable representation.</summary>
    /// <param name="operation">The operation to check for typed error statuses.</param>
    /// <param name="response">The native Fetch response.</param>
    /// <param name="statements">The generated statements before response decoding.</param>
    /// <returns>The fallback condition local, or null when no exact failure can use it.</returns>
    internal static ExpressionNode? AddFetchFailureFallback(IrOperation operation, ExpressionNode response, List<StatementNode> statements)
        => AddFailureFallback(operation, Member(response, "status"), Call(Member(Member(response, "headers"), "get"), Str("content-type")),
            statements, IsMissingBody(response));

    /// <summary>Checks typed error statuses against media declared by the endpoint.</summary>
    /// <param name="operation">The checked operation contract.</param>
    /// <param name="status">The numeric status received by the transport.</param>
    /// <param name="contentType">The received Content-Type header value.</param>
    /// <param name="statements">The generated statements before decoding or validation.</param>
    /// <param name="isMissingBody">The additional transport-specific check for an absent body, when available.</param>
    /// <returns>The fallback condition local, or null when no exact failure can use it.</returns>
    internal static ExpressionNode? AddFailureFallback(IrOperation operation, ExpressionNode status, ExpressionNode contentType,
        List<StatementNode> statements, ExpressionNode? isMissingBody = null)
    {
        if (operation.HttpMethod.Equals("HEAD", StringComparison.OrdinalIgnoreCase))
            return null;

        var variants = operation.Responses.Where(UsesFailureFallback).ToArray();
        if (variants.Length == 0)
            return null;

        const string mediaTypeName = "responseMediaType";
        if (!TypeScriptResponseMedia.HasAlternatives(operation))
            statements.Add(new VariableDeclarationStatementNode(new IdentifierNode(mediaTypeName), type: null,
                initializer: TypeScriptResponseMedia.NormalizeContentType(contentType)));

        var selectMedia = new List<StatementNode>();
        var responsesByMedia = variants.GroupBy(variant => string.Join("\n", variant.ContentTypes
            .Select(TypeScriptRawBody.Media).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)));
        foreach (var group in responsesByMedia)
        {
            var groupStatuses = ExactStatuses(group).Order().ToArray();
            var media = new ArrayLiteralExpressionNode(group.Key.Split('\n').Select(value => (ExpressionNode)Str(value)).ToArray());
            selectMedia.Add(new IfStatementNode(MatchesAnyStatus(status, groupStatuses), new BlockNode([new ReturnStatementNode(media)])));
        }
        selectMedia.Add(new ReturnStatementNode(Id("undefined")));
        statements.Add(Local("declaredFailureMedia", Call(new ArrowFunctionExpressionNode([], new BlockNode(selectMedia)))));
        var allowedMedia = Id("declaredFailureMedia");
        statements.Add(Local("hasDeclaredFailureMedia", new BinaryExpressionNode(allowedMedia, BinaryOperator.NotEqual, Id("undefined"))));
        var includes = new MemberAccessExpressionNode(allowedMedia, new IdentifierNode("includes"), useOptionalChaining: true);
        statements.Add(Local("matchesFailureMedia", Call(includes, Id(mediaTypeName))));
        var unsupported = new UnaryExpressionNode(UnaryOperator.LogicalNot, Id("matchesFailureMedia"));
        if (isMissingBody is not null)
        {
            // Zero bytes are valid text and file representations, even on a documented HTTP error.
            if (variants.Any(variant => variant.ContentTypes.Any(name =>
                TypeScriptRawBody.Media(name) is "text/plain" or "application/octet-stream")))
            {
                var raw = Or(TypeScriptResponseMedia.Matches("text/plain"), TypeScriptResponseMedia.Matches("application/octet-stream"));
                isMissingBody = new BinaryExpressionNode(isMissingBody, BinaryOperator.LogicalAnd,
                    new UnaryExpressionNode(UnaryOperator.LogicalNot, raw));
            }
            statements.Add(Local("missingFailureBody", isMissingBody));
        }
        const string name = "unmatchedFailureBody";
        statements.Add(Local(name, new BinaryExpressionNode(Id("hasDeclaredFailureMedia"), BinaryOperator.LogicalAnd,
            Or(isMissingBody is null ? null : Id("missingFailureBody"), unsupported))));
        return Id(name);
    }

    /// <summary>Matches a response status only when its typed branch can be decoded.</summary>
    /// <param name="variant">The exact response contract.</param>
    /// <param name="status">The received status expression.</param>
    /// <param name="hasResponseData">The shared availability check, when failure metadata is enabled.</param>
    /// <returns>A condition for returning the typed result.</returns>
    internal static ExpressionNode MatchStatus(IrResponse variant, ExpressionNode status, ExpressionNode? hasResponseData)
    {
        var matches = TypeScriptResponseMedia.StatusMatches(status, variant.StatusCode);
        if (hasResponseData is null || !IsTypedHttpFailure(variant))
            return matches;

        return new BinaryExpressionNode(matches, BinaryOperator.LogicalAnd, hasResponseData);
    }

    /// <summary>Declares a shared availability check for the typed HTTP failure branches.</summary>
    /// <param name="operation">The checked operation contract.</param>
    /// <param name="data">The decoded body, which can explicitly contain JSON null.</param>
    /// <param name="statements">The generated statements before selecting a response variant.</param>
    /// <param name="preserveFailureMetadata">Whether unconfirmed failures fall back to metadata.</param>
    /// <returns>The shared local, or null when no branch needs it.</returns>
    internal static ExpressionNode? AddResponseDataAvailability(IrOperation operation, ExpressionNode data,
        List<StatementNode> statements, bool preserveFailureMetadata)
    {
        if (!preserveFailureMetadata || !Variants(operation).Any(IsTypedHttpFailure))
            return null;

        const string name = "hasResponseData";
        statements.Add(Local(name, new BinaryExpressionNode(data, BinaryOperator.NotEqual, Id("undefined"))));
        return Id(name);
    }

    /// <summary>Keeps the received status and headers when a decoded failure does not validate.</summary>
    /// <param name="variant">The response whose schema validation is being emitted.</param>
    /// <param name="body">The generated body expression, including any schema validation.</param>
    /// <returns>The validated body, or an unconfirmed body when a failure schema rejects it.</returns>
    internal static ExpressionNode ValidateFailure(IrResponse variant, ExpressionNode body) =>
        IsTypedHttpFailure(variant) ? TryReadFailure(body) : body;

    /// <summary>Keeps status-specific validation visible before constructing the result object.</summary>
    /// <param name="body">The raw or validated response body expression.</param>
    /// <param name="statements">The statements in the selected response branch.</param>
    /// <returns>The body expression or its named local after decoding and validation.</returns>
    internal static ExpressionNode BindResultBody(ExpressionNode body, List<StatementNode> statements)
    {
        if (body is IdentifierExpressionNode or MemberAccessExpressionNode or LiteralExpressionNode)
            return body;

        const string name = "resultBody";
        statements.Add(Local(name, body));
        return Id(name);
    }

    /// <summary>Keeps the received metadata if synchronous decoding of an HTTP failure rejects the body.</summary>
    /// <param name="status">The numeric status received by the transport.</param>
    /// <param name="body">The generated decoding expression.</param>
    /// <returns>The decoded body when available, preserving errors from non-failure decoding.</returns>
    internal static ExpressionNode DecodeFailure(ExpressionNode status, ExpressionNode body) =>
        Call(new ArrowFunctionExpressionNode([], DecodeFailureBlock(status, [new ReturnStatementNode(body)])));

    /// <summary>Decodes a response with named status checks shared by the Axios decoder and transformer.</summary>
    /// <param name="status">The numeric HTTP status, when supplied by the transport.</param>
    /// <param name="decode">The statements that decode and return the body.</param>
    /// <returns>The decoding block preserving exceptions from non-failure responses.</returns>
    internal static BlockNode DecodeFailureBlock(ExpressionNode status, IReadOnlyList<StatementNode> decode)
    {
        var observedStatus = Id("observedStatus");
        var numericStatus = Id("numericStatus");
        var numeric = new BinaryExpressionNode(Id("statusType"), BinaryOperator.Equal, Str("number"));
        var hasStatus = new BinaryExpressionNode(numericStatus, BinaryOperator.NotEqual, Id("undefined"));
        var clientError = new BinaryExpressionNode(numericStatus, BinaryOperator.GreaterThanOrEqual, new LiteralExpressionNode(400, LiteralKind.Number));
        var belowUpperBound = new BinaryExpressionNode(numericStatus, BinaryOperator.LessThan, new LiteralExpressionNode(600, LiteralKind.Number));
        var failure = new BinaryExpressionNode(new BinaryExpressionNode(hasStatus, BinaryOperator.LogicalAnd, clientError),
            BinaryOperator.LogicalAnd, belowUpperBound);
        var error = Id("error");
        return new BlockNode([
            Local("observedStatus", status),
            Local("statusType", new UnaryExpressionNode(UnaryOperator.TypeOf, observedStatus)),
            Local("isNumericStatus", numeric),
            Local("numericStatus", new ConditionalExpressionNode(Id("isNumericStatus"),
                observedStatus, Id("undefined"))),
            Local("isHttpFailure", failure),
            new TryCatchStatementNode(new BlockNode(decode), [new CatchClauseNode(new BlockNode([
                new IfStatementNode(Id("isHttpFailure"), new BlockNode([new ReturnStatementNode(Id("undefined"))])),
                new ThrowStatementNode(error)
            ]), exceptionVariable: new IdentifierNode("error"))])
        ]);
    }

    /// <summary>Decodes a confirmed HTTP failure without obscuring its transport metadata.</summary>
    /// <param name="body">The decoding or validation expression for the error body.</param>
    /// <returns>The body when decoded, or undefined when unavailable.</returns>
    private static ExpressionNode TryReadFailure(ExpressionNode body) =>
        Call(new ArrowFunctionExpressionNode([], new BlockNode([
            new TryCatchStatementNode(new BlockNode([new ReturnStatementNode(body)]), [
                new CatchClauseNode(new BlockNode([new ReturnStatementNode(Id("undefined"))]))
            ])
        ])));

    /// <summary>Allows a fallback for a typed error with declared media types.</summary>
    /// <param name="variant">The response contract to inspect.</param>
    /// <returns>True when the received media type can be checked against the declared types.</returns>
    private static bool UsesFailureFallback(IrResponse variant) =>
        IsTypedHttpFailure(variant) && variant.ContentTypes.Count > 0;

    /// <summary>Recognizes exact client-side or server-side errors with a typed response body.</summary>
    /// <param name="variant">The response contract to inspect.</param>
    /// <returns>True when the status-specific result requires decoded data.</returns>
    internal static bool IsTypedHttpFailure(IrResponse variant) => variant.Type is not null
        && TryStatusCode(variant.StatusCode, out var status) && status is >= 400 and < 600;

    /// <summary>Recognizes a response whose body is absent or advertised as zero bytes.</summary>
    /// <param name="response">The native Fetch response.</param>
    /// <returns>The body absence condition without consuming the stream.</returns>
    private static ExpressionNode IsMissingBody(ExpressionNode response) => Or(
        new BinaryExpressionNode(Member(response, "body"), BinaryOperator.Equal, new LiteralExpressionNode(null, LiteralKind.Null)),
        new BinaryExpressionNode(Call(Member(Member(response, "headers"), "get"), Str("content-length")),
            BinaryOperator.Equal, Str("0")));

    /// <summary>Checks the received media type, including problem details with a JSON suffix.</summary>
    /// <param name="response">The native Fetch response.</param>
    /// <returns>A case-insensitive test that tolerates media type parameters.</returns>
    private static ExpressionNode IsJsonResponse(ExpressionNode response)
    {
        var contentType = Call(Member(Member(response, "headers"), "get"), Str("content-type"));
        var headerValue = new BinaryExpressionNode(contentType, BinaryOperator.NullishCoalescing, Str(string.Empty));
        var jsonMedia = new CallExpressionNode(Id("RegExp"),
            [Str("^(application/json|text/json|[^/;]+/[^;]+[+]json)( *;| *$)"), Str("i")], isNewExpression: true);
        return Call(Member(jsonMedia, "test"), headerValue);
    }

    /// <summary>Recognizes an HTTP rejection that has no generated status-specific result branch.</summary>
    /// <param name="operation">The declared operation.</param>
    /// <param name="response">The native Fetch response.</param>
    /// <param name="status">Its received status.</param>
    /// <returns>A condition that leaves documented variants on their existing validation path.</returns>
    private static ExpressionNode UndocumentedFailure(IrOperation operation, ExpressionNode response, ExpressionNode status)
    {
        var notSuccessful = new UnaryExpressionNode(UnaryOperator.LogicalNot, Member(response, "ok"));
        var known = ExactStatuses(operation.Responses).Distinct()
            .Select(code => (ExpressionNode)new LiteralExpressionNode(code, LiteralKind.Number))
            .ToArray();
        if (known.Length == 0)
            return notSuccessful;

        var matches = Call(Member(new ArrayLiteralExpressionNode(known), "includes"), status);
        var undocumented = new UnaryExpressionNode(UnaryOperator.LogicalNot, matches);
        return new BinaryExpressionNode(notSuccessful, BinaryOperator.LogicalAnd, undocumented);
    }

    /// <summary>Creates an escaped literal for a Fetch header or media type.</summary>
    /// <param name="value">The value used in the generated TypeScript.</param>
    /// <returns>The string literal.</returns>
    private static LiteralExpressionNode Str(string value) => new(value, LiteralKind.String);

    /// <summary>Declares a named local in the generated transport.</summary>
    /// <param name="name">The local identifier.</param>
    /// <param name="value">The value computed by the declaration.</param>
    /// <returns>The generated constant declaration.</returns>
    private static VariableDeclarationStatementNode Local(string name, ExpressionNode value) =>
        new(new IdentifierNode(name), initializer: value);

    /// <summary>Compares a received status against a group of documented statuses.</summary>
    /// <param name="status">The numeric status reported by the transport.</param>
    /// <param name="statuses">The documented values that share one handling rule.</param>
    /// <returns>The membership check used by the generated client.</returns>
    private static ExpressionNode MatchesAnyStatus(ExpressionNode status, IReadOnlyList<int> statuses) =>
        Call(Member(new ArrayLiteralExpressionNode(statuses.Select(value => (ExpressionNode)new LiteralExpressionNode(value, LiteralKind.Number)).ToArray()),
            "includes"), status);

    /// <summary>Appends a match to an optional condition that has not yet received its first branch.</summary>
    /// <param name="condition">The existing condition, if any.</param>
    /// <param name="match">The alternative condition.</param>
    /// <returns>The combined condition.</returns>
    private static ExpressionNode Or(ExpressionNode? condition, ExpressionNode match) =>
        condition is null ? match : new BinaryExpressionNode(condition, BinaryOperator.LogicalOr, match);

    /// <summary>Skips decoding for HEAD, no-content statuses, and explicitly bodyless numeric or range variants.</summary>
    /// <param name="operation">The operation whose response contract determines decoding.</param>
    /// <param name="status">The received response status expression.</param>
    /// <param name="decoder">The body decoder expression, evaluated only when content is permitted.</param>
    /// <returns>The conditional decoded value, or undefined for HEAD.</returns>
    public static ExpressionNode Read(IrOperation operation, ExpressionNode status, ExpressionNode decoder)
    {
        var undefined = new IdentifierExpressionNode(new IdentifierNode("undefined"));
        if (string.Equals(operation.HttpMethod, "HEAD", StringComparison.OrdinalIgnoreCase))
            return undefined;

        var bodylessStatuses = new HashSet<int> { 204, 205, 304 };
        foreach (var response in Variants(operation))
        {
            if (response.Type == null && TryStatusCode(response.StatusCode, out var statusCode))
                bodylessStatuses.Add(statusCode);
        }

        ExpressionNode? condition = null;
        foreach (var statusCode in bodylessStatuses.Order())
        {
            var matches = new BinaryExpressionNode(status, BinaryOperator.Equal, new LiteralExpressionNode(statusCode, LiteralKind.Number));
            condition = condition == null ? matches : new BinaryExpressionNode(condition, BinaryOperator.LogicalOr, matches);
        }

        if (operation.Responses.Any(response => response.Type == null && IsSuccessRange(response.StatusCode)))
            condition = Or(condition, MatchRepresentation(operation, status, "2XX"));
        return new ConditionalExpressionNode(condition!, undefined, decoder);
    }
}
