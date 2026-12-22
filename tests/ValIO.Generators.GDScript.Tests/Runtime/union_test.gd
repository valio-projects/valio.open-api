extends SceneTree
## Runs the generated composition readers, writers and typed accessors in Godot.

const Animal = preload("res://union/models/animal.gd")
const Cat = preload("res://union/models/cat.gd")
const Dog = preload("res://union/models/dog.gd")
const Both = preload("res://union/models/both.gd")
const Tagged = preload("res://union/models/tagged.gd")
const Profile = preload("res://union/models/profile.gd")
const Scalar = preload("res://union/models/scalar.gd")
const Ambiguous = preload("res://union/models/ambiguous.gd")
const Repeated = preload("res://union/models/repeated.gd")
const Nullable = preload("res://union/models/nullable.gd")
const Bucket = preload("res://union/models/bucket.gd")
const ByField = preload("res://union/models/by_field.gd")
const PetWithIdentity = preload("res://union/models/pet_with_identity.gd")
const Api = preload("res://union/api_client.gd")
const Transport = preload("res://addons/valio/valio_transport.gd")
const Validation = preload("res://addons/valio/valio_validation.gd")


class ChoiceTransport extends Transport:
	var payload: Variant
	var status := 200
	var reply := {"lives": 3, "trained": true}

	func request(_method: HTTPClient.Method, _path: String, _query: Dictionary = {},
			_request_headers: Dictionary = {}, body: Variant = null) -> Response:
		payload = body
		var response := Response.new()
		response.ok = status >= 200 and status < 300
		response.status = status
		response.error = "" if response.ok else "HTTP_ERROR"
		response.data = reply
		return response


func _check_diagnostics() -> void:
	var parsed: Validation = Animal.parse({"trained": false}, "body.pet")
	assert(parsed.ok and parsed.issues.is_empty() and parsed.value is Animal)
	assert(parsed.value.has_dog() and not parsed.value.has_cat())
	parsed = Both.parse({"lives": 2, "trained": "wrong-type"})
	assert(parsed.ok and parsed.issues.is_empty() and parsed.value.has_cat() and not parsed.value.has_dog())
	parsed = Animal.parse({"lives": 2, "trained": false}, "body.pet")
	assert(not parsed.ok and parsed.value == null and parsed.issues.size() == 1)
	assert(parsed.issues[0].code == "ONE_OF_AMBIGUOUS" and parsed.issues[0].path == "body.pet")
	assert(parsed.issues[0].expected == "oneOf(Cat, Dog)")
	parsed = Animal.parse({"lives": -1}, "body.pet")
	assert(not parsed.ok and parsed.issues[0].code == "ONE_OF_NO_MATCH")
	assert(parsed.issues.any(func(issue): return issue.path == "body.pet.lives" and issue.code == "OUT_OF_RANGE"))
	assert(parsed.issues.any(func(issue): return issue.path == "body.pet.trained" and issue.code == "REQUIRED"))
	parsed = Both.parse({}, "reply.data")
	assert(not parsed.ok and parsed.issues[0].code == "ANY_OF_NO_MATCH" and parsed.issues[0].path == "reply.data")
	parsed = PetWithIdentity.parse({"lives": 1})
	assert(not parsed.ok and parsed.issues[0].code == "ALL_OF_MISMATCH")
	assert(parsed.issues.any(func(issue): return issue.path == "$.code" and issue.code == "REQUIRED"))
	parsed = Tagged.parse({"trained": true})
	assert(not parsed.ok and parsed.issues[0].path == "$.species" and parsed.issues[0].code == "DISCRIMINATOR_REQUIRED")
	parsed = Tagged.parse({"species": "private-tag", "trained": false}, "reply[1]")
	assert(not parsed.ok and parsed.issues.size() == 1)
	assert(parsed.issues[0].path == "reply[1].species" and parsed.issues[0].code == "DISCRIMINATOR_INVALID")
	assert(not parsed.issues[0].expected.contains("private-tag"))
	parsed = Tagged.parse({"species": "canine", "trained": "private-field"})
	assert(not parsed.ok and parsed.issues[0].code == "ONE_OF_NO_MATCH")
	assert(parsed.issues.any(func(issue): return issue.path == "$.trained" and issue.expected == "bool"))
	assert(not parsed.issues.any(func(issue): return issue.path == "$.lives" or issue.expected.contains("private-field")))
	var manual := Animal.new()
	var written: Validation = manual.serialize("request.body")
	assert(not written.ok and written.issues[0].code == "ONE_OF_NO_MATCH" and written.issues[0].path == "request.body")
	manual.as_cat = Cat.from_dict({"lives": 0})
	written = manual.serialize()
	assert(written.ok and written.issues.is_empty() and written.has_payload and written.payload == {"lives": 0})
	manual.as_dog = Dog.from_dict({"trained": false})
	written = manual.serialize()
	assert(not written.ok and written.issues[0].code == "ONE_OF_AMBIGUOUS")
	written = Nullable.from_dict(null).serialize()
	assert(written.ok and written.has_payload and written.payload == null)


