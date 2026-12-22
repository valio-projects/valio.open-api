using System.Text;
using FluentAssertions;
using Microsoft.OpenApi;
using NUnit.Framework;
using ValIO.Core.IR.Constraints;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Generators.TypeScript.Ast.Renderers;
using ValIO.Generators.TypeScript.Options;
using ValIO.Generators.TypeScript.Tests.TestHelpers;
using ValIO.Generators.TypeScript.TypeBox.Ast.Builders;

namespace ValIO.Generators.TypeScript.Tests.Integration;

/// <summary>Exercises generated TypeBox predicates against native TypeBox and a local Fetch double.</summary>
[TestFixture]
public sealed class TypeBoxConstraintTests
{
    /// <summary>Combines independent constraints at every request location and in an inline response.</summary>
    private const string Contract = """
        {
          "openapi":"3.1.0", "info":{"title":"Rules","version":"1"},
          "paths":{
            "/rows/{code}":{"post":{
              "operationId":"writeRow",
              "parameters":[
                {"in":"path","name":"code","required":true,"schema":{"type":"string","minLength":1,"maxLength":1,"pattern":"^.$"}},
                {"in":"query","name":"step","required":true,"schema":{"type":"number","minimum":0,"exclusiveMaximum":1,"multipleOf":0.1}},
                {"in":"header","name":"X-Email","required":true,"schema":{"type":"string","format":"email","maxLength":32}}
              ],
              "requestBody":{"required":true,"content":{"application/json":{"schema":{"$ref":"#/components/schemas/Row"}}}},
              "responses":{"200":{"description":"ok","content":{"application/json":{"schema":{
                "type":"array","minItems":1,"maxItems":2,"uniqueItems":true,
                "items":{"type":"number","multipleOf":0.1,"exclusiveMinimum":0,"maximum":1}
              }}}}}
            }},
            "/form":{"post":{
              "operationId":"sendForm",
              "requestBody":{"required":true,"content":{"application/x-www-form-urlencoded":{"schema":{
                "type":"object","required":["label"],"properties":{"label":{"type":"string","maxLength":1}}
              }}}},
              "responses":{"204":{"description":"ok"}}
            }},
            "/upload":{"post":{
              "operationId":"uploadRow",
              "requestBody":{"required":true,"content":{"multipart/form-data":{"schema":{
                "type":"object","required":["label"],"properties":{"label":{"type":"string","maxLength":1}}
              }}}},
              "responses":{"204":{"description":"ok"}}
            }},
            "/price":{"post":{
              "operationId":"setPrice",
              "requestBody":{"required":true,"content":{"application/json":{"schema":{"type":"number","multipleOf":0.1}}}},
              "responses":{"204":{"description":"ok"}}
            }}
          },
          "components":{"schemas":{
            "Row":{"type":"object","minProperties":3,"maxProperties":5,"required":["name","amount"],"properties":{
              "name":{"type":"string","default":"A","minLength":1,"maxLength":1,"pattern":"^[\\p{L}\\p{So}]$"},
              "amount":{"type":"number","exclusiveMinimum":0,"maximum":1,"multipleOf":0.1},
              "values":{"type":"array","minItems":1,"maxItems":2,"uniqueItems":true,
                "items":{"type":"object","additionalProperties":{"type":"integer","minimum":1}}},
              "details":{"type":"object","minProperties":1,"maxProperties":2,"additionalProperties":{"type":"string","minLength":1}},
              "optional":{"type":["string","null"],"default":"untouched","maxLength":10},
              "code":{"type":"string","format":"uuid","pattern":"^a"},
              "rank":{"type":"integer","format":"uint8"},
              "host":{"type":"string","format":"ipv4"}
            }}
          }}
        }
        """;

    /// <summary>Checks that precision, presence and independent local constraints survive AST construction.</summary>
    [Test]
    public void DecimalAndReferenceConstraintsCompose()
    {
        var builder = new TypeBoxAstBuilder();
        var renderer = new TypeScriptAstRenderer();
        var number = new IrPrimitiveType
        {
            PrimitiveKind = IrPrimitiveKind.Number,
            Constraints = new IrPropertyConstraints { Min = 9007199254740993m, MultipleOf = 0.1m }
        };
        var numeric = renderer.Visit(builder.BuildSchemaFromIrType(number,
            constraints: new IrPropertyConstraints { ExclusiveMax = 9007199254740997m }));
        numeric.Should().Contain("valioConstraints.minimum(\"9007199254740993\")")
            .And.Contain("valioConstraints.multipleOf(\"0.1\")")
            .And.Contain("valioConstraints.exclusiveMaximum(\"9007199254740997\")");
        var reference = new IrModelReference { ModelName = "Row" };
        var local = renderer.Visit(builder.BuildSchemaFromIrType(reference, constraints:
            new IrPropertyConstraints { MinProperties = 0, MaxProperties = 2 }));
        local.Should().Contain("RowSchema").And.Contain("minProperties: 0").And.Contain("maxProperties: 2");
    }

