extends SceneTree
## Exercise nullable wire values through the runtime, without generated classes.
## Bidirectional codecs for fields declared as scalar text.
const Scalar := preload("res://addons/valio/valio_scalar.gd")
const Optional := preload("res://addons/valio/valio_optional.gd")
const Validation := preload("res://addons/valio/valio_validation.gd")

## Aggregate mismatches across scalar types for one reproducible report.
var _failed := 0
## Number of separate assertions executed in this run.
var _checks := 0


## Report the behavior under test without retaining any payload.
func _check(passed: bool, subject: String) -> void:
	_checks += 1
	if not passed:
		_failed += 1
		push_error(subject)


## Verify that required and nullable form a cross product for every supported type.
func _presence() -> void:
	for wrapper: GDScript in [Optional.IntValue, Optional.FloatValue, Optional.BoolValue, Optional.TextValue, Optional.UtcValue]:
		for required: bool in [true, false]:
			for nullable: bool in [true, false]:
				for present: bool in [true, false]:
					var source := {"item": null} if present else {}
					var field: Optional.Field = wrapper.new(source, "item", required, nullable)
					var result := Validation.new()
					var output := {"item": "stale"}
					var allowed := nullable if present else not required
					_check(field.write_to(output, result, "response.body") == allowed, "write")
					_check(not field.has_value(), "absence")
					_check(result.ok == allowed, "validation status")
					if allowed:
						_check(output == source, "presence round trip")
						_check(field.state() == (Optional.State.NULL_VALUE if present else Optional.State.MISSING), "state")
					else:
						_check(field.state() == Optional.State.INVALID, "invalid state")
						_check(output.item == "stale", "no partial mutation")
						_check(result.issues.size() == 1, "one diagnostic")
						_check(result.issues[0].path == "response.body.item", "field path")
						_check(result.issues[0].code == ("NULL_NOT_ALLOWED" if present else "REQUIRED"), "issue code")


## Check explicit defaults, independent conversions, bad dates and invalid numbers.
func _initialize() -> void:
	_presence()
	_text_scalars()
	var source := {"n": 0, "x": 0.0, "b": false, "s": "", "t": "2024-02-29T13:10:17.1234567Z"}
	var n := Optional.IntValue.new(source, "n")
	var x := Optional.FloatValue.new(source, "x")
	var b := Optional.BoolValue.new(source, "b")
	var s := Optional.TextValue.new(source, "s")
	var t := Optional.UtcValue.new(source, "t")
	_check(n.value_or(17) == 0, "integer zero")
	_check(x.value_or(0.5) == 0.0, "floating point zero")
	_check(not b.value_or(true), "false")
	_check(s.value_or("fallback").is_empty(), "empty string")
	_check(t.value_or("") == source.t, "UTC precision")
	var output := {}
	for field: Optional.Field in [n, x, b, s, t]:
		_check(field.write_to(output), "serialize value")
	_check(output == source, "values round trip")
	_check(Optional.IntValue.new({"id":"123"}, "id").state() == Optional.State.INVALID, "strict")
	_check(Optional.IntValue.new({"id":"123"}, "id", true, false, true).value_or(0) == 123, "numeric string")
	_check(Optional.BoolValue.new({"a":"FaLSe"}, "a", true, false, true).value_or(true) == false, "flag")
	_check(Optional.TextValue.new({"a":123}, "a", true, false, true).state() == Optional.State.INVALID, "opaque")
	_check(Optional.UtcValue.new({"t":"2025-02-29T00:00:00Z"}, "t").state() == Optional.State.INVALID, "calendar")
	_check(not Optional.FloatValue.new({"f":INF}, "f").has_value(), "finite")
	print("ValIO nullable: %d checks, %d failures" % [_checks, _failed])
	quit(1 if _failed else 0)


## Assert exact output and type. Opaque text continues to use the strict TextValue path.
func _text_scalars() -> void:
	for raw: Variant in [false, 0, 0.0, "0", " FALSE "]:
		_check(is_same(Scalar.as_bool_text(raw), "false"), "canonical false")
	for raw: Variant in [true, 1, 1.0, "1", " TrUe "]:
		_check(is_same(Scalar.as_bool_text(raw), "true"), "canonical true")
	for raw: Variant in [null, [], {}, "yes", "01", 2, NAN]:
		_check(Scalar.as_bool_text(raw) == null, "reject malformed boolean")
	for raw: Variant in [null, true, [], {}, "1x", INF, NAN, 9007199254740992.0]:
		_check(Scalar.as_int_text(raw) == null and Scalar.as_number_text(raw) == null, "reject malformed number")
	_check(Scalar.as_int_text(" -000.0 ") == "0", "canonical integer zero")
	_check(Scalar.as_int_text(9223372036854775807) == "9223372036854775807", "preserve int64")
	_check(Scalar.as_int_text(1.25) == null, "no truncation")
	_check(Scalar.as_number_text(" -000.1200 ") == "-0.12", "decimal text")
	_check(Scalar.as_number_text(" +001.00000000000000001 ") == "1.00000000000000001", "exact decimal digits")
	_check(Scalar.as_number_text(-0.0000000125) == "-0.0000000125", "plain decimal for tiny measurement")
	_check(Scalar.as_number_text(42.5) == "42.5", "native decimal")
