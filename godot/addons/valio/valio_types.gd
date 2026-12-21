extends RefCounted
## HTTP values shared by the client, middleware and wire codec.

const Form := preload("valio_form.gd")
const Validation := preload("valio_validation.gd")

## A typed call. Middleware operates on a private copy for each send.
class Request extends RefCounted:
	var method: HTTPClient.Method
	var path: String
	var query: Dictionary
	var headers: Dictionary
	var body: Variant
	## Suppress both the bearer provider and any Authorization header.
	var skip_auth := false
	## Application metadata shared by this call's handlers, never serialized.
	var context: Dictionary = {}

	func _init(verb := HTTPClient.METHOD_GET, route := "", parameters: Dictionary = {},
			request_headers: Dictionary = {}, payload: Variant = null) -> void:
		method = verb
		path = route
		query = parameters
		headers = request_headers
		body = payload

	## Isolates in-flight mutations from callers and simultaneous sends.
	func copy() -> Request:
		var payload: Variant = body
		if body is Form:
			payload = body.copy()
		elif body is Dictionary or body is Array:
			payload = body.duplicate(true)
		elif body is PackedByteArray:
			payload = body.duplicate()
		var result := Request.new(method, path, query.duplicate(true), headers.duplicate(true), payload)
		result.skip_auth = skip_auth
		result.context = context.duplicate(true)
		return result


## One completed request, including the original payload for non-2xx and decoding failures.
class Response extends RefCounted:
	## True for successfully decoded 2xx responses, including empty responses.
	var ok := false
	## HTTP status, or zero when no HTTP response was received.
	var status := 0
	## Parsed JSON, binary bytes, or null. Generated clients preserve this value on HTTP errors.
	var data: Variant
	## Error payload decoded by the generated client against the matching non-2xx schema.
	var error_data: Variant
	## True for a decoded error payload, including a declared JSON null.
	var has_error_data := false
	## Elapsed transport time in milliseconds, including middleware and network I/O.
	var duration_ms := 0
	## Stable error code without request or response content. Empty on success.
	var error := ""
	## Structural issues for this call only. Generated clients may add model diagnostics.
	var validation: Validation = Validation.new()
	## Original response bytes before JSON decoding.
	var raw := PackedByteArray()
	## Response headers in wire order, preserving repeated names.
	var headers := PackedStringArray()

	func _init(code := "", path := "", reason := "", expected := "") -> void:
		error = code
		if not path.is_empty():
			validation.add(path, reason if not reason.is_empty() else code, expected)

	## Distinguishes empty responses from JSON null, including custom transports that only set data.
	func has_body() -> bool:
		return data != null or not raw.is_empty()

	## Normalized response media type, without optional parameters such as charset.
	func media_type() -> String:
		for header in headers:
			if header.get_slice(":", 0).strip_edges().to_lower() == "content-type":
				return header.get_slice(":", 1).get_slice(";", 0).strip_edges().to_lower()
		return ""

	## Checks whether a generated client may decode the payload for the actual HTTP status.
	func can_decode() -> bool:
		if status < 100 or status > 599:
			return false
		if validation == null or not validation.ok:
			return false
		if status >= 200 and status < 300:
			return ok and error.is_empty()
		return not ok and error in ["", "HTTP_ERROR"]

	## Called only when decoding was skipped. Preserve transport failures and reject inconsistent adapters.
	func normalize_failure() -> void:
		if validation == null:
			validation = Validation.new()
			validation.add("response.validation", "MISSING_VALIDATION", "Validation")
		elif not ok and not error.is_empty():
			return
		elif validation.ok:
			validation.add("response.status", "HTTP_STATUS_MISMATCH")
		ok = false
		error = "INVALID_RESPONSE"
		has_error_data = false
		error_data = null

	## Represents a custom transport that returned null instead of a response.
	static func missing() -> Response:
		return Response.new("INVALID_RESPONSE", "response", "MISSING_RESPONSE", "Response")

	## Classifies this response without exposing arbitrary application or server error text.
	func metric_error() -> String:
		return metric_error_code(error)

	## Allows only the transport's fixed error codes in signals and metric series.
	static func metric_error_code(code: String) -> String:
		match code:
			"", "HTTP_ERROR", "INVALID_REQUEST", "INVALID_RESPONSE", "NETWORK", "TIMEOUT", "BODY_TOO_LARGE", "CANCELLED":
				return code
			_:
				return "OTHER"