func _initialize() -> void:
	_check_diagnostics()
	var cat: Animal = Animal.from_dict({"lives": 9, "extra": "keep"})
	assert(cat != null and cat.has_cat() and not cat.has_dog())
	var typed: Cat = cat.as_cat
	typed.lives = 8
	assert(cat.to_dict() == {"lives": 8, "extra": "keep"})
	assert(Animal.from_dict({"lives": -1}) == null)
	assert(Animal.from_dict({"lives": 4, "trained": false}) == null)
	assert(Animal.from_dict({}) == null and Animal.from_dict(1) == null)
	var both: Both = Both.from_dict({"lives": 4, "trained": false, "extra": 1})
	assert(both != null and both.has_cat() and both.has_dog())
	both.as_cat.lives = 0
	both.as_dog.trained = true
	assert(both.to_dict() == {"lives": 0, "trained": true, "extra": 1})
	assert(Both.from_dict({}) == null)
	var shared: Both = Both.from_dict({"lives": 2, "trained": false, "name": "Max"})
	shared.as_cat.name = "Sam"
	assert(shared.to_dict().name == "Sam")
	shared.as_dog.name = "Rex"
	assert(shared.to_dict() == null, "divergent edits to the same key must not silently overwrite each other")
	var conflict: Validation = shared.serialize("body")
	assert(not conflict.ok and conflict.issues[0].code == "COMPOSITION_CONFLICT" and conflict.issues[0].path == "body.name")

	var tagged: Tagged = Tagged.from_dict({"lives": 4, "trained": true, "species": "canine"})
	assert(tagged != null and tagged.has_dog() and not tagged.has_cat() and tagged.species == "canine")
	assert(tagged.to_dict() == {"lives": 4, "trained": true, "species": "canine"})
	assert(Tagged.from_dict({"trained": false, "species": "unknown"}) == null)
	assert(Tagged.from_dict({"trained": true}) == null)
	assert(Tagged.from_dict({"trained": true, "species": "feline"}) == null)
	var manual := Tagged.new()
	manual.as_dog = Dog.from_dict({"trained": false})
	assert(manual.to_dict() == {"trained": false, "species": "canine"})
	assert(ByField.from_dict({"kind": "small"}) != null)
	assert(ByField.from_dict({"kind": "large"}) != null)
	assert(ByField.from_dict({"kind": "invalid"}) == null)

	var person := {"code": "old", "lives": 2, "alias": null}
	var profile: Profile = Profile.from_dict(person)
	assert(profile != null and profile.code == "old" and profile.lives == 2 and profile.to_dict() == person)
	assert(Profile.from_dict({"lives": 1, "alias": null}) == null)
	assert(Profile.from_dict({"code": null, "lives": 1, "alias": null}) == null)
	assert(Profile.from_dict({"code": "first", "lives": 1}) == null)
	assert(PetWithIdentity.from_dict({"code": "C", "lives": 2}).to_dict() == {"code": "C", "lives": 2})
	assert(PetWithIdentity.from_dict({"code": "C", "lives": 2, "trained": true}) == null)
	assert(PetWithIdentity.from_dict({"lives": 2}) == null)

	assert(Scalar.from_dict("42").has_string() and Scalar.from_dict("42").to_dict() == "42")
	assert(Scalar.from_dict(0).has_integer() and Scalar.from_dict(0).to_dict() == 0)
	assert(Scalar.from_dict(true) == null)
	assert(Ambiguous.from_dict(2) == null and Ambiguous.from_dict(2.5).as_number == 2.5)
	assert(Repeated.from_dict(2) == null)
	assert(Nullable.from_dict(null).has_null() and Nullable.from_dict(null).to_dict() == null)
	var wire := {"item": false, "entries": [0, "04"], "detail": {"code": "A", "trained": false},
			"mixed": [{"lives": 5}], "optional": null}
	var bucket: Bucket = Bucket.from_dict(wire)
	assert(bucket != null and bucket.item.has_boolean() and not bucket.item.as_boolean)
	assert(bucket.entries.is_typed() and bucket.entries[1].as_string == "04")
	assert(bucket.detail.code == "A" and not bucket.detail.trained)
	assert(bucket.mixed.as_array[0].lives == 5 and bucket.mixed.as_array.is_typed())
	assert(bucket.optional.has_null())
	assert(bucket.to_dict() == wire)
	wire.letters = "A"
	assert(Bucket.from_dict(wire).letters.to_dict() == "A")
	wire.letters = "C"
	assert(Bucket.from_dict(wire) == null)
	wire.letters = null
	assert(Bucket.from_dict(wire).to_dict() == wire)
	wire.mixed = [{"lives": -1}]
	assert(Bucket.from_dict(wire) == null)
	var invalid: Validation = Bucket.parse(wire)
	assert(not invalid.ok)
	assert(invalid.issues.any(func(issue): return issue.path == "$.mixed" and issue.code == "ANY_OF_NO_MATCH"))
	assert(invalid.issues.any(func(issue): return issue.path == "$.mixed[0].lives" and issue.code == "OUT_OF_RANGE"))

	var transport := ChoiceTransport.new()
	root.add_child(transport)
	var api := Api.new(transport)
	var request := Api.ChooseRequest.new()
	request.body = Api.ModelChooseRequest.from_dict(false)
	var response: Api.ChooseResponse = await api.choose_request(request)
	assert(transport.payload is bool and not transport.payload)
	assert(response.ok and response.has_data and response.data.as_cat.lives == 3 and response.data.as_dog.trained)
	assert(response.validation.ok and response.validation.issues.is_empty())
	transport.reply = {"lives": -1}
	response = await api.choose_request(request)
	assert(not response.ok and response.error == "INVALID_RESPONSE" and response.response.data == transport.reply)
	assert(response.validation.issues.any(func(issue): return issue.path == "response.body" and issue.code == "ANY_OF_NO_MATCH"))
	assert(response.validation.issues.any(func(issue): return issue.path == "response.body.lives" and issue.code == "OUT_OF_RANGE"))
	transport.reply = {"lives": 2, "trained": false}
	var read := Api.ReadResultRequest.new()
	var result: Api.ReadResultResponse = await api.read_result_request(read)
	assert(result.as_http_200().lives == 2 and result.as_http_default() == null)
	transport.status = 201
	result = await api.read_result_request(read)
	assert(result.ok and result.as_http_200() == null and result.as_http_default() is Dog)
	transport.status = 409
	result = await api.read_result_request(read)
	assert(not result.ok and result.as_http_409().lives == 2)
	assert(result.as_http_4xx() == null and result.as_http_default() == null)
	transport.status = 422
	result = await api.read_result_request(read)
	assert(result.as_http_4xx() is Dog and result.as_http_default() == null)
	transport.status = 500
	result = await api.read_result_request(read)
	assert(result.as_http_default() is Dog and result.response.data == transport.reply)
	transport.status = 0
	result = await api.read_result_request(read)
	assert(result.as_http_default() == null)
	transport.status = 204
	transport.reply = {}
	result = await api.read_result_request(read)
	assert(result.ok and not result.has_data and result.as_http_default() == null)
	print("VALIO_UNION_OK")
	quit(0)
