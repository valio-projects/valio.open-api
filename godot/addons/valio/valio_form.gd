extends RefCounted
## A request body whose fields remain editable until the transport encodes the request.

const Parameters := preload("valio_parameters.gd")

## A named in-memory upload. A plain PackedByteArray uses file.bin and application/octet-stream.
class File extends RefCounted:
	## Leaf filename sent in Content-Disposition.
	var filename: String
	## Original bytes, including any embedded zeroes.
	var data: PackedByteArray
	## MIME type and subtype for this part.
	var content_type: String

	func _init(name: String, bytes: PackedByteArray, mime := "application/octet-stream") -> void:
		filename = name
		data = bytes
		content_type = mime

	## Duplicate the binary buffer for the request's private copy.
	func copy() -> File:
		return File.new(filename, data.duplicate(), content_type)


## Generated file fields accept bytes or File, including one part per array element.
class FileField extends RefCounted:
	var _required: bool
	var _multiple: bool

	func _init(required: bool, multiple: bool) -> void:
		_required = required
		_multiple = multiple

	## Reject missing required uploads and values that would silently become text parts.
	func accepts(value: Variant) -> bool:
		if value == null:
			return not _required
		if not _multiple:
			return value is File or value is PackedByteArray
		if not value is Array or (_required and value.is_empty()):
			return false
		for item: Variant in value:
			if not (item is File or item is PackedByteArray):
				return false
		return true


## Body bytes and their matching Content-Type header value.
class Encoded extends RefCounted:
	## Complete wire payload ready for request_raw.
	var body := PackedByteArray()
	## Media type with its matching boundary for multipart.
	var content_type := ""


static var _unsafe_name := RegEx.create_from_string("[\\p{Cc}\"\\\\]")
static var _media_type := RegEx.create_from_string(r"^[A-Za-z0-9!#$&^_.+-]+/[A-Za-z0-9!#$&^_.+-]+\z")

## Dictionary keyed by the original OpenAPI field names.
var fields: Variant
## Selects multipart encoding for uploads instead of URL-encoded fields.
var multipart: bool
var _files: Dictionary


func _init(values: Variant, use_multipart := false, file_fields: Dictionary = {}) -> void:
	fields = values
	multipart = use_multipart
	_files = file_fields.duplicate()


## Isolate binary buffers and named files as well as arrays and nested JSON dictionaries.
func copy() -> RefCounted:
	if not fields is Dictionary:
		return new(null, multipart)
	var values: Dictionary = fields.duplicate(true)
	for key: Variant in values:
		var value: Variant = values[key]
		if value is Array:
			for index in value.size():
				value[index] = _copy_file(value[index])
		else:
			values[key] = _copy_file(value)
	return new(values, multipart, _files)


static func _copy_file(value: Variant) -> Variant:
	if value is File:
		return value.copy()
	if value is PackedByteArray:
		return value.duplicate()
	return value


## Encode one form atomically. Invalid parts return null and produce INVALID_REQUEST before network I/O.
func encode() -> Encoded:
	if not fields is Dictionary:
		return null
	for name: Variant in _files:
		if not _files[name] is FileField or not _files[name].accepts(fields.get(name)):
			return null
	var result := Encoded.new()
	var pairs := PackedStringArray()
	var boundary := ""
	if multipart:
		boundary = "ValIO-" + Crypto.new().generate_random_bytes(16).hex_encode()
		result.content_type = "multipart/form-data; boundary=" + boundary
	else:
		result.content_type = "application/x-www-form-urlencoded"

	for key: Variant in fields:
		if not (key is String or key is StringName):
			return null
		var value: Variant = fields[key]
		for item: Variant in (value if value is Array else [value]):
			if item == null:
				continue
			if multipart:
				if not _append_part(result.body, boundary, str(key), item):
					return null
			elif Parameters.is_scalar(item):
				pairs.append(_escape(str(key)) + "=" + _escape(Parameters.stringify(item)))
			else:
				return null
	if multipart:
		result.body.append_array(("--" + boundary + "--\r\n").to_utf8_buffer())
	else:
		result.body = "&".join(pairs).to_utf8_buffer()
	return result


## The HTML form encoding uses plus for spaces, escapes tilde and leaves an asterisk literal.
static func _escape(text: String) -> String:
	return text.uri_encode().replace("%20", "+").replace("~", "%7E").replace("%2A", "*")


static func _append_part(output: PackedByteArray, boundary: String, name: String, value: Variant) -> bool:
	if name.is_empty() or _unsafe_name.search(name) != null:
		return false
	var header := "--" + boundary + "\r\nContent-Disposition: form-data; name=\"" + name + "\""
	var bytes: PackedByteArray
	if value is PackedByteArray:
		value = File.new("file.bin", value)
	if value is File:
		var filename: String = value.filename
		if filename in ["", ".", ".."] or filename.contains("/") or _unsafe_name.search(filename) != null:
			return false
		if _media_type.search(value.content_type) == null:
			return false
		header += "; filename=\"" + filename + "\"\r\nContent-Type: " + value.content_type
		bytes = value.data
	elif Parameters.is_scalar(value):
		bytes = Parameters.stringify(value).to_utf8_buffer()
	elif value is Dictionary and Parameters.is_json(value):
		header += "\r\nContent-Type: application/json"
		bytes = JSON.stringify(value, "", true, true).to_utf8_buffer()
	else:
		return false
	output.append_array((header + "\r\n\r\n").to_utf8_buffer())
	output.append_array(bytes)
	output.append_array("\r\n".to_utf8_buffer())
	return true
