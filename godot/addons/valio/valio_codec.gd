extends RefCounted
## Pure HTTP request and response conversion. No scene tree or network I/O.

const Parameters := preload("valio_parameters.gd")
const Form := preload("valio_form.gd")
const Types := preload("valio_types.gd")
const Request := Types.Request
const Response := Types.Response
const Validation := Types.Validation
const Failure := Types.TransportFailure

## Serialized request data used only while starting an HTTPRequest.
class Message extends RefCounted:
	var url := ""
	var headers := PackedStringArray()
	var body := PackedByteArray()


static var _base_pattern := RegEx.create_from_string(
		r"^https?://([a-zA-Z0-9._-]+|\[[0-9a-fA-F:]+\])(?::([0-9]{1,5}))?(?:/[^\s?#\\\p{Cc}]*)?\z")
static var _ipv4_literal := RegEx.create_from_string(r"^[0-9]+(?:\.[0-9]+){3}\z")
static var _unsafe_path := RegEx.create_from_string(r"[\s?#\\\p{Cc}]|%(?![0-9a-fA-F]{2})")
static var _header_name := RegEx.create_from_string(r"^[a-zA-Z0-9!#$%&'*+.^_\x60|~-]+\z")
static var _control := RegEx.create_from_string(r"\p{Cc}")


## Validates and serializes a call, keeping injected credentials out of the request object.
static func encode(request: Request, base_url: String, defaults: Dictionary, token: String,
		validation: Validation = Validation.new()) -> Message:
	var origin := _base_pattern.search(base_url)
	if origin == null:
		validation.add("transport.base_url", "INVALID_URL", "absolute HTTP or HTTPS URL")
		return null
	var host := origin.get_string(1)
	if host.begins_with(".") or host.contains("..") \
			or (host.begins_with("[") and not host.substr(1, host.length() - 2).is_valid_ip_address()) \
			or (_ipv4_literal.search(host) != null and not host.is_valid_ip_address()):
		validation.add("transport.base_url", "INVALID_URL", "host or IP address")
		return null
	var port := origin.get_string(2)
	if port != "" and (int(port) < 1 or int(port) > 65535):
		validation.add("transport.base_url", "INVALID_PORT", "1..65535")
		return null
	var path := request.path
	if not path.begins_with("/") or path.begins_with("//") or _unsafe_path.search(path) != null:
		validation.add("request.path", "INVALID_PATH", "encoded path beginning with /")
		return null
	if request.method < 0 or request.method >= HTTPClient.METHOD_MAX:
		validation.add("request.method", "INVALID_METHOD", "HTTPClient.Method")
		return null

	var parameters := PackedStringArray()
	if not Parameters.append_query(parameters, request.query, validation):
		return null
	var message := Message.new()
	message.url = base_url.trim_suffix("/") + path
	if not parameters.is_empty():
		message.url += "?" + "&".join(parameters)

	var merged := {}
	if not _merge_headers(merged, defaults, validation, "transport.headers") \
			or not _merge_headers(merged, request.headers, validation, "request.headers"):
		return null
	if request.skip_auth:
		merged.erase("authorization")
	elif not token.is_empty() and not merged.has("authorization"):
		if _control.search(token) != null:
			validation.add("transport.bearer_token_provider", "INVALID_TOKEN", "token without control characters")
			return null
		merged["authorization"] = "Authorization: Bearer " + token
	if request.body is Form:
		var encoded := (request.body as Form).encode(validation)
		if encoded == null:
			return null
		message.body = encoded.body
		merged["content-type"] = "Content-Type: " + encoded.content_type
	elif request.body is PackedByteArray:
		message.body = request.body
		merged.get_or_add("content-type", "Content-Type: application/octet-stream")
	elif request.body != null:
		if not Parameters.is_json(request.body):
			validation.add("request.body", "INVALID_JSON_VALUE", "JSON-compatible value")
			return null
		message.body = JSON.stringify(request.body, "", true, true).to_utf8_buffer()
		merged.get_or_add("content-type", "Content-Type: application/json")
	message.headers = PackedStringArray(merged.values())
	return message


