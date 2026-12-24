@tool
extends RefCounted
## Nullable scalar fields for JSON boundaries. This runtime owns every wrapper.
## Callers select a type explicitly and retain absence separately from JSON null.

const Validation := preload("res://addons/valio/valio_validation.gd")
const Scalar := preload("res://addons/valio/valio_scalar.gd")

## A rejected value must never be treated as an absent property or a JSON null.
enum State { MISSING, NULL_VALUE, VALUE, INVALID }


## One immutable read of a named property. Subclasses expose a typed fallback accessor.
class Field extends RefCounted:
	## The JSON property name used for round trips and validation paths.
	var _key: String
	## Presence before applying defaults. Missing values are omitted on serialization.
	var _state := State.MISSING
	## Only a validated scalar can enter this slot.
	var _value: Variant
	## A stable reason for invalid input, without the input itself.
	var _issue := ""

	## Read [param key] from [param source]. Required and nullable are independent.
	## Set [param coerce] only on boundaries that explicitly permit scalar conversions.
	func _init(source: Dictionary, key: String, required := false, nullable := true, coerce := false) -> void:
		_key = key
		if not source.has(key):
			if required:
				_reject("REQUIRED")
			return
		var raw: Variant = source[key]
		if raw == null:
			if not nullable:
				_reject("NULL_NOT_ALLOWED")
				return
			_state = State.NULL_VALUE
			return
		_value = _decode(raw, coerce)
		if _value == null:
			_reject("TYPE_MISMATCH")
			return
		_state = State.VALUE

	## Reject an unsupported type. Concrete wrappers implement the accepted representation.
	func _decode(_raw: Variant, _coerce: bool) -> Variant:
		return null

	## Store only the category of a rejected value.
	func _reject(code: String) -> void:
		_state = State.INVALID
		_issue = code

	## Return the exact read result, including missing and explicit null.
	func state() -> State:
		return _state

	## False, zero and empty strings are present, usable values.
	func has_value() -> bool:
		return _state == State.VALUE

	## Record a diagnostic once per caller-supplied validation pass.
	func validate(validation: Validation, parent: String = "$") -> bool:
		if _state != State.INVALID:
			return true
		if validation != null:
			validation.add(Validation.field(parent, _key), _issue)
		return false

	## Write a scalar or explicit null to [param target]. Invalid input leaves it untouched.
	## A missing field removes a stale property when reusing an existing output dictionary.
	func write_to(target: Dictionary, validation: Validation = null, parent: String = "$") -> bool:
		if not validate(validation, parent):
			return false
		if _state == State.MISSING:
			target.erase(_key)
		else:
			target[_key] = _value
		return true


## Exact int64 scalar. Integral JSON doubles are accepted within the safe range.
class IntValue extends Field:
	## Conversion from decimal text is opt-in. Booleans are never integers.
	func _decode(raw: Variant, coerce: bool) -> Variant:
		if raw is String and not coerce:
			return null
		return Scalar.as_int(raw)

	## Return the integer, including zero, or [param fallback] without mutating state.
	func value_or(fallback: int) -> int:
		return _value if has_value() else fallback


## A floating point scalar that cannot store NaN or infinity.
class FloatValue extends Field:
	## Decimal text is accepted only when the caller enables coercion.
	func _decode(raw: Variant, coerce: bool) -> Variant:
		if raw is String and not coerce:
			return null
		return Scalar.as_float(raw)

	## Return a finite number or [param fallback].
	func value_or(fallback: float) -> float:
		return _value if has_value() else fallback


## A boolean whose explicit false is independent of absence.
class BoolValue extends Field:
	## Optional coercion accepts only true, false, one and zero.
	func _decode(raw: Variant, coerce: bool) -> Variant:
		if not coerce and not raw is bool:
			return null
		return Scalar.as_bool(raw)

	## Return the flag or [param fallback].
	func value_or(fallback: bool) -> bool:
		return _value if has_value() else fallback


## Strings preserve empty values, leading zeros and exact spelling.
class TextValue extends Field:
	## Arbitrary objects and numeric IDs are never stringified.
	func _decode(raw: Variant, _coerce: bool) -> Variant:
		return raw if raw is String else null

	## Return the original text or [param fallback].
	func value_or(fallback: String) -> String:
		return _value if has_value() else fallback


## ISO UTC timestamp retaining all fractional digits from the original wire value.
class UtcValue extends TextValue:
	## Validate calendar fields before any use of Godot's permissive Time parser.
	func _decode(raw: Variant, _coerce: bool) -> Variant:
		return Scalar.as_utc_datetime(raw)
