@tool
extends RefCounted
## Read only fields whose declared wire type is known.
## A malformed scalar produces null. Use valio_optional.gd to retain presence.

## Largest integer safely representable by a JSON double.
const MAX_SAFE_FLOAT_INTEGER := 9007199254740991
## Decimal digits with an optional sign and fractional part.
static var _decimal := RegEx.create_from_string("\\A([+-]?[0-9]+)(?:\\.([0-9]+))?\\z")
## ISO 8601 UTC timestamp including the zero offset used by DateTimeOffset.
static var _utc := RegEx.create_from_string(
	"\\A([0-9]{4})-(0[1-9]|1[0-2])-([0-9]{2})T(?:[01][0-9]|2[0-3]):[0-5][0-9]:[0-5][0-9](?:\\.[0-9]+)?(?:Z|\\+00:00)\\z")


## Read an int64 without converting decimal strings through double.
## Numeric floats must be integral and within the safe range.
static func as_int(value: Variant) -> Variant:
	if value is int:
		return value
	if value is float:
		if not is_finite(value) or absf(value) > MAX_SAFE_FLOAT_INTEGER or floorf(value) != value:
			return null
		return int(value)
	if not value is String:
		return null
	var decimal := _decimal.search(value.strip_edges())
	if decimal == null or not decimal.get_string(2).lstrip("0").is_empty():
		return null
	var whole := decimal.get_string(1)
	var negative := whole.begins_with("-")
	var digits := whole.trim_prefix("-").trim_prefix("+").lstrip("0")
	if digits.is_empty():
		return 0
	var limit := "9223372036854775808" if negative else "9223372036854775807"
	if digits.length() > limit.length() or (digits.length() == limit.length() and digits > limit):
		return null
	return ("-" + digits).to_int() if negative else digits.to_int()


## Read a finite number. Reject integer precision loss and decimal underflow.
## A validated zero remains distinct from an invalid number.
static func as_float(value: Variant) -> Variant:
	if value is float:
		return value if is_finite(value) else null
	if value is int:
		return float(value) if value >= -MAX_SAFE_FLOAT_INTEGER and value <= MAX_SAFE_FLOAT_INTEGER else null
	if not value is String:
		return null
	var input: String = value.strip_edges()
	var decimal := _decimal.search(input)
	if decimal == null:
		return null
	if decimal.get_string(2).lstrip("0").is_empty():
		var integer: Variant = as_int(input)
		return float(integer) if integer is int and integer >= -MAX_SAFE_FLOAT_INTEGER and integer <= MAX_SAFE_FLOAT_INTEGER else null
	var number := input.to_float()
	if not is_finite(number) or number == 0.0 or absf(number) > MAX_SAFE_FLOAT_INTEGER:
		return null
	return number


## Read a boolean, a numeric zero or one, or the corresponding string.
## Leading and trailing spaces and mixed-case true or false are allowed.
static func as_bool(value: Variant) -> Variant:
	if value is bool:
		return value
	if value is int or value is float:
		return value == 1 if value == 0 or value == 1 else null
	if value is String:
		match value.strip_edges().to_lower():
			"true", "1":
				return true
			"false", "0":
				return false
	return null


## Return lowercase text for a declared boolean field, or null on invalid input.
## Numeric zero and one are logical here only because the caller selected this codec.
static func as_bool_text(value: Variant) -> Variant:
	var flag: Variant = as_bool(value)
	if not flag is bool:
		return null
	return "true" if flag else "false"


## Preserve signed 64-bit precision when an integer must travel as text.
## Opaque strings such as order references must bypass this conversion.
static func as_int_text(value: Variant) -> Variant:
	var number: Variant = as_int(value)
	return str(number) if number is int else null


## Return plain decimal text for a declared numeric field. Do not round a decimal
## string through binary64 or turn a nonfinite value into a JSON null literal.
static func as_number_text(value: Variant) -> Variant:
	var whole: Variant = as_int_text(value)
	if whole is String:
		return whole
	var number: Variant = as_float(value)
	if not number is float or absf(number) > MAX_SAFE_FLOAT_INTEGER:
		return null
	if value is String:
		var decimal := _decimal.search(value.strip_edges())
		var integral := decimal.get_string(1).lstrip("+-0")
		var sign := "-" if decimal.get_string(1).begins_with("-") else ""
		return sign + ("0" if integral.is_empty() else integral) + "." + decimal.get_string(2).rstrip("0")
	# The shortest full precision representation may use a negative exponent.
	# Positive exponents here would imply an integral double already handled above.
	var text := String.num_scientific(absf(number)).to_lower()
	var sign := "-" if number < 0.0 else ""
	if not text.contains("e"):
		return sign + text
	var exponent := text.get_slice("e", 1).to_int()
	var digits := text.get_slice("e", 0).replace(".", "")
	if exponent >= 0:
		return null
	return sign + "0." + "0".repeat(-exponent - 1) + digits


## Validate a complete UTC timestamp including Gregorian leap years.
## Preserve fractional digits and allow an explicit +00:00 offset.
static func as_utc_datetime(value: Variant) -> Variant:
	if not value is String:
		return null
	var input: String = value.strip_edges()
	var date := _utc.search(input)
	if date == null:
		return null
	var year := date.get_string(1).to_int()
	var month := date.get_string(2).to_int()
	var day := date.get_string(3).to_int()
	if year == 0 or day == 0:
		return null
	var max_day := 31
	if month == 2:
		var leap := year % 4 == 0 and (year % 100 != 0 or year % 400 == 0)
		max_day = 29 if leap else 28
	elif month in [4, 6, 9, 11]:
		max_day = 30
	return input if day <= max_day else null
