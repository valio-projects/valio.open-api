using ValIO.Core.Ast.Builders;
using System.Collections.Immutable;
using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Statements;
using ValIO.Core.Interfaces;
using ValIO.Core.IR;
using ValIO.Core.IR.Types;
using ValIO.Core.Models;
using ValIO.Generators.TypeScript.Ast.JsDoc;
using ValIO.Generators.TypeScript.Ast.Nodes;
using ValIO.Generators.TypeScript.Options;
using ValIO.Generators.TypeScript.Validation;

namespace ValIO.Generators.TypeScript.Ast.Builders;

/// <summary>
/// Builds the shared route, query and header validators used by the selected transports.
/// </summary>
public sealed class TypeScriptParamsSchemasAstBuilder : AstBuilderBase
{
    /// <summary>Converts operation names to TypeScript symbols and relative paths.</summary>
    private readonly INamingConverter _namingConverter;
    /// <summary>Builds schema expressions for the chosen runtime library.</summary>
    private readonly IClientValidationStrategy _validation;
    /// <summary>Selects shared UUID imports when the schema needs them.</summary>
    private readonly string _uuidFormat;
    /// <summary>Creates a TypeScriptParamsSchemasAstBuilder for one finalized IR document.</summary>
    /// <param name="documentContext">The shared immutable indexes of the finalized IR document.</param>
    /// <param name="namingConverter">The generated identifier naming policy.</param>
    /// <param name="validation">The configured runtime validation strategy.</param>
    /// <param name="uuidFormat">The configured UUID format policy.</param>
    /// <exception cref="ArgumentNullException">A required context or collaborator is null.</exception>
    internal TypeScriptParamsSchemasAstBuilder(IrDocumentContext documentContext,
        INamingConverter namingConverter, IClientValidationStrategy validation, string? uuidFormat = null)
        : base(documentContext)
    {
        _namingConverter = namingConverter ?? throw new ArgumentNullException(nameof(namingConverter));
        _validation = validation ?? throw new ArgumentNullException(nameof(validation));
        _uuidFormat = TypeScriptOptionIds.UuidFormat.Resolve(uuidFormat);
    }

    /// <summary>Names the shared route parameter schema.</summary>
    /// <param name="operationName">The operation identifier.</param>
    /// <returns>The exported constant name.</returns>
    public string RouteParamsSchemaName(string operationName)
        => $"{_namingConverter.ToPascalCase(operationName)}RouteParamsSchema";

    /// <summary>Names the shared query parameter schema.</summary>
    /// <param name="operationName">The operation identifier.</param>
    /// <returns>The exported constant name.</returns>
    public string QueryParamsSchemaName(string operationName)
        => $"{_namingConverter.ToPascalCase(operationName)}QueryParamsSchema";

    /// <summary>Lists only the runtime exports needed by the operation's validation statements.</summary>
    /// <param name="operation">The operation declaring the parameter groups.</param>
    /// <param name="opName">The PascalCase operation name used by all transports.</param>
    /// <returns>Named imports from the sibling parameter schema module.</returns>
    internal static IReadOnlyList<IdentifierNode> SchemaNames(IrOperation operation, string opName)
    {
        var names = new List<IdentifierNode>();
        if (operation.PathParameters.Count > 0)
            names.Add(new IdentifierNode($"{opName}RouteParamsSchema"));
        if (operation.QueryParameters.Count > 0)
            names.Add(new IdentifierNode($"{opName}QueryParamsSchema"));
        if (operation.HeaderParameters.Count > 0)
            names.Add(new IdentifierNode($"validate{opName}Headers"));
        return names;
    }

    /// <summary>Checks declared header parameters before a transport converts their values to strings.</summary>
    /// <param name="opName">The PascalCase operation name.</param>
    /// <param name="headers">The flat parameter object or nested headers group.</param>
    /// <returns>A call to the operation's shared header validator.</returns>
    internal static StatementNode ValidateHeaders(string opName, ExpressionNode headers) =>
        new ExpressionStatementNode(ValidationAst.Call(ValidationAst.Id($"validate{opName}Headers"), headers));

