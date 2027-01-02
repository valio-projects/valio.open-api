using System.Globalization;
using System.Text.Json;
using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.Ast.Nodes.Statements;
using ValIO.Core.Ast.Nodes.Types;
using ValIO.Core.IR;
using ValIO.Core.IR.Constraints;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Generators.CSharp.Ast.Nodes;

namespace ValIO.Generators.CSharp.Ast.Builders;

/// <summary>Projects wire constraints into model attributes and per-operation validation calls.</summary>
public partial class CSharpAstBuilder
{
    /// <summary>Keeps standalone model output independent of HTTP runtime support.</summary>
    /// <value>True when the same generation includes a client.</value>
    internal bool EmitClientValidationRules { get; init; } = true;

    /// <summary>Enables status-specific response header checks only when a declaration requires them.</summary>
    /// <param name="operation">The normalized operation with exact and family responses.</param>
    /// <returns>True when a successful or error status declares a required or typed header.</returns>
    private bool ValidateResponseHeaders(IrOperation operation) => _options.DetailedValidation &&
        operation.Responses.Any(response => response.Headers.Any(header => header.IsRequired || header.Type is not null));

    /// <summary>Builds a string or null literal without interpolating schema data into source.</summary>
    /// <param name="value">The original schema text, when supplied.</param>
    /// <returns>The typed literal node.</returns>
    private static LiteralExpressionNode ValidationString(string? value) =>
        new(value, value is null ? LiteralKind.Null : LiteralKind.String);

