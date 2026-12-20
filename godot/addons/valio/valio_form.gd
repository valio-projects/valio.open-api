extends RefCounted
## A request body whose fields remain editable until the transport encodes the request.

const Parameters := preload("valio_parameters.gd")
const Validation := preload("valio_validation.gd")

## A named in-memory upload. A plain PackedByteArray uses file.bin and application/octet-stream.
class File extends RefCounted:
	static var _unsafe_name := RegEx.create_from_string("[\\p{Cc}\"\\\\]")
	static var _media_type := RegEx.create_from_string(r"^[A-Za-z0-9!#$&^_.+-]+/[A-Za-z0-9!#$&^_.+-]+\z")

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

	## Checks upload metadata without retaining the filename or media type in diagnostics.
	func validate(validation: Validation, path: String) -> bool:
		var count := validation.issues.size()
		if count >= Validation.MAX_ISSUES:
			return false
		if filename in ["", ".", ".."] or filename.contains("/") or _unsafe_name.search(filename) != null:
			validation.add(path + ".filename", "INVALID_FILENAME", "safe leaf filename")
		if _media_type.search(content_type) == null:
			validation.add(path + ".content_type", "INVALID_CONTENT_TYPE", "type/subtype")
		return validation.issues.size() == count


## Generated file fields accept bytes or File, including one part per array element.
class FileField extends RefCounted:
	var _required: bool
	var _multiple: bool

	func _init(required: bool, multiple: bool) -> void:
		_required = required
		_multiple = multiple

	## Reject missing required uploads and values that would silently become text parts.
	func accepts(value: Variant) -> bool:
		return validate(value, Validation.new(), "request.body")

	## Checks the declared cardinality and every supplied file, reporting absolute locations.
	func validate(value: Variant, validation: Validation, path: String) -> bool:
		var count := validation.issues.size()
		if count >= Validation.MAX_ISSUES:
			return false
		if value == null:
			if _required:
				validation.add(path, "REQUIRED", "upload")
		elif not _multiple:
			_validate_file(value, validation, path)
		elif not value is Array:
			validation.add(path, "TYPE_MISMATCH", "array of files")
		elif _required and value.is_empty():
			validation.add(path, "REQUIRED", "nonempty array of files")
		else:
			for position in value.size():
				_validate_file(value[position], validation, Validation.index(path, position))
		return validation.issues.size() == count

	static func _validate_file(value: Variant, validation: Validation, path: String) -> void:
		if value is File:
			value.validate(validation, path)
		elif not value is PackedByteArray:
			validation.add(path, "TYPE_MISMATCH", "File or PackedByteArray")


## Body bytes and their matching Content-Type header value.
class Encoded extends RefCounted:
	## Complete wire payload ready for request_raw.
	var body := PackedByteArray()
	## Media type with its matching boundary for multipart.
	var content_type := ""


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


## Validates fields and uploads without building a body or allocating a multipart boundary.
func validate(validation: Validation, path: String = "request.body") -> bool:
	var count := validation.issues.size()
	if count >= Validation.MAX_ISSUES:
		return false
	if not fields is Dictionary:
		validation.add(path, "TYPE_MISMATCH", "form dictionary")
		return false
	for name: Variant in _files:
		if not _valid_name(name) or not _files[name] is FileField:
			validation.add(path, "INVALID_FILE_FIELD", "named file declaration")
		else:
			_files[name].validate(fields.get(name), validation, Validation.field(path, str(name)))
	for key: Variant in fields:
		if not _valid_name(key):
			validation.add(path, "INVALID_FIELD_NAME", "form field name")
			continue
		if multipart and _files.has(key):
			continue
		var field_path := Validation.field(path, str(key))
		var value: Variant = fields[key]
		if value is Array:
			for position in value.size():
				_validate_part(value[position], validation, Validation.index(field_path, position))
		else:
			_validate_part(value, validation, field_path)
	return validation.issues.size() == count


func _valid_name(name: Variant) -> bool:
	return (name is String or name is StringName) and (not multipart or (
			not str(name).is_empty() and File._unsafe_name.search(str(name)) == null))


func _validate_part(item: Variant, validation: Validation, path: String) -> void:
	if item == null or Parameters.is_scalar(item):
		return
	if multipart:
		if item is File:
			item.validate(validation, path)
			return
		if item is PackedByteArray or (item is Dictionary and Parameters.is_json(item)):
			return
	validation.add(path, "TYPE_MISMATCH", "text, file or JSON object" if multipart else "scalar")


## Encodes one validated form atomically. Invalid parts produce no partial wire data.
func encode(validation: Validation = Validation.new(), path: String = "request.body") -> Encoded:
	if not validate(validation, path):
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
		var value: Variant = fields[key]
		for item: Variant in (value if value is Array else [value]):
			if item == null:
				continue
			if multipart:
				_append_part(result.body, boundary, str(key), item)
			else:
				pairs.append(_escape(str(key)) + "=" + _escape(Parameters.stringify(item)))
	if multipart:
		result.body.append_array(("--" + boundary + "--\r\n").to_utf8_buffer())
	else:
		result.body = "&".join(pairs).to_utf8_buffer()
	return result


## The HTML form encoding uses plus for spaces, escapes tilde and leaves an asterisk literal.
static func _escape(text: String) -> String:
	return text.uri_encode().replace("%20", "+").replace("~", "%7E").replace("%2A", "*")


static func _append_part(output: PackedByteArray, boundary: String, name: String, value: Variant) -> void:
	var header := "--" + boundary + "\r\nContent-Disposition: form-data; name=\"" + name + "\""
	var bytes: PackedByteArray
	if value is PackedByteArray:
		value = File.new("file.bin", value)
	if value is File:
		header += "; filename=\"" + value.filename + "\"\r\nContent-Type: " + value.content_type
		bytes = value.data
	elif value is Dictionary:
		header += "\r\nContent-Type: application/json"
		bytes = JSON.stringify(value, "", true, true).to_utf8_buffer()
	else:
		bytes = Parameters.stringify(value).to_utf8_buffer()
	output.append_array((header + "\r\n\r\n").to_utf8_buffer())
	output.append_array(bytes)
	output.append_array("\r\n".to_utf8_buffer())