    /// <summary>Builds the parameter validators and imports the constants they reference.</summary>
    /// <param name="operation">The operation whose input is validated.</param>
    /// <param name="fileOrganization">The configured output directories and grouping.</param>
    /// <returns>The schema source file, or <see langword="null"/> when no parameter schemas are generated.</returns>
    public SourceFileNode? BuildParamsSchemasSourceFile(IrOperation operation, FileOrganization? fileOrganization)
    {
        if (!_validation.IsEnabled)
            return null;

        var hasRoute = operation.PathParameters.Count > 0;
        var hasQuery = operation.QueryParameters.Count > 0;
        var hasHeaders = operation.HeaderParameters.Count > 0;
        var bodyType = _validation.DetailedValidation && operation.RequestBody is { } body && ValidationTypes.IsValidatable(body.Type)
            ? body.Type : null;
        if (!hasRoute && !hasQuery && !hasHeaders && bodyType == null)
            return null;


        // A single group has only the flat {Op}Params interface.
        var useFlatOnly = TypeScriptParameterModel.Create(operation).IsFlat;
        var opPascal = _namingConverter.ToPascalCase(operation.MethodName);

        var annotatedInterfaces = new SortedSet<string>(StringComparer.Ordinal);

        // Resolves the annotation for a schema validating interface `interfaceName`; records the
        // interface for a type-only import only when the validator actually annotates the const.
        TypeNode? Annotate(string interfaceName)
        {
            var annotation = _validation.SchemaTypeAnnotation(interfaceName);
            if (annotation != null)
                annotatedInterfaces.Add(interfaceName);
            return annotation;
        }

        var constraintConstNames = new List<string>();
        var declarations = new List<DeclarationNode>();
        void AddSchema(string name, IReadOnlyList<IrParameter> parameters, string summary, string interfaceName, string constName)
        {
            var declaration = BuildParamsSchemaDeclaration(name, parameters, summary, Annotate(interfaceName),
                _validation.UsesConstraintConstants ? constName : null);
            declarations.Add(declaration);
            if (TypeScriptIdentifierUsage.References(declaration, constName))
                constraintConstNames.Add(constName);
        }

        if (hasRoute)
        {
            var routeInterface = useFlatOnly ? $"{opPascal}Params" : $"{opPascal}RouteParams";
            AddSchema(RouteParamsSchemaName(operation.MethodName), operation.PathParameters,
                "Route (path) parameter validation schema.", routeInterface, $"{opPascal}RouteParamsConstraints");
        }
        if (hasQuery)
        {
            var queryInterface = useFlatOnly ? $"{opPascal}Params" : $"{opPascal}QueryParams";
            AddSchema(QueryParamsSchemaName(operation.MethodName), operation.QueryParameters,
                "Query parameter validation schema.", queryInterface, $"{opPascal}QueryParamsConstraints");
        }

        if (hasHeaders)
        {
            var headerInterface = useFlatOnly ? $"{opPascal}Params" : $"{opPascal}HeaderParams";
            annotatedInterfaces.Add(headerInterface);
            declarations.AddRange(TypeScriptHeaderValidation.Build(operation, opPascal, headerInterface, _validation));
            var headerRules = $"{opPascal}HeaderParamsConstraints";
            if (declarations.Any(declaration => TypeScriptIdentifierUsage.References(declaration, headerRules)))
                constraintConstNames.Add(headerRules);
        }

        var paramTypes = operation.PathParameters.Concat(operation.QueryParameters).Concat(operation.HeaderParameters)
            .Select(p => p.Constraints == null ? p.Type : p.Type.WithConstraints(p.Constraints)).ToList();
        if (_validation.DetailedValidation)
        {
            annotatedInterfaces.Add($"{opPascal}Params");
            declarations.Add(TypeScriptClientValidation.Preflight(_validation, operation, opPascal));
            if (bodyType != null && ValidationTypes.NeedsConstructedSchema(bodyType))
                paramTypes.Add(bodyType);
        }
        var fileBase = _namingConverter.ToCamelCase(operation.OriginalMethodName);
        var imports = BuildImports(paramTypes, fileOrganization, annotatedInterfaces, fileBase, constraintConstNames,
            hasGroupSchemas: hasQuery || hasRoute, bodyModel: bodyType as IrModelReference);
        if (hasHeaders || _validation.DetailedValidation)
        {
            if (_validation.DetailedValidation)
            {
                var helpers = new List<string>();
                if (hasRoute || hasQuery || bodyType != null)
                    helpers.Add("validateValio");
                if (hasHeaders)
                    helpers.Add("validateValioHeaders");
                imports.Add(TypeScriptClientValidation.Import(fileOrganization, helpers.ToArray()));
            }
            foreach (var import in _validation.RuntimeImports([], hasParams: true, hasNamedSchemaParse: false))
                if (!imports.Any(existing => existing.From == import.From && !existing.IsTypeOnly))
                    imports.Add(import);
        }
        return new SourceFileNode(
            imports: imports,
            declarations: declarations,
            fileDocumentation: TypeScriptDoc.FileHeader(
                $"{fileBase}.params.schema.ts",
                $"{fileBase}.params.schema",
                hasHeaders || _validation.DetailedValidation ? $"Parameter validation for {operation.MethodName}."
                    : $"Route/query parameter validation schemas for {operation.MethodName}."));
    }

