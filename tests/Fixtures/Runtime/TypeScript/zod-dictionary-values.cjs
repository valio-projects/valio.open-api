const schema = require(path.join(root, 'models/contract/contract.schema.js')).ContractSchema;
const valid = { requiredValue: 'a', requiredNullable: null, requiredNullableDictionary: null, nullableValues: { a: null } };
assert.equal(schema.safeParse(valid).success, true);
assert.equal(schema.safeParse({ ...valid, optionalNullable: null, optionalNullableArray: null }).success, true);
assert.equal(schema.safeParse({ ...valid, optionalNullable: 'a', optionalNullableArray: [1], children: { child: valid } }).success, true);
for (const invalid of [
  { ...valid, optionalValue: null },
  { ...valid, errors: { a: [42] } },
  { ...valid, requiredNullable: undefined },
  { ...valid, requiredValue: undefined },
  { ...valid, requiredValue: null },
  { ...valid, requiredNullableDictionary: undefined },
  { ...valid, requiredNullableDictionary: { a: 5 } },
  { ...valid, optionalNullableArray: ['1'] },
  { ...valid, children: { child: { ...valid, requiredValue: 42 } } },
]) {
  assert.equal(schema.safeParse(invalid).success, false, JSON.stringify(invalid));
}

const submit = require(path.join(root, 'api/postDictionaries/postDictionaries.axios.js')).postDictionaries;
const body = { entry: ['valid'] };
let responseBody = body;
let calls = 0;
const client = require('axios').create({
  adapter: async config => {
    calls++;
    return { status: 200, data: responseBody, statusText: 'OK', headers: { 'content-type': 'application/json' }, config };
  },
});
(async () => {
  const result = await submit({ body }, undefined, undefined, client);
  assert.deepEqual(result.body, body);
  assert.equal(calls, 1);
  await assert.rejects(() => submit({ body: { entry: [42] } }, undefined, undefined, client));
  assert.equal(calls, 1, 'Invalid dictionary values must fail before HTTP');
  responseBody = { entry: [42] };
  await assert.rejects(() => submit({ body }, undefined, undefined, client));
  assert.equal(calls, 2, 'Response validation must reject the value returned by the transport');
})().catch(error => { console.error(error); process.exitCode = 1; });
