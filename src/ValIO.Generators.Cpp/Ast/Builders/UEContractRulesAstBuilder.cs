using System.Globalization;
using System.Text.Json;
using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.Ast.Nodes.Statements;
using ValIO.Core.Ast.Nodes.Types;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Generators.Cpp.Ast.Nodes;
using ValIO.Generators.Cpp.Ast.Nodes.UE;
using ValIO.Generators.Cpp.Ast.Nodes.UE.Specifiers;
using ValIO.Generators.Cpp.Models;
using ValIO.Generators.Cpp.Services;

namespace ValIO.Generators.Cpp.Ast.Builders;

/// <summary>Produces a dependency-light constants header and a separate, optional-to-include Blueprint facade.</summary>
/// <remarks>
/// Both runtime guards and Blueprint data use the same named native constants. The model headers never
/// include a Blueprint library, a generated model, or a request from the rules layer.
/// </remarks>
/// <param name="mapper">The resolved declarations and their constant bindings.</param>
/// <param name="naming">The naming rules used by generated enum includes.</param>
/// <param name="options">The target export macro, category and header suffix.</param>
internal sealed class UEContractRulesAstBuilder(UETypeMapper mapper, UENamingConvention naming, CppGenerationOptions options)
{
    /// <summary>Identifies a C++ constant and its optional projection onto the Blueprint rule record.</summary>
    /// <param name="Suffix">Constant name relative to the owning field.</param>
    /// <param name="Value">The validated initializer.</param>
    /// <param name="Setter">The native setter for the reflected rule, if needed.</param>
    /// <param name="Property">The reflected target for direct assignments.</param>
    /// <param name="Type">The exact native type or auto when inferred from a typed initializer.</param>
    private sealed record Constant(string Suffix, ExpressionNode Value, string? Setter = null,
        string? Property = null, string Type = "auto");

    /// <summary>Gets the bound schema index used throughout this emission.</summary>
    /// <value>The active document's source and generated names.</value>
    private UEContractRules Rules => mapper.Rules;

    /// <summary>Builds native and reflected sources only when the document contains exported annotations.</summary>
    /// <returns>Module-relative paths and their complete, typed syntax trees.</returns>
    internal IReadOnlyDictionary<string, AstNode> Build()
    {
        var files = new Dictionary<string, AstNode>(StringComparer.Ordinal);
        if (Rules.SharedModels.Count != 0 || Rules.HeaderReaders.Count != 0) AddDecoders(files);
        if (Rules.Header is not { } header)
            return files;

        var members = new List<DeclarationNode>();
        var dependencies = new SortedSet<string>(StringComparer.Ordinal);
        var getters = new List<AstNode>();
        var implementations = new List<AstNode>();
        var library = Rules.Stem + "Library";
        var className = new IdentifierNode("U" + library);
        foreach (var field in Rules.Fields)
        {
            var constants = Constants(field, dependencies).ToArray();
            foreach (var constant in constants)
                members.Add(Declare(field, constant));

            var method = new IdentifierNode("Get" + field.Symbol + "Rules");
            var specifiers = new UFunctionSpecifiers
            {
                BlueprintPure = true,
                Category = options.BlueprintCategory + "|Rules",
                Meta = new Dictionary<string, string> { ["DisplayName"] = "Get " + field.Symbol.Replace('_', ' ') + " Rules" }
            };
            getters.Add(new UFunctionDeclarationNode(method, Named("FValIOFieldRules"),
                specifiers: specifiers, isStatic: true));
            implementations.Add(new CppMethodImplementationNode(className, method, Named("FValIOFieldRules"), [],
                GetterBody(field, constants)));
            if (constants.Any(entry => entry.Suffix == nameof(UEFieldRule.DefaultJson)))
                AddDefaultGetter(field, constants, className, method, getters, implementations);
        }

        var includes = new List<CppIncludeDirectiveNode> { new("CoreMinimal.h") };
        includes.AddRange(dependencies.Select(path => new CppIncludeDirectiveNode(path)));
        var native = new StructDeclarationNode(new IdentifierNode("F" + Rules.Stem), members: members);
        files.Add("Public/" + header, new CppHeaderFileNode(Rules.Stem + ".h",
            includes: includes, declarations: [native]));

        var blueprint = new UClassDeclarationNode(className, apiMacro: options.ModuleApiMacro,
            baseTypes: [Named("UBlueprintFunctionLibrary")], publicMembers: getters);
        files.Add($"Public/Rules/{library}.h", new CppHeaderFileNode(library + ".h",
            includes: [new("CoreMinimal.h"), new("Kismet/BlueprintFunctionLibrary.h"),
                new("Validation/ValIOFieldRules.h"), .. includes.Skip(1), new(library + options.GeneratedHeaderSuffix)],
            declarations: [blueprint]));
        files.Add($"Private/Rules/{library}.cpp", new CppSourceFileNode(library + ".cpp",
            includes: [new($"Rules/{library}.h"), new(header)],
            sections: [new CppSourceSection(members: implementations)]));
        return files;
    }