    /// <summary>Checks validation before transport, during response decoding and through Value.Check directly.</summary>
    /// <returns>The generation, strict compilation and runtime assertions.</returns>
    [Test]
    [Category("NodeIntegration")]
    public async Task ConstraintsApplyAcrossGeneratedModules()
    {
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(Contract));
        var parsed = await OpenApiDocument.LoadAsync(stream, "json");
        parsed.Diagnostic?.Errors.Should().BeEmpty();
        using var harness = new PipelineTestHarness();
        var context = await harness.RunAsync(parsed.Document!, new TypeScriptGenerationOptions
        {
            Transports = ["fetch"], ValidationLibrary = "typebox", DetailedValidation = true, UuidFormat = "regex"
        });
        await GeneratedTypeScriptCompiler.Compile(context.GeneratedFiles, "TypeBox constraints", noUncheckedIndexedAccess: true);
        var output = await GeneratedTypeScriptRuntime.Run(context, """
            const { Value } = require('@sinclair/typebox/value');
            const { RowSchema } = require(path.join(root, 'models', 'row', 'row.schema.js'));
            const { writeRow, sendForm, uploadRow, setPrice, validateWriteRowRequest: validate } = require(path.join(root, 'index.js'));
            const row = { name:'🐋', amount:0.3, values:[{ a:1, b:2 }], details:{ key:'value' } };
            const good = { route:{ code:'🐋' }, query:{ step:0.3 }, headers:{ X_Email:'a@example.org' }, body:row };
            const check = changes => Value.Check(RowSchema, { ...row, ...changes });
            assert.equal(validate(good), undefined);
            assert.deepEqual(Value.Decode(RowSchema, row), row);
            assert.equal('optional' in Value.Decode(RowSchema, row), false);
            assert.equal(Value.Decode(RowSchema, { ...row, optional:null }).optional, null);
            assert.equal(Value.Check(RowSchema, { amount:0.3, optional:null, values:row.values }), false);
            assert.equal(Value.Check(RowSchema, { name:'A', amount:1 }), false);
            assert.equal(check({ optional:null, rank:2 }), false);
            assert.equal(check({ amount:1, rank:255 }), true);
            assert.equal(check({ code:'aaaaaaaa-1234-4abc-8000-0123456789ab' }), true);
            for (const invalid of [
              { name:'ab' }, { name:'1' }, { name:'' }, { amount:0 }, { amount:1.1 }, { amount:0.31 },
              { amount:0.30000000000000004 }, { amount:NaN }, { amount:Infinity }, { rank:256 }, { rank:-1 },
              { code:'apple' }, { code:'baaaaaaa-1234-4abc-8000-0123456789ab' }, { host:'1.2.3.256' },
              { values:[] }, { values:[{ a:1 },{ b:2 },{ c:3 }] }, { values:[{ a:1, b:2 },{ b:2, a:1 }] },
              { values:[{ a:0 }] }, { details:{} }, { details:{ a:'1', b:'2', c:'3' } }, { details:{ a:'' } }
            ]) assert.equal(check(invalid), false, JSON.stringify(invalid));
            const requestError = error => error.stage === 'request';
            const responseError = error => error.stage === 'response' && error.status === 200;
            (async () => {
              let calls = 0;
              let reply = [0.3,1];
              const send = async () => { calls++; return Response.json(reply); };
              const write = data => writeRow(data, undefined, undefined, send);
              for (const invalid of [
                { route:{ code:'aa' } }, { query:{ step:0.31 } }, { query:{ step:1 } }, { query:{ step:-0.1 } },
                { headers:{ X_Email:'invalid' } }, { body:{ ...row, amount:0.11 } }
              ]) {
                assert.throws(() => validate({ ...good, ...invalid }), requestError);
                await assert.rejects(write({ ...good, ...invalid }), requestError);
              }
              await assert.rejects(sendForm({ form:{ label:'ab' } }, undefined, undefined, send), requestError);
              await assert.rejects(uploadRow({ form:{ label:'ab' } }, undefined, undefined, send), requestError);
              await assert.rejects(setPrice({ body:0.31 }, undefined, undefined, send), requestError);
              assert.equal(calls, 0);
              const accepted = async (_, init) => {
                const form = typeof init.body === 'string' ? new URLSearchParams(init.body) : init.body;
                assert.equal(form.get('label'), '🐋');
                return new Response(null, { status:204 });
              };
              await sendForm({ form:{ label:'🐋' } }, undefined, undefined, accepted);
              await uploadRow({ form:{ label:'🐋' } }, undefined, undefined, accepted);
              assert.deepEqual((await write(good)).body, reply);
              for (reply of [[], [0.1,0.2,0.3], [0.3,0.3], [0], [1.1], [0.11]])
                await assert.rejects(write(good), responseError);
              assert.equal(calls, 7);
              console.log('TypeBox rules verified');
            })().catch(error => { console.error(error); process.exitCode = 1; });
            """, "@sinclair/typebox");
        output.Should().Contain("TypeBox rules verified");
    }
}