## Preserves headers, body and status when the server returned an HTTP error.
static func decode(result: int, status: int, response_headers: PackedStringArray,
		body: PackedByteArray, head := false) -> Response:
	var response := Response.new()
	response.engine_result = result
	response.status = status
	response.headers = response_headers
	response.raw = body
	response.failed_stage = Types.FailureStage.HTTP_RECEIVE
	match result:
		HTTPRequest.RESULT_TIMEOUT:
			response.error = "TIMEOUT"
			response.transport_failure = Failure.TIMEOUT
			response.validation.add("transport.timeout", "TIMEOUT")
		HTTPRequest.RESULT_BODY_SIZE_LIMIT_EXCEEDED:
			response.error = "BODY_TOO_LARGE"
			response.transport_failure = Failure.BODY_LIMIT
			response.validation.add("response.body", "BODY_TOO_LARGE")
		HTTPRequest.RESULT_REDIRECT_LIMIT_REACHED:
			response.error = "HTTP_ERROR"
			response.transport_failure = Failure.REDIRECT_LIMIT
			response.validation.add("response.status", "REDIRECT_DISABLED")
		HTTPRequest.RESULT_SUCCESS:
			if status == 0:
				response.error = "NETWORK"
				response.transport_failure = Failure.NO_RESPONSE
				response.validation.add("transport.connection", "NETWORK")
				return response
			if status < 100 or status > 599:
				response.error = "INVALID_RESPONSE"
				response.validation.add("response.status", "HTTP_STATUS_MISMATCH")
				return response
			if status < 200 or status >= 300:
				response.error = "HTTP_ERROR"
			if not head and status not in [204, 205, 304]:
				_decode_body(response)
			if status >= 200 and status < 300 and response.error == "INVALID_RESPONSE":
				response.failed_stage = Types.FailureStage.DESERIALIZATION
		_:
			response.error = "NETWORK"
			response.transport_failure = _network_failure(result)
			if response.transport_failure in [Failure.CONNECT, Failure.DNS, Failure.TLS]:
				response.failed_stage = Types.FailureStage.HTTP_SEND
			response.validation.add("transport.connection", "NETWORK")
	response.ok = response.error.is_empty()
	if response.ok:
		response.failed_stage = Types.FailureStage.NONE
	return response


## Godot can report additional diagnostics even when no HTTP status was received.
static func _network_failure(result: int) -> Failure:
	match result:
		HTTPRequest.RESULT_CANT_CONNECT: return Failure.CONNECT
		HTTPRequest.RESULT_CANT_RESOLVE: return Failure.DNS
		HTTPRequest.RESULT_CONNECTION_ERROR: return Failure.CONNECTION_LOST
		HTTPRequest.RESULT_TLS_HANDSHAKE_ERROR: return Failure.TLS
		HTTPRequest.RESULT_NO_RESPONSE: return Failure.NO_RESPONSE
		HTTPRequest.RESULT_CHUNKED_BODY_SIZE_MISMATCH: return Failure.INCOMPLETE_BODY
		HTTPRequest.RESULT_BODY_DECOMPRESS_FAILED: return Failure.DECOMPRESSION
		HTTPRequest.RESULT_DOWNLOAD_FILE_CANT_OPEN, HTTPRequest.RESULT_DOWNLOAD_FILE_WRITE_ERROR:
			return Failure.FILE_ACCESS
		_: return Failure.ENGINE_FAILURE


static func _decode_body(response: Response) -> void:
	if response.raw.is_empty():
		return
	var mime := response.media_type()
	if mime != "application/json" and not mime.ends_with("+json"):
		response.data = response.raw
		return
	var json := JSON.new()
	var text := response.raw.get_string_from_utf8()
	# Reject a truncated or lossy UTF-8 conversion, even if the remaining text parses.
	if text.to_utf8_buffer() != response.raw:
		response.validation.add("response.body", "INVALID_UTF8", "UTF-8 JSON")
	elif json.parse(text) != OK:
		response.json_error_line = json.get_error_line() + 1
		response.validation.add("response.body", "INVALID_JSON", "JSON")
	elif not Parameters.is_json(json.data):
		response.validation.add("response.body", "INVALID_JSON", "JSON")
	else:
		response.data = json.data
		return
	response.error = "INVALID_RESPONSE"


static func _merge_headers(output: Dictionary, source: Dictionary, validation: Validation, path: String) -> bool:
	for key: Variant in source:
		if not (key is String or key is StringName) or _header_name.search(str(key)) == null:
			validation.add(path, "INVALID_HEADER_NAME", "HTTP field name")
			return false
		var name := str(key).to_lower()
		if name in ["host", "content-length", "transfer-encoding"]:
			validation.add(Validation.field(path, str(key)), "RESERVED_HEADER")
			return false
		var value: Variant = source[key]
		var parts := PackedStringArray()
		for item: Variant in (value if value is Array else [value]):
			if item == null:
				continue
			if not Parameters.is_scalar(item):
				validation.add(Validation.field(path, str(key)), "TYPE_MISMATCH", "scalar")
				return false
			var text := Parameters.stringify(item)
			if _control.search(text) != null:
				validation.add(Validation.field(path, str(key)), "INVALID_HEADER_VALUE", "text without control characters")
				return false
			parts.append(text)
		if not parts.is_empty():
			output[name] = str(key) + ": " + ",".join(parts)
	return true
