@tool
extends RefCounted
## Validation result shared by generated models, operation contracts and the HTTP runtime.

const MAX_ISSUES := 64
const MAX_DEPTH := 64

## A structural diagnostic. Never attach the offending payload, credentials or parser text.
class Issue extends RefCounted:
	## Absolute location in the request, response or model.
	var path: String
	## Stable machine-readable reason.
	var code: String
	## Optional description of the required shape or constraint.
	var expected: String

	func _init(location: String, reason: String, requirement := "") -> void:
		path = location
		code = reason
		expected = requirement


## True until the first issue is recorded.
var ok := true
## Optional decoded model, owned by this result.
var value: RefCounted
## Successful serialization output, including an explicit JSON null.
var payload: Variant
## Distinguishes a serialized null from a missing result.
var has_payload := false
## Issues in validation order.
var issues: Array[Issue] = []
var _depth := 0


## Adds a structural diagnostic without copying any rejected value.
func add(path: String, code: String, expected: String = "") -> void:
	ok = false
	if issues.size() < MAX_ISSUES:
		issues.append(Issue.new(path, code, expected))


## Copies child issues in order. Their paths are already absolute.
func merge(other: RefCounted) -> void:
	if other == null or other == self:
		return
	if not other.ok:
		ok = false
	for issue: Issue in other.issues:
		add(issue.path, issue.code, issue.expected)


## Starts a separate union branch with the current nesting depth and no diagnostics or result.
func fork() -> RefCounted:
	var nested: RefCounted = get_script().new()
	nested._depth = _depth
	return nested


## Enters one nested model. Only successful calls require a matching leave().
func enter(path: String) -> bool:
	if _depth >= MAX_DEPTH:
		add(path, "MAX_DEPTH", str(MAX_DEPTH))
		return false
	_depth += 1
	return true


## Closes a successful enter() after validating a nested model.
func leave() -> void:
	if _depth > 0:
		_depth -= 1


## Appends a property name. Quote non-identifiers so dotted names remain a single component.
static func field(path: String, key: String) -> String:
	if key.is_valid_ascii_identifier():
		return key if path.is_empty() else path + "." + key
	return path + "[" + JSON.stringify(key) + "]"


## Appends a zero-based array position to an absolute path.
static func index(path: String, position: int) -> String:
	return path + "[" + str(position) + "]"


## Validates an open JSON field before Godot can silently stringify an object or replace NaN.
func check_json(data: Variant, path: String) -> bool:
	if data == null or data is String or data is StringName or data is bool or data is int:
		return true
	if data is float:
		if is_finite(data):
			return true
		add(path, "NOT_FINITE", "finite number")
		return false
	if not (data is Dictionary or data is Array):
		add(path, "TYPE_MISMATCH", "JSON")
		return false
	if not enter(path):
		return false
	var valid := true
	if data is Array:
		for position: int in data.size():
			if not check_json(data[position], index(path, position)):
				valid = false
				break
	else:
		for key: Variant in data:
			if not (key is String or key is StringName):
				add(path, "TYPE_MISMATCH", "String key")
				valid = false
				break
			if not check_json(data[key], field(path, key)):
				valid = false
				break
	leave()
	return valid
