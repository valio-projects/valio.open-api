extends SceneTree
## Exercises the standalone result type and form validation without a server or editor cache.

const Transport := preload("res://addons/valio/valio_transport.gd")
const Validation := Transport.Validation

var _checks := 0
var _failures := 0


func _initialize() -> void:
	_test_paths_and_merge()
	_test_limits_and_fork()
	_test_forms()
	print("ValIO validation checks: %d, failures: %d" % [_checks, _failures])
	quit(0 if _failures == 0 else 1)


func _test_paths_and_merge() -> void:
	var result := Validation.new()
	_check(result.ok and result.issues.is_empty() and result.value == null and not result.has_payload,
			"fresh result")
	_check(Validation.field("request.body", "_item2") == "request.body._item2", "simple field")
	_check(Validation.index(Validation.field("$", "parts"), 3) == "$.parts[3]", "array location")
	_check(Validation.field("$", "a.b") == '$["a.b"]' and Validation.field("$", "") == '$[""]',
			"literal dotted and empty keys")
	_check(Validation.field("response.body", "x\"\\y\n") == 'response.body["x\\"\\\\y\\n"]',
			"quoted key with controls and backslashes")
	var child := Validation.new()
	child.add("$.items[1]", "TYPE_MISMATCH", "number")
	child.add("$.name", "REQUIRED")
	result.merge(child)
	child.issues[0].expected = "changed"
	_check(not result.ok and result.issues.size() == 2 and result.issues[0].path == "$.items[1]"
			and result.issues[0].expected == "number" and result.issues[1].code == "REQUIRED"
			and result.issues[1].expected.is_empty(), "absolute paths and independent issue copies")
	result.merge(result)
	_check(result.issues.size() == 2, "self merge terminates without duplicates")
	var first := Transport.Response.new()
	var second := Transport.Response.new()
	first.validation.merge(result)
	_check(not first.validation.ok and second.validation.ok and second.validation.issues.is_empty(),
			"response validation is never shared")


func _test_limits_and_fork() -> void:
	var result := Validation.new()
	result.value = RefCounted.new()
	result.has_payload = true
	result.payload = {"item": 1}
	result.add("$.name", "REQUIRED")
	for position in Validation.MAX_DEPTH - 1:
		if not result.enter("$"):
			_check(false, "depth below limit")
	var branch := result.fork() as Validation
	_check(branch.ok and branch.issues.is_empty() and branch.value == null and branch.payload == null
			and not branch.has_payload, "independent branch starts clean")
	_check(branch.enter("$.union") and not branch.enter("$.union.child") and branch.issues.size() == 1
			and branch.issues[0].path == "$.union.child" and branch.issues[0].code == "MAX_DEPTH",
			"fork inherits current depth")
	branch.leave()
	_check(branch.enter("$.sibling"), "leave restores depth for siblings")
	_check(result.enter("$.other") and result.issues.size() == 1, "branch changes do not affect parent")
	for position in Validation.MAX_ISSUES + 1:
		branch.add(Validation.index("$", position), "INVALID_NUMBER")
	result.merge(branch)
	_check(result.issues.size() == 64 and branch.issues.size() == 64, "issues capped in add and merge")
	_check(Transport.Form.new({"field": {}}).encode(result) == null, "full issue list never permits an invalid form")


func _test_forms() -> void:
	var validation := Validation.new()
	var file := Transport.Form.File.new("private\r\nname", PackedByteArray([7]), "private/type/extra")
	var form := Transport.Form.new({"docs": [file, "private"]}, true, {
		"docs": Transport.Form.FileField.new(true, true),
		"required.file": Transport.Form.FileField.new(true, false),
	})
	_check(not form.validate(validation) and validation.issues.size() == 4, "form reports all invalid uploads")
	var failures := {}
	var safe := true
	for issue in validation.issues:
		failures[issue.path] = issue.code
		safe = safe and not (issue.path + issue.code + issue.expected).contains("private")
	_check(failures == {
		"request.body.docs[0].filename": "INVALID_FILENAME",
		"request.body.docs[0].content_type": "INVALID_CONTENT_TYPE",
		"request.body.docs[1]": "TYPE_MISMATCH",
		'request.body["required.file"]': "REQUIRED",
	}, "file metadata and cardinality locations")
	_check(safe, "file metadata and rejected input are absent from issues")
	var malformed := Transport.Form.new({"private\r\nfield": "private"}, true)
	validation = Validation.new()
	_check(malformed.encode(validation) == null and validation.issues[0].path == "request.body"
			and validation.issues[0].code == "INVALID_FIELD_NAME", "malformed part name is never copied")
	var valid := Transport.Form.new({"docs": [PackedByteArray([7])]}, true, {
		"docs": Transport.Form.FileField.new(true, true),
	})
	validation = Validation.new()
	_check(valid.validate(validation) and validation.ok, "valid upload accepted without sending")


func _check(condition: bool, label: String) -> void:
	_checks += 1
	if not condition:
		_failures += 1
		push_error("Failed validation check: " + label)
