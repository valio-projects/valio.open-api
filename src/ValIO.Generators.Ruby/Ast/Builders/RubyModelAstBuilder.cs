using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.Ast.Nodes.Statements;
using ValIO.Core.Interfaces;
using ValIO.Core.IR;
using ValIO.Generators.Ruby.Ast.Nodes;

namespace ValIO.Generators.Ruby.Ast.Builders;

/// <summary>
/// Builds a Ruby <c>class</c> with one <c>attr_accessor</c> per IR property and
/// a keyword initializer and JSON serialization using the original wire names.
/// </summary>
/// <param name="namingConverter">The naming policy used for Ruby declarations.</param>
/// <param name="typeMapper">The mapper for property documentation and optionality.</param>
public sealed class RubyModelAstBuilder(INamingConverter namingConverter, RubyIrTypeMapper typeMapper)
{
    /// <summary>Names the sentinel that distinguishes an omitted keyword from an explicit nil.</summary>
    private const string Unset = "VALIO_UNSET";

    /// <summary>Builds the model's attributes, initializer, and standard Ruby JSON method.</summary>
    /// <param name="model">The object model with its effective properties.</param>
    /// <returns>The Ruby source file and the JSON runtime requirement.</returns>
    public RubyFileNode BuildFile(IrModel model)
    {
        var members = new List<DeclarationNode>(model.Properties.Count + 3);
        var properties = new List<ModelProperty>(model.Properties.Count);
        var used = new HashSet<string>(StringComparer.Ordinal)
        {
            "initialize", "to_json", "instance_variable_defined", "instance_variable_defined?",
        };

        foreach (var prop in model.Properties)
        {
            var snakeName = RubyArgumentNames.Allocate(namingConverter.ToSnakeCase(prop.Name), used);
            var mappedType = typeMapper.MapType(prop.Type);
            properties.Add(new ModelProperty(snakeName, prop.OriginalName, typeMapper.IsOptionalInLanguage(prop)));

            members.Add(new RubyAttributeNode(
                new IdentifierNode(snakeName),
                mappedType,
                documentation: !string.IsNullOrWhiteSpace(prop.Description)
                    ? new CommentNode(prop.Description!, CommentKind.SingleLine)
                    : null));
        }

        if (properties.Any(property => property.IsOptional))
        {
            var sentinel = Call(Call(Ref("::Object"), "new"), "freeze");
            members.Insert(0, new RubyConstantNode(new(Unset), sentinel));
        }
        members.Add(BuildInitializer(properties));
        members.Add(BuildJsonSerializer(properties));

        var className = namingConverter.ToPascalCase(model.Name);
        var classNode = new RubyClassNode(
            new IdentifierNode(className),
            parentClass: null,
            members: members,
            documentation: !string.IsNullOrWhiteSpace(model.Description)
                ? new CommentNode(model.Description!, CommentKind.MultiLine)
                : null);

        return new RubyFileNode(classes: [classNode], requires: ["json"]);
    }

    /// <summary>Constructs a model from keyword arguments and leaves omitted optional fields unset.</summary>
    /// <param name="properties">The model properties in declaration order.</param>
    /// <returns>The initializer with assignments in declaration order.</returns>
    private static RubyMethodNode BuildInitializer(IReadOnlyList<ModelProperty> properties)
    {
        var parameters = new List<ParameterDeclarationNode>(properties.Count);
        var assignments = new List<StatementNode>(properties.Count);
        foreach (var property in properties)
        {
            ExpressionNode defaultValue = property.IsOptional ? Ref(Unset) : new LiteralExpressionNode(null, LiteralKind.Null);
            parameters.Add(new ParameterDeclarationNode(new(property.Name), type: null, defaultValue: defaultValue));

            var value = Ref(property.Name);
            var assignment = Assign(Ref("@" + property.Name), value);
            assignments.Add(property.IsOptional ? new RubyUnlessStatementNode(assignment, Call(Ref(Unset), "equal?", value)) : assignment);
        }
        return new RubyMethodNode(new("initialize"), parameters, new BlockNode(assignments));
    }

    /// <summary>Builds the Ruby JSON callback from the instance variables and their original wire names.</summary>
    /// <param name="properties">The model properties in declaration order.</param>
    /// <returns>A method that passes the supplied JSON state through to the hash serializer.</returns>
    private static RubyMethodNode BuildJsonSerializer(IReadOnlyList<ModelProperty> properties)
    {
        var state = new ParameterDeclarationNode(new("state"), type: null,
            defaultValue: new LiteralExpressionNode(null, LiteralKind.Null),
            metadata: new Dictionary<string, object> { [RubyMethodNode.PositionalDefault] = true });
        var fields = Ref("fields");
        var statements = new List<StatementNode>(properties.Count + 2)
        {
            new VariableDeclarationStatementNode(fields.Identifier, initializer: Call(Ref("::Hash"), "new")),
        };

        foreach (var property in properties)
        {
            var variable = "@" + property.Name;
            var assignment = Assign(new IndexAccessExpressionNode(fields, Text(property.WireName)), Ref(variable));
            statements.Add(property.IsOptional
                ? new IfStatementNode(Call(Ref("self"), "instance_variable_defined?", Text(variable)), new BlockNode([assignment]))
                : assignment);
        }

        statements.Add(new ExpressionStatementNode(Call(fields, "to_json", new IdentifierExpressionNode(state.Name))));
        return new RubyMethodNode(new("to_json"), [state], new BlockNode(statements));
    }

    /// <summary>Assigns a value to an instance variable or a hash entry.</summary>
    /// <param name="target">The assignment target.</param>
    /// <param name="value">The value to assign.</param>
    /// <returns>The assignment statement.</returns>
    private static ExpressionStatementNode Assign(ExpressionNode target, ExpressionNode value) =>
        new(new BinaryExpressionNode(target, BinaryOperator.Assign, value));

    /// <summary>Calls a named method on a Ruby value.</summary>
    /// <param name="target">The receiver of the call.</param>
    /// <param name="method">The Ruby method name.</param>
    /// <param name="arguments">The positional arguments of the call.</param>
    /// <returns>The Ruby invocation expression.</returns>
    private static CallExpressionNode Call(ExpressionNode target, string method, params ExpressionNode[] arguments) =>
        new(new MemberAccessExpressionNode(target, new(method)), arguments);

    /// <summary>References a Ruby identifier in the current scope.</summary>
    /// <param name="name">The name of a local, instance variable, or constant.</param>
    /// <returns>The identifier expression.</returns>
    private static IdentifierExpressionNode Ref(string name) => new(new IdentifierNode(name));

    /// <summary>Creates a Ruby string whose value is preserved inside an indented method body.</summary>
    /// <param name="value">The original JSON key or instance variable name.</param>
    /// <returns>The literal expression, using escaped line breaks when needed.</returns>
    private static ExpressionNode Text(string value)
    {
        var literal = new LiteralExpressionNode(value, LiteralKind.String);
        return value.Contains('\r') || value.Contains('\n') ? new InterpolatedStringExpressionNode([literal]) : literal;
    }

    /// <summary>Pairs the generated attribute with its wire identity and presence rules.</summary>
    /// <param name="Name">The allocated Ruby attribute name.</param>
    /// <param name="WireName">The original JSON property name.</param>
    /// <param name="IsOptional">Whether the property may be omitted from JSON.</param>
    private sealed record ModelProperty(string Name, string WireName, bool IsOptional);
}