    /// <summary>Preserves nullability and constraints at each array or dictionary depth.</summary>
    /// <param name="type">The declared schema type before CLR projection.</param>
    /// <param name="required">Whether the outer value must be present.</param>
    /// <param name="constraints">Optional constraints declared directly on the parameter or member.</param>
    /// <param name="parameterDefault">An optional default stored separately on an operation parameter.</param>
    /// <param name="wireName">The original property or parameter name.</param>
    /// <param name="mediaType">The declared body or header media type.</param>
    /// <param name="statusCode">The response status selector, when relevant.</param>
    /// <returns>Constructor arguments for each rule, starting with the root value.</returns>
    private IEnumerable<IReadOnlyList<ExpressionNode>> ValidationRuleArguments(
        IrType type, bool required, IrPropertyConstraints? constraints, object? parameterDefault = null,
        string? wireName = null, string? mediaType = null, string? statusCode = null)
    {
        for (var depth = 0; ; depth++)
        {
            var nullable = false;
            while (type is IrNullableType or IrOptionalType)
            {
                constraints ??= type.Constraints;
                nullable |= type is IrNullableType;
                type = type is IrNullableType wrapped ? wrapped.InnerType : ((IrOptionalType)type).InnerType;
            }
            constraints ??= type.Constraints;
            var modelConstraints = type is IrModelReference model && ModelsByName.TryGetValue(model.ModelName, out var declaration)
                ? declaration.Constraints : null;
            constraints ??= modelConstraints;
            var nullOnly = type is IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Null };
            var format = (type as IrPrimitiveType)?.Format;
            var defaultValue = parameterDefault ?? constraints?.DefaultValue;
            var arguments = new List<ExpressionNode>
            {
                new LiteralExpressionNode(required, LiteralKind.Boolean),
                new LiteralExpressionNode(nullable || nullOnly, LiteralKind.Boolean),
                new LiteralExpressionNode(depth, LiteralKind.Number)
            };
            if (nullOnly)
                AddRuleArgument(arguments, "nullOnly", true);
            if (CSharpIrTypeMapper.IsJsonPrimitive(type))
                AddRuleArgument(arguments, "mixedPrimitive", true);
            AddRuleArgument(arguments, "minLength", constraints?.MinLength);
            AddRuleArgument(arguments, "maxLength", constraints?.MaxLength);
            AddRuleArgument(arguments, "pattern", constraints?.Pattern);
            AddRuleArgument(arguments, "min", constraints?.Min);
            AddRuleArgument(arguments, "max", constraints?.Max);
            AddRuleArgument(arguments, "exclusiveMin", constraints?.ExclusiveMin);
            AddRuleArgument(arguments, "exclusiveMax", constraints?.ExclusiveMax);
            AddRuleArgument(arguments, "multipleOf", constraints?.MultipleOf);
            AddRuleArgument(arguments, "minItems", constraints?.MinItems);
            AddRuleArgument(arguments, "maxItems", constraints?.MaxItems);
            if (constraints?.UniqueItems is { } unique)
                AddRuleArgument(arguments, "uniqueItems", unique ? 1 : 0);
            AddRuleArgument(arguments, "minProperties", constraints?.MinProperties ?? modelConstraints?.MinProperties);
            AddRuleArgument(arguments, "maxProperties", constraints?.MaxProperties ?? modelConstraints?.MaxProperties);
            AddRuleArgument(arguments, "format", format);
            if (defaultValue is not null || constraints?.IsExplicitNullDefault == true)
                AddRuleArgument(arguments, "defaultJson", JsonSerializer.Serialize(defaultValue));
            AddRuleArgument(arguments, "wireName", wireName);
            AddRuleArgument(arguments, "mediaType", mediaType);
            AddRuleArgument(arguments, "statusCode", statusCode);
            yield return arguments;

            if (type is IrArrayType array)
                type = array.ElementType;
            else if (type is IrDictionaryType dictionary)
                type = dictionary.ValueType;
            else
                yield break;
            required = true;
            constraints = null;
            parameterDefault = null;
            wireName = mediaType = statusCode = null;
        }
    }

    /// <summary>Omits missing keywords and emits exact decimal limits as invariant attribute strings.</summary>
    /// <param name="arguments">The destination constructor argument list.</param>
    /// <param name="name">The declaration's named parameter.</param>
    /// <param name="value">The retained keyword or null for absence.</param>
    /// <exception cref="NotSupportedException">The generator supplied an unsupported attribute argument type.</exception>
    private static void AddRuleArgument(List<ExpressionNode> arguments, string name, object? value)
    {
        if (value is null)
            return;
        var literal = value switch
        {
            bool flag => new LiteralExpressionNode(flag, LiteralKind.Boolean),
            int count => new LiteralExpressionNode(count, LiteralKind.Number),
            decimal number => ValidationString(number.ToString(CultureInfo.InvariantCulture)),
            string text => ValidationString(text),
            _ => throw new NotSupportedException($"Unsupported C# validation keyword '{name}'.")
        };
        arguments.Add(new NamedArgumentNode(new IdentifierNode(name), literal));
    }

    /// <summary>Names the operation's public contract outside its local parameter scope.</summary>
    /// <param name="operation">The normalized operation whose method owns these rules.</param>
    /// <returns>The nested class shared by ordinary and metadata calls.</returns>
    private static string RuleClass(IrOperation operation) => operation.MethodName + "Rules";

    /// <summary>References the same immutable field for all calls to this operation.</summary>
    /// <param name="operation">The operation declaring the nested class.</param>
    /// <param name="field">The collision-free name assigned to a wire location.</param>
    /// <returns>The expression used instead of allocating rules on each call.</returns>
    private static ExpressionNode RuleReference(IrOperation operation, string field) =>
        new MemberAccessExpressionNode(new IdentifierExpressionNode(new IdentifierNode(RuleClass(operation))),
            new IdentifierNode(field));

    /// <summary>Projects one typed parameter, body or response into reusable runtime metadata.</summary>
    /// <param name="name">The unique field name within one operation.</param>
    /// <param name="type">The underlying wire schema.</param>
    /// <param name="required">Whether omission is forbidden.</param>
    /// <param name="parameter">Optional parameter-level metadata.</param>
    /// <param name="wireName">The original response header name.</param>
    /// <param name="mediaType">The declared body or header media type.</param>
    /// <param name="statusCode">The original response status selector.</param>
    /// <returns>A read-only list ordered from container to innermost element.</returns>
    private FieldDeclarationNode RuleField(string name, IrType type, bool required, IrParameter? parameter = null,
        string? wireName = null, string? mediaType = null, string? statusCode = null)
    {
        var items = ValidationRuleArguments(type, required, parameter?.Constraints, parameter?.DefaultValue,
                parameter?.OriginalName ?? wireName, mediaType, statusCode)
            .Select(arguments => (ExpressionNode)new CallExpressionNode(
                new IdentifierExpressionNode(new IdentifierNode("ApiValidationRuleAttribute")),
                arguments, isNewExpression: true)).ToArray();
        return new FieldDeclarationNode(new IdentifierNode(name),
            new GenericTypeNode(new IdentifierNode("IReadOnlyList"), [BuildSimpleType("ApiValidationRuleAttribute")]),
            AccessModifier.Public, isReadOnly: true, isStatic: true,
            defaultValue: new CollectionExpressionNode(items),
            documentation: new CommentNode("Schema rules from the outer value to the innermost element.", CommentKind.Xml));
    }

    /// <summary>Publishes the schema of each input and response without duplicating live validation logic.</summary>
    /// <param name="operation">The operation with its final parameter names.</param>
    /// <returns>The static holder for reusable rules, including status-specific headers.</returns>
    private ClassDeclarationNode OperationRules(IrOperation operation)
    {
        var fields = new List<DeclarationNode>();
        foreach (var (group, parameters) in ParameterGroups(operation))
            foreach (var parameter in parameters)
                fields.Add(RuleField(group + "_" + parameter.Name.TrimStart('@'), parameter.Type,
                    group == "path" || parameter.IsRequired, parameter));
        if (operation.RequestBody is { } body)
            fields.Add(RuleField("RequestBody", body.Type, body.IsRequired, mediaType: body.ContentType));
        if (SelectSuccessResponse(GetSuccessResponses(operation)) is { Type: { } result } success)
            fields.Add(RuleField("SuccessBody", result, result is not IrOptionalType,
                mediaType: success.ContentTypes.Count == 1 ? success.ContentTypes[0] : null, statusCode: success.StatusCode));
        foreach (var (name, status, media, type) in NamedRepresentations(operation))
            if (type is not null && name != "SuccessBody")
                fields.Add(RuleField(name, type, type is not IrOptionalType, mediaType: media, statusCode: StatusSelector(status)));
        foreach (var (name, response, header) in NamedHeaders(operation))
            if (header.Type is { } type)
                fields.Add(RuleField(name, type, header.IsRequired, wireName: header.Name, mediaType: header.ContentType,
                    statusCode: response.StatusCode));
        return new ClassDeclarationNode(new IdentifierNode(RuleClass(operation)), isStatic: true, members: fields,
            documentation: new CommentNode("Declared wire rules for this operation.", CommentKind.Xml));
    }

    /// <summary>Enumerates the same locations for metadata generation and validation.</summary>
    /// <param name="operation">The operation with normalized parameters.</param>
    /// <returns>Parameters grouped by their wire locations.</returns>
    private static IEnumerable<(string Group, IReadOnlyList<IrParameter> Parameters)> ParameterGroups(IrOperation operation) =>
        [("path", operation.PathParameters), ("query", operation.QueryParameters), ("headers", operation.HeaderParameters)];

    /// <summary>Restores a normalized status selector from the runtime reader's integer dispatch key.</summary>
    /// <param name="status">An exact code or the negated first digit of a family.</param>
    /// <returns>The public exact or family status code.</returns>
    private static string StatusSelector(int status) =>
        status < 0 ? (-status).ToString(CultureInfo.InvariantCulture) + "XX" : status.ToString(CultureInfo.InvariantCulture);

    /// <summary>Distinguishes alternative media types sharing the same response status.</summary>
    /// <param name="operation">The normalized operation.</param>
    /// <returns>Each response representation with a stable C# identifier.</returns>
    private IEnumerable<(string Name, int Status, string? Media, IrType? Type)> NamedRepresentations(IrOperation operation)
    {
        var success = SelectSuccessResponse(GetSuccessResponses(operation));
        return MetadataRepresentations(operation).Select((entry, index) =>
            (success is not null && StatusSelector(entry.Status) == success.StatusCode && entry.Type == success.Type &&
                success.ContentTypes.DefaultIfEmpty("application/json").Any(media => NormalizeMetadataMediaType(media) == entry.MediaType)
                ? "SuccessBody"
                : FormattableString.Invariant($"Response{Math.Abs(entry.Status)}{(entry.Status < 0 ? "XX" : "")}_{index}"),
                entry.Status, entry.MediaType, entry.Type));
    }

    /// <summary>Allocates header indices without embedding arbitrary HTTP names into identifiers.</summary>
    /// <param name="operation">The normalized operation.</param>
    /// <returns>Each header with its enclosing status and unique field name.</returns>
    private static IEnumerable<(string Name, IrResponse Response, IrResponseHeader Header)> NamedHeaders(IrOperation operation) =>
        operation.Responses.SelectMany(response => response.Headers.Select(header => (response, header)))
            .Select((entry, index) => ("ResponseHeader" + index.ToString(CultureInfo.InvariantCulture), entry.response, entry.header));

    /// <summary>Erases nullable annotations that C# forbids on a typeof operand.</summary>
    /// <param name="type">The underlying OpenAPI type, including null-only schemas.</param>
    /// <returns>A legal runtime type operand for the generated validator.</returns>
    private TypeOfExpressionNode ValidationType(IrType type)
    {
        var target = BuildType(UnwrapNullableOrOptional(type));
        return new TypeOfExpressionNode(target is ValIO.Core.Ast.Nodes.Types.NullableTypeNode nullable
            ? nullable.InnerType : target);
    }

    /// <summary>Targets the validator allocated for just this invocation.</summary>
    /// <param name="local">The method's collision-safe name resolver.</param>
    /// <param name="method">The runtime method to invoke.</param>
    /// <param name="arguments">The AST arguments for this invocation.</param>
    /// <param name="result">The typed response for generic readers.</param>
    /// <returns>A call expression bound to the operation-local validator.</returns>
    private static CallExpressionNode ValidationCall(Func<string, string> local, string method,
        IReadOnlyList<ExpressionNode> arguments, TypeNode? result = null) =>
        new(new MemberAccessExpressionNode(new IdentifierExpressionNode(new IdentifierNode(local("validation"))),
            new IdentifierNode(method)), arguments, genericTypeArgument: result);

    /// <summary>Collects independent input failures before composing the URI or touching a stream.</summary>
    /// <param name="operation">The normalized operation with collision-free parameter names.</param>
    /// <param name="local">The method's collision-safe name resolver.</param>
    /// <returns>The context, checks in wire group order, and a single rejection point.</returns>
    private IEnumerable<StatementNode> BuildDetailedInputChecks(IrOperation operation, Func<string, string> local)
    {
        yield return new VariableDeclarationStatementNode(new IdentifierNode(local("validation")), BuildSimpleType("ApiValidation"),
            new CallExpressionNode(new IdentifierExpressionNode(new IdentifierNode("ApiValidation")), [
                ValidationString(operation.OriginalMethodName),
                new MemberAccessExpressionNode(new IdentifierExpressionNode(new IdentifierNode("this")),
                    new IdentifierNode("ValidationOptions"))
            ], isNewExpression: true));

        foreach (var (group, parameters) in ParameterGroups(operation))
        {
            foreach (var parameter in parameters)
                yield return new ExpressionStatementNode(ValidationCall(local, "Check", [
                    ValidationString("request." + group), ValidationString(parameter.OriginalName),
                    new IdentifierExpressionNode(new IdentifierNode(parameter.Name)),
                    ValidationType(parameter.Type),
                    RuleReference(operation, group + "_" + parameter.Name.TrimStart('@'))
                ]));
        }

        if (operation.RequestBody is { } body)
            yield return new ExpressionStatementNode(ValidationCall(local, "Check", [
                ValidationString("request.body"), ValidationString(null),
                new IdentifierExpressionNode(new IdentifierNode("request")),
                ValidationType(body.Type),
                RuleReference(operation, "RequestBody"),
                ValidationString(body.ContentType is null ? null : NormalizeMetadataMediaType(body.ContentType))
            ]));
        yield return new ExpressionStatementNode(ValidationCall(local, "ThrowIfInvalid", []));

        if (ValidateResponseHeaders(operation))
        {
            // An explicit declaration with no required headers overrides a status family.
            foreach (var response in operation.Responses)
                yield return new ExpressionStatementNode(ValidationCall(local, "ExpectHeaders", [
                    ValidationString(response.StatusCode),
                    .. response.Headers.Where(header => header.IsRequired).Select(header => ValidationString(header.Name))
                ]));
            foreach (var (field, response, header) in NamedHeaders(operation))
                if (header.Type is { } type)
                    yield return new ExpressionStatementNode(ValidationCall(local, "ExpectHeaderValue", [
                        ValidationString(response.StatusCode), ValidationString(header.Name), ValidationType(type),
                        RuleReference(operation, field)
                    ]));
        }
    }
}
