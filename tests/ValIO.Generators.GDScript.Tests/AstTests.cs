using FluentAssertions;
using NUnit.Framework;
using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.Ast.Nodes.Types;
using ValIO.Generators.GDScript.Ast.Nodes;
using ValIO.Generators.GDScript.Ast.Renderers;
using static ValIO.Generators.GDScript.Ast.Nodes.Gd;

namespace ValIO.Generators.GDScript.Tests;

/// <summary>Checks reusable GDScript syntax independently of OpenAPI parsing and HTTP conventions.</summary>
[TestFixture]
public sealed class AstTests
{
    /// <summary>Renders both complete files and individual syntax fragments.</summary>
    private readonly GDScriptAstRenderer _renderer = new();

    /// <summary>Checks that all custom nodes own their inputs and clone their syntax children.</summary>
    [Test]
    public void CloningPreservesSyntaxWithoutSharingChildNodes()
    {
        var items = new List<ExpressionNode> { Str("first") };
        var entries = new List<(ExpressionNode, ExpressionNode)> { (Str("items"), new GDScriptArrayExpressionNode(items)) };
        var members = new List<DeclarationNode>
        {
            new GDScriptConstantNode(new("DEFAULTS"), new GDScriptDictionaryExpressionNode(entries)),
            new GDScriptPropertyNode(new("value"), TypeOf("Variant"),
                new BlockNode([Assign(Id("value"), Id("incoming"))]), parameter: new("incoming"))
        };
        var file = new GDScriptFileNode(members, className: new("Record"), documentation: new("Example"), isTool: true);
        items.Clear();
        entries.Clear();
        members.Clear();

        var copy = file.Clone();
        CheckClone(file, copy);
        _renderer.Render(copy).Should().Be(_renderer.Render(file))
            .And.StartWith("@tool\nclass_name Record\nextends RefCounted\n")
            .And.Contain("const DEFAULTS = {\"items\": [\"first\"]}")
            .And.Contain("var value: Variant:\n\tset(incoming):\n\t\tvalue = incoming\n");
    }

    /// <summary>Checks each traversable node in the cloned tree in source order.</summary>
    /// <param name="original">The source node.</param>
    /// <param name="copy">The corresponding node returned by cloning.</param>
    private static void CheckClone(AstNode original, AstNode copy)
    {
        copy.Should().NotBeSameAs(original).And.BeOfType(original.GetType());
        var children = original.Children;
        var cloned = copy.Children;
        cloned.Should().HaveCount(children.Count);
        for (var index = 0; index < children.Count; index++)
            CheckClone(children[index], cloned[index]);
    }

    /// <summary>Preserves numeric types and wire names under cultures with a decimal comma.</summary>
    [Test, SetCulture("ru-RU")]
    public void LiteralsUseInvariantNumbersAndEscapeStringDelimiters()
    {
        _renderer.Render(Num(1.25m)).Should().Be("1.25");
        _renderer.Render(Num(1.0d)).Should().Be("1.0");
        _renderer.Render(Num(1)).Should().Be("1");
        _renderer.Render(Str("Ключ🌐\r\n\"\\\t\u001f")).Should().Be("\"Ключ🌐\\r\\n\\\"\\\\\\t\\u001f\"");
        _renderer.Render(new CommentNode("Title\r\nvar x = 1\rText")).Should().Be("## Title\n## var x = 1\n## Text");
    }

    /// <summary>Grouping in the source AST wins over GDScript's operator precedence.</summary>
    [Test]
    public void NestedOperandsRetainTheirGrouping()
    {
        var sum = new BinaryExpressionNode(Id("a"), BinaryOperator.Add, Id("b"));
        var product = new BinaryExpressionNode(sum, BinaryOperator.Multiply, Id("c"));
        _renderer.Render(product).Should().Be("(a + b) * c");
        _renderer.Render(Member(new AwaitExpressionNode(Call("read")), "value")).Should().Be("(await read()).value");
    }

    /// <summary>Godot 4 accepts only one level of type arguments on collection hints.</summary>
    [Test]
    public void NestedCollectionsKeepTheOuterTypeHint()
    {
        var numbers = new ArrayTypeNode(TypeOf("int"));
        var lookup = new DictionaryTypeNode(TypeOf("String"), numbers);
        _renderer.Render(numbers).Should().Be("Array[int]");
        _renderer.Render(lookup).Should().Be("Dictionary[String, Array]");
        _renderer.Render(new ArrayTypeNode(lookup)).Should().Be("Array[Dictionary]");
    }

    /// <summary>Rejects unstructured code and values that Godot cannot parse or preserve.</summary>
    [Test]
    public void InvalidTokensAndRawTypesAreRejected()
    {
        Assert.Throws<ArgumentException>(() => _renderer.Render(Id("run()")));
        Assert.Throws<ArgumentException>(() => _renderer.Render(TypeOf("Model.Value[]")));
        Assert.Throws<ArgumentException>(() => _renderer.Render(Num("123; quit()")));
        Assert.Throws<ArgumentException>(() => _renderer.Render(Num(double.NaN)));
        Assert.Throws<ArgumentException>(() => _renderer.Render(new LiteralExpressionNode(null, LiteralKind.Number)));
        _renderer.Render(new LiteralExpressionNode(null, LiteralKind.Null)).Should().Be("null");
        _renderer.Render(new LiteralExpressionNode(null, LiteralKind.String)).Should().Be("\"\"");
        Assert.Throws<ArgumentException>(() => _renderer.Render(Str("bad\0key")));
        Assert.Throws<NotSupportedException>(() => _renderer.Render(new RawTypeNode("Array[int]")));
    }
}