    /// <summary>Compiles each cross-operation DTO decoder once, outside reflected classes and public headers.</summary>
    /// <param name="files">The generated sources indexed by their module-relative paths.</param>
    private void AddDecoders(Dictionary<string, AstNode> files)
    {
        var stem = Rules.Stem + "Decoders";
        var validation = new UEValidationAstBuilder(mapper, naming, stem);
        var declarations = new List<AstNode>();
        var definitions = new List<AstNode>();
        var forwards = new List<CppForwardDeclarationNode>
        {
            new(CppForwardDeclarationKind.Struct, new IdentifierNode("FValIOResponse"))
        };
        var includes = new List<CppIncludeDirectiveNode>
        {
            new(Rules.DecoderHeader), new(options.ValIOResponseIncludePath),
            new("Serialization/ValIOJsonSerializer.h"), new("Serialization/ValIOTemporal.h"),
            new("Dom/JsonObject.h"), new("Dom/JsonValue.h"), new("Misc/Guid.h")
        };
        if (Rules.Header is { } header) includes.Add(new(header));
        foreach (var (name, headerContract) in Rules.HeaderReaders)
        {
            var function = validation.BuildHeaderReader(name, headerContract);
            declarations.Add(new CppFreeFunctionNode(function.Name, function.ReturnType, function.Parameters, isDeclarationOnly: true));
            definitions.Add(function);
        }
        foreach (var (name, reference) in Rules.SharedModels)
        {
            var model = mapper.DocumentContext.ModelsByName[name];
            var function = validation.BuildDecoder(Rules.Decoder(name), model, mapper.MapType(reference), null);
            forwards.Add(new(CppForwardDeclarationKind.Struct, new IdentifierNode(naming.StructName(name))));
            includes.Add(new(naming.ModelIncludePath(reference.OriginalModelName)));
            declarations.Add(new CppFreeFunctionNode(function.Name, function.ReturnType, function.Parameters, isDeclarationOnly: true));
            definitions.Add(function);
        }

        if (validation.UsesPattern)
        {
            includes.Add(new("Internationalization/Internationalization.h"));
            includes.Add(new("Internationalization/Regex.h"));
        }
        files.Add("Private/" + Rules.DecoderHeader, new CppHeaderFileNode(stem + ".h",
            includes: [new("CoreMinimal.h")], forwardDeclarations: forwards, declarations: declarations));
        files.Add($"Private/Rules/{stem}.cpp", new CppSourceFileNode(stem + ".cpp", includes: includes,
            sections: [new("Schema alternatives", wrapInAnonymousNamespace: true, validation.Matchers),
                new("Shared response decoders", wrapInAnonymousNamespace: false, definitions)]));
    }

    /// <summary>Exposes a typed output pin for a native default, or its full JSON value for nested or nullable data.</summary>
    /// <param name="field">The named field whose default is available.</param>
    /// <param name="constants">The constants emitted by the native header.</param>
    /// <param name="className">The generated library identifier.</param>
    /// <param name="rulesGetter">The getter used when the default is represented by a JSON value.</param>
    /// <param name="declarations">Reflected method declarations.</param>
    /// <param name="definitions">Definitions in the generated implementation file.</param>
    private void AddDefaultGetter(UEContractField field, IReadOnlyList<Constant> constants, IdentifierNode className,
        IdentifierNode rulesGetter, List<AstNode> declarations, List<AstNode> definitions)
    {
        var method = new IdentifierNode("Get" + field.Symbol + "DefaultValue");
        var specifiers = new UFunctionSpecifiers
        {
            BlueprintPure = true,
            Category = options.BlueprintCategory + "|Defaults",
            Meta = new Dictionary<string, string> { ["DisplayName"] = "Get " + field.Symbol.Replace('_', ' ') + " Default" }
        };
        TypeNode type;
        ExpressionNode value;
        if (constants.Any(entry => entry.Suffix == nameof(UEFieldRule.DefaultValue)))
        {
            type = mapper.MapType(field.Type);
            value = Rules.Member(field, nameof(UEFieldRule.DefaultValue));
            if (UETypeMapper.IsUInt64(field.Type))
            {
                var factory = new MemberAccessExpressionNode(new IdentifierExpressionNode(new("FValIOJsonValue")),
                    new IdentifierNode("FromUInt64"), useScopeOperator: true);
                value = new CallExpressionNode(factory, [value]);
            }
        }
        else
        {
            type = Named("FValIOJsonValue");
            var rules = new CallExpressionNode(new IdentifierExpressionNode(rulesGetter), []);
            value = new MemberAccessExpressionNode(rules, new IdentifierNode("DefaultValue"));
        }
        declarations.Add(new UFunctionDeclarationNode(method, type, specifiers: specifiers, isStatic: true));
        definitions.Add(new CppMethodImplementationNode(className, method, type, [],
            new BlockNode([new ReturnStatementNode(value)])));
    }