    /// <summary>Builds an exported <c>export const {schemaName}[: annotation] = {schema};</c> declaration.</summary>
    /// <param name="schemaName">The schema constant name (e.g. <c>{Op}QueryParamsSchema</c>).</param>
    /// <param name="parameters">The parameters whose object schema is the initializer.</param>
    /// <param name="summary">The JSDoc summary for the declaration.</param>
    /// <param name="annotation">The optional typed annotation (e.g. <c>ZodSchema&lt;{Op}QueryParams&gt;</c>), or <see langword="null"/>.</param>
    /// <param name="constraintsRefPrefix">The optional name of the constants object for the validation rules.</param>
    /// <returns>The variable declaration node.</returns>
    private VariableDeclarationNode BuildParamsSchemaDeclaration(string schemaName, IReadOnlyList<IrParameter> parameters, string summary, TypeNode? annotation, string? constraintsRefPrefix = null)
        => new VariableDeclarationNode(
            name: new IdentifierNode(schemaName),
            declarationKind: VariableDeclarationKind.Const,
            type: annotation,
            initializer: _validation.BuildParamsSchema(parameters, constraintsRefPrefix),
            documentation: new CommentNode(summary, CommentKind.JSDoc),
            isExported: true);

    /// <summary>Imports schema dependencies, parameter interfaces and shared validation constants.</summary>
    /// <param name="paramTypes">The route, query and header parameter types.</param>
    /// <param name="fileOrganization">The generated directory layout.</param>
    /// <param name="annotatedInterfaces">The interfaces referenced by generated type annotations.</param>
    /// <param name="fileBase">The operation's file name stem.</param>
    /// <param name="constraintConstNames">The constraint constants used by parameter schemas.</param>
    /// <param name="hasGroupSchemas">Whether schema annotations can reference validator types.</param>
    /// <param name="bodyModel">The preflight's model schema when the body is a named reference.</param>
    /// <returns>Imports required by the schema declarations.</returns>
    private List<ImportNode> BuildImports(
        IReadOnlyList<IrType> paramTypes,
        FileOrganization? fileOrganization,
        SortedSet<string> annotatedInterfaces,
        string fileBase,
        List<string> constraintConstNames,
        bool hasGroupSchemas,
        IrModelReference? bodyModel)
    {
        var imports = new List<ImportNode>();
        imports.AddRange(_validation.SchemaDefinitionImports(paramTypes)
            .Where(import => hasGroupSchemas || !import.IsTypeOnly));

        // Runtime import of the constraint constants object(s) referenced by the schema (Zod: e.g.
        // `.min({Op}QueryParamsConstraints.limit.min)`). Value import (not type-only), sibling ./{op}.params.
        if (constraintConstNames.Count > 0)
        {
            imports.Add(new ImportNode(
                items: constraintConstNames.Select(n => new IdentifierNode(n)).ToImmutableList(),
                from: $"./{fileBase}.params",
                kind: ImportKind.Named));
        }

        // Type-only import of the params interface(s) the schema consts are annotated against.
        // The params interface file is a sibling of this schema file: ./{op}.params.ts.
        if (annotatedInterfaces.Count > 0)
        {
            imports.Add(new ImportNode(
                items: annotatedInterfaces.Select(n => new IdentifierNode(n)).ToImmutableList(),
                from: $"./{fileBase}.params",
                kind: ImportKind.Named,
                isTypeOnly: true));
        }

        // Model schemas and the shared formats.ts are co-located under modelsPath; this params-schema
        // file sits at {clientsPath}/{op}/ → two levels up to the output root, then into modelsPath.
        var modelsPath = fileOrganization?.ModelsPath ?? "models";
        var separateModels = fileOrganization?.SeparateModels ?? true;

        // Shared UUID constant (uuidFormat = regex): a parameter schema rendered as `.regex(UUID_REGEX)` /
        // `pattern: UUID_PATTERN` must import the constant from the shared {modelsPath}/formats.ts file.
        if (_validation.UuidConstName != null
            && _uuidFormat == TypeScriptOptionIds.UuidFormat.Regex
            && paramTypes.Any(UuidFormatSupport.ContainsUuid))
        {
            imports.Add(new ImportNode(
                items: ImmutableList.Create(new IdentifierNode(_validation.UuidConstName)),
                from: $"../../{modelsPath}/{TypeScriptOptionIds.UuidFormat.ConstFileName}",
                kind: ImportKind.Named));
        }
        var modelNames = new HashSet<string>(StringComparer.Ordinal);
        if (bodyModel != null)
            modelNames.Add(bodyModel.ModelName);
        foreach (var type in paramTypes)
            ValidationTypes.CollectModelSchemaNames(type, modelNames);

        foreach (var modelName in modelNames.OrderBy(n => n, StringComparer.Ordinal))
        {
            var modelFile = _namingConverter.ToCamelCase(OriginalNameMap.GetTypeOriginalName(DocumentContext, modelName));
            var from = separateModels
                ? $"../../{modelsPath}/{modelFile}/{modelFile}.schema"
                : $"../../{modelsPath}/{modelFile}.schema";
            imports.Add(new ImportNode(
                items: ImmutableList.Create(new IdentifierNode($"{modelName}Schema")),
                from: from,
                kind: ImportKind.Named));
        }

        return imports;
    }
}
