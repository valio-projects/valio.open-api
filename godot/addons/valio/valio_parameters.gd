extends RefCounted
## Encoding primitives shared by the wire codec and the form serializer.

const Validation := preload("valio_validation.gd")

## OpenAPI styles supported for a path scalar or one array of scalars.
enum PathStyle { SIMPLE, LABEL, MATRIX }

## A non-exploded query array. Snapshot the scalar items before asynchronous middleware runs.
class QueryList extends RefCounted:
	var _items: Variant
	var _separator: String

	func _init(items: Variant, separator: String) -> void:
		_items = items.duplicate() if items is Array else items
		_separator = separator


## Escape data before inserting path delimiters. An invalid marker fails the codec's path check.
static func encode_path_segment(value: Variant, style: PathStyle = PathStyle.SIMPLE,
		explode := false, wire_name := "") -> String:
	var prefix := ""
	match style:
		PathStyle.SIMPLE:
			pass
		PathStyle.LABEL:
			prefix = "."
		PathStyle.MATRIX:
			if wire_name.is_empty():
				return "?"
			prefix = ";" + wire_name.uri_encode() + "="
		_:
			return "?"
	var separator := prefix if explode and value is Array and not prefix.is_empty() else ","
	var parts := PackedStringArray()
	for item: Variant in (value if value is Array else [value]):
		if not is_scalar(item):
			return "?"
		var encoded := stringify(item).uri_encode()
		if separator == "." or encoded == "." or encoded == "..":
			encoded = encoded.replace(".", "%2E")
		parts.append(encoded)
	return prefix + separator.join(parts)


## Repeated keys represent exploded arrays. Delimited lists keep their separators outside item escaping.
static func append_query(output: PackedStringArray, query: Dictionary,
		validation: Validation = Validation.new()) -> bool:
	for key: Variant in query:
		if not (key is String or key is StringName):
			validation.add("request.query", "INVALID_QUERY_KEY", "string")
			return false
		var prefix := str(key).uri_encode() + "="
		var value: Variant = query[key]
		var separator := ""
		if value is QueryList:
			separator = value._separator
			value = value._items
			if separator not in [",", "%20", "%7C"] or (value != null and not value is Array):
				validation.add(Validation.field("request.query", str(key)), "INVALID_QUERY_LIST", "delimited array")
				return false
		var parts := PackedStringArray()
		var items: Array = value if value is Array else [value]
		for position in items.size():
			var item: Variant = items[position]
			if item == null:
				continue
			if not is_scalar(item):
				var path := Validation.field("request.query", str(key))
				validation.add(Validation.index(path, position) if value is Array else path, "TYPE_MISMATCH", "scalar")
				return false
			var encoded := stringify(item).uri_encode()
			if separator.is_empty():
				output.append(prefix + encoded)
			else:
				parts.append(encoded)
		if not parts.is_empty():
			output.append(prefix + separator.join(parts))
	return true


## Limits wire values to text, booleans and finite numbers.
static func is_scalar(value: Variant) -> bool:
	return value is String or value is StringName or value is int or value is bool or (value is float and is_finite(value))


## Avoid the precision loss of str() when converting floating point arguments.
static func stringify(value: Variant) -> String:
	return JSON.stringify(value, "", true, true) if value is float else str(value)


## Reject non-JSON values and pathological nesting before stringification.
static func is_json(value: Variant, depth := 0) -> bool:
	if depth > 128:
		return false
	if value is Dictionary:
		for key: Variant in value:
			if not (key is String or key is StringName) or not is_json(value[key], depth + 1):
				return false
	elif value is Array:
		for item: Variant in value:
			if not is_json(item, depth + 1):
				return false
	else:
		return value == null or is_scalar(value)
	return true