    /// <summary>Builds one public static constexpr member using the same node as standard C++ constants.</summary>
    /// <param name="field">The field or operation location owning the value.</param>
    /// <param name="constant">The typed initializer and name.</param>
    /// <returns>A class-level declaration with no dynamic initialization or storage duplication per object.</returns>
    private static FieldDeclarationNode Declare(UEContractField field, Constant constant) =>
        new(new IdentifierNode($"{field.Symbol}_{constant.Suffix}"), Named(constant.Type), AccessModifier.Public,
            isStatic: true, isReadOnly: true, defaultValue: constant.Value,
            metadata: new Dictionary<string, object> { ["cpp.constexpr"] = true });

    /// <summary>Materializes Blueprint properties on demand without lookup by string or reflection scans.</summary>
    /// <param name="field">The rule being returned.</param>
    /// <param name="constants">Its candidate native and reflected constants.</param>
    /// <returns>A function body using named references for every initialized member.</returns>
    private BlockNode GetterBody(UEContractField field, IReadOnlyList<Constant> constants)
    {
        var result = new IdentifierNode("Result");
        var statements = new List<StatementNode> { new VariableDeclarationStatementNode(result, Named("FValIOFieldRules")) };
        foreach (var constant in constants)
        {
            if (constant.Setter is null && constant.Property is null)
                continue;
            var target = new MemberAccessExpressionNode(new IdentifierExpressionNode(result),
                new IdentifierNode(constant.Setter ?? constant.Property!));
            var value = Rules.Member(field, constant.Suffix);
            ExpressionNode expression = constant.Setter is null
                ? new BinaryExpressionNode(target, BinaryOperator.Assign, value, isAssignment: true)
                : new CallExpressionNode(target, [value]);
            statements.Add(new ExpressionStatementNode(expression));
        }
        statements.Add(new ReturnStatementNode(new IdentifierExpressionNode(result)));
        return new BlockNode(statements);
    }

    /// <summary>Enumerates annotation values, keeping explicit false, zero, empty and JSON null defaults.</summary>
    /// <param name="field">The selected annotation group.</param>
    /// <param name="dependencies">Native enum headers used by typed default expressions.</param>
    /// <returns>Only annotations actually present in the schema, plus field identity and presence flags.</returns>
    private IEnumerable<Constant> Constants(UEContractField field, SortedSet<string> dependencies)
    {
        var rules = field.Constraints;
        yield return new Constant("Name", Text(field.WireName), Property: "Name");
        yield return new Constant("Required", Boolean(field.Required), Property: "bRequired");
        yield return new Constant("Nullable", Boolean(UETypeMapper.IsNullable(field.Type)), Property: "bNullable");
        if (!string.IsNullOrEmpty(field.Format))
            yield return new Constant("Format", Text(field.Format), Property: "Format");
        if (UETypeMapper.ValueType(field.Type) is IrPrimitiveType
            { PrimitiveKind: IrPrimitiveKind.Integer or IrPrimitiveKind.Long }
            && UETypeMapper.NarrowInteger(field.Format) is { } wire)
        {
            yield return new Constant("HasFormatRange", Boolean(true), Property: "bHasFormatRange");
            yield return new Constant("FormatMin", new IdentifierExpressionNode(new("MIN_" + wire)),
                Property: "FormatMin", Type: "int64");
            yield return new Constant("FormatMax", new IdentifierExpressionNode(new("MAX_" + wire)),
                Property: "FormatMax", Type: "int64");
        }

        foreach (var (member, number) in new (UEFieldRule, decimal?)[]
        {
            (UEFieldRule.Min, rules.Min), (UEFieldRule.Max, rules.Max),
            (UEFieldRule.ExclusiveMin, rules.ExclusiveMin), (UEFieldRule.ExclusiveMax, rules.ExclusiveMax)
        })
        {
            if (number is { } bound)
                foreach (var constant in Bound(member, bound))
                    yield return constant;
        }
        if (rules.MultipleOf is { } divisor)
            yield return new Constant(nameof(UEFieldRule.MultipleOf),
                Text(divisor.ToString(CultureInfo.InvariantCulture)), "SetMultipleOf");
        foreach (var (member, size) in new (UEFieldRule, int?)[]
        {
            (UEFieldRule.MinLength, rules.MinLength), (UEFieldRule.MaxLength, rules.MaxLength),
            (UEFieldRule.MinItems, rules.MinItems), (UEFieldRule.MaxItems, rules.MaxItems),
            (UEFieldRule.MinProperties, rules.MinProperties), (UEFieldRule.MaxProperties, rules.MaxProperties)
        })
        {
            if (size.HasValue)
                yield return new Constant(member.ToString(), Number(size.Value.ToString(CultureInfo.InvariantCulture)),
                    "Set" + member, Type: "int32");
        }
        if (rules.Pattern is not null)
            yield return new Constant(nameof(UEFieldRule.Pattern), Text(rules.Pattern), "SetPattern");
        if (rules.UniqueItems is { } unique)
            yield return new Constant(nameof(UEFieldRule.UniqueItems), Boolean(unique), "SetUniqueItems");
        var hasDefault = field.DefaultValue is not null || rules.IsExplicitNullDefault;
        yield return new Constant("HasDefault", Boolean(hasDefault));
        if (!hasDefault)
            yield break;

        var json = JsonSerializer.Serialize(field.DefaultValue);
        yield return new Constant(nameof(UEFieldRule.DefaultJson), Text(json), "SetDefaultJson");
        var initializer = mapper.DefaultLiteral(field.Type, field.DefaultValue);
        if (initializer is null)
            yield break;
        if (UETypeMapper.ValueType(field.Type) is IrModelReference reference &&
            mapper.DocumentContext.EnumsByName.TryGetValue(reference.ModelName, out var declaration))
            dependencies.Add("../" + naming.EnumIncludePath(declaration.OriginalName));
        yield return new Constant(nameof(UEFieldRule.DefaultValue), initializer);
    }

    /// <summary>Projects a decimal both for floating-point guards and for exact integer comparisons.</summary>
    /// <remarks>
    /// Rounding to the inside of a closed interval and the outside of an open interval keeps a fractional
    /// constraint equivalent in the integer domain. The UI also receives the original unrounded decimal.
    /// </remarks>
    /// <param name="member">The inclusive or exclusive range member.</param>
    /// <param name="bound">The exact value from the OpenAPI document.</param>
    /// <returns>Native numeric and lossless text forms with no culture-dependent formatting.</returns>
    private static IEnumerable<Constant> Bound(UEFieldRule member, decimal bound)
    {
        var exact = bound.ToString(CultureInfo.InvariantCulture);
        yield return new Constant(member + "Exact", Text(exact), "Set" + member);
        yield return new Constant(member.ToString(), Number(exact.Contains('.') ? exact : exact + ".0"), Type: "double");
        var integer = member is UEFieldRule.Min or UEFieldRule.ExclusiveMax
            ? decimal.Ceiling(bound) : decimal.Floor(bound);
        if (integer < long.MinValue || integer > ulong.MaxValue)
            yield break;
        var suffix = integer > long.MaxValue ? "ULL" : integer is < int.MinValue or > int.MaxValue ? "LL" : "";
        ExpressionNode value = integer == long.MinValue ? new IdentifierExpressionNode(new("MIN_int64"))
            : integer == int.MinValue ? new IdentifierExpressionNode(new("MIN_int32"))
            : Number(integer.ToString("0", CultureInfo.InvariantCulture) + suffix);
        yield return new Constant("Integer" + member, value);
    }

    /// <summary>Builds a named target-language type node.</summary>
    /// <param name="name">The C++ type name.</param>
    /// <returns>A type suitable for declarations and signatures.</returns>
    private static SimpleTypeNode Named(string name) => new(new IdentifierNode(name));

    /// <summary>Wraps a wire string using Unreal's platform text macro.</summary>
    /// <param name="value">The unescaped source text.</param>
    /// <returns>A typed call expression whose argument is escaped by the C++ renderer.</returns>
    private static CallExpressionNode Text(string value) =>
        new(new IdentifierExpressionNode(new("TEXT")), [new LiteralExpressionNode(value, LiteralKind.String)]);

    /// <summary>Builds a native Boolean initializer.</summary>
    /// <param name="value">A schema flag.</param>
    /// <returns>The corresponding literal AST.</returns>
    private static LiteralExpressionNode Boolean(bool value) => new(value, LiteralKind.Boolean);

    /// <summary>Builds a C++ numeric literal from a checked invariant representation.</summary>
    /// <param name="number">The decimal or integer token, with suffix when needed.</param>
    /// <returns>A numeric AST expression.</returns>
    private static LiteralExpressionNode Number(string number) => new(number, LiteralKind.Number);
}
