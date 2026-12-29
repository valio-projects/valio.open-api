extends RefCounted
## HTTP values shared by the client, middleware and wire codec.

const Form := preload("valio_form.gd")
const Validation := preload("valio_validation.gd")

## Diagnostics independent of the legacy response error and the actual HTTP status.
enum TransportFailure {
	NONE, START_FAILED, CONNECT, DNS, CONNECTION_LOST, TLS, NO_RESPONSE,
	INCOMPLETE_BODY, BODY_LIMIT, DECOMPRESSION, FILE_ACCESS, REDIRECT_LIMIT,
	TIMEOUT, ENGINE_FAILURE, WEB_REJECTED, WEB_OFFLINE, WEB_CSP_BLOCKED,
}

## Status categories remain available even when the response body could not be decoded.
enum HttpFailure {
	NONE, REDIRECT, BAD_REQUEST, AUTHENTICATION_REQUIRED, FORBIDDEN, NOT_FOUND,
	METHOD_NOT_ALLOWED, REQUEST_TIMEOUT, CONFLICT, GONE, PRECONDITION_FAILED,
	PAYLOAD_TOO_LARGE, UNSUPPORTED_MEDIA_TYPE, UNPROCESSABLE_CONTENT, RATE_LIMITED,
	CLIENT_ERROR, SERVER_ERROR, BAD_GATEWAY, SERVICE_UNAVAILABLE, GATEWAY_TIMEOUT,
}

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
	## Godot HTTPRequest completion result, or -1 before dispatch and on local cancellation.
	var engine_result := -1
	## Godot request_raw return code when the call failed to start.
	var start_error: Error = OK
	## Stable diagnosis from the transport, with a browser hint when available.
	var transport_failure: TransportFailure = TransportFailure.NONE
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
		return header_value("content-type").get_slice(";", 0).strip_edges().to_lower()

	## First wire value for a case-insensitive header name, or empty when unavailable.
	func header_value(name: String) -> String:
		var normalized := name.to_lower()
		for header: String in headers:
			var separator := header.find(":")
			if separator >= 0 and header.left(separator).strip_edges().to_lower() == normalized:
				return header.substr(separator + 1).strip_edges()
		return ""

	## Classifies the wire status independently of media type, HTTPRequest result and OpenAPI schema.
	func http_failure() -> HttpFailure:
		match status:
			400: return HttpFailure.BAD_REQUEST
			401: return HttpFailure.AUTHENTICATION_REQUIRED
			403: return HttpFailure.FORBIDDEN
			404: return HttpFailure.NOT_FOUND
			405: return HttpFailure.METHOD_NOT_ALLOWED
			408: return HttpFailure.REQUEST_TIMEOUT
			409: return HttpFailure.CONFLICT
			410: return HttpFailure.GONE
			412, 428: return HttpFailure.PRECONDITION_FAILED
			413: return HttpFailure.PAYLOAD_TOO_LARGE
			415: return HttpFailure.UNSUPPORTED_MEDIA_TYPE
			422: return HttpFailure.UNPROCESSABLE_CONTENT
			429: return HttpFailure.RATE_LIMITED
			502: return HttpFailure.BAD_GATEWAY
			503: return HttpFailure.SERVICE_UNAVAILABLE
			504: return HttpFailure.GATEWAY_TIMEOUT
			_:
				if status >= 500 and status < 600:
					return HttpFailure.SERVER_ERROR
				if status >= 400 and status < 500:
					return HttpFailure.CLIENT_ERROR
				if status >= 300 and status < 400 and status != 304:
					return HttpFailure.REDIRECT
				return HttpFailure.NONE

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


## Detached snapshot for the generated client's operation_diagnosed signal.
## Only the static contract ID and fixed categories may supply text.
class OperationDiagnostic extends RefCounted:
	## Accepted shape of a static operation identifier.
	static var _operation_id := RegEx.create_from_string(r"^[A-Za-z_][A-Za-z0-9_.-]*\z")

	## Static operation ID or an empty string when the supplied ID is malformed.
	var operation: String
	## True only when transport and schema decoding both succeeded.
	var ok: bool
	## HTTP status in 100..599 or zero if no HTTP status was available.
	var status: int
	## Closed error category, empty on success. Never derived from the response body.
	var error: String
	## Nonnegative elapsed transport time in milliseconds.
	var duration_ms: int
	## Number of schema issues, bounded by the validation budget.
	var issue_count: int
	## Size of buffered response bytes, excluding headers. Zero when no bytes were buffered.
	var response_bytes: int
	## Transport diagnosis after checking the enumeration range.
	var transport_failure: TransportFailure
	## HTTP category derived from the response status.
	var http_failure: HttpFailure
	## Godot HTTPRequest completion code or -1 before dispatch or when unknown.
	var engine_result: int
	## Godot error returned by the initial dispatch, normalized to a known error.
	var start_error: Error

	## Copies only safe scalars from [param response] under the static contract name [param operation_id].
	func _init(operation_id: String, response: Response) -> void:
		operation = operation_id if is_valid_operation(operation_id) else ""
		ok = response.ok
		status = response.status if response.status >= 100 and response.status <= 599 else 0
		error = Response.metric_error_code(response.error)
		duration_ms = maxi(0, response.duration_ms)
		if response.validation != null:
			issue_count = mini(Validation.MAX_ISSUES, response.validation.issues.size())
		response_bytes = response.raw.size()
		transport_failure = response.transport_failure
		if transport_failure < TransportFailure.NONE or transport_failure > TransportFailure.WEB_CSP_BLOCKED:
			transport_failure = TransportFailure.ENGINE_FAILURE
		http_failure = response.http_failure()
		engine_result = response.engine_result
		if engine_result < HTTPRequest.RESULT_SUCCESS or engine_result > HTTPRequest.RESULT_TIMEOUT:
			engine_result = -1
		start_error = response.start_error
		if start_error < OK or start_error > ERR_PRINTER_ON_FIRE:
			start_error = FAILED

	## Use only IDs from the contract. A user-provided value could resemble an identifier.
	static func is_valid_operation(operation_id: String) -> bool:
		return operation_id.length() <= 128 and _operation_id.search(operation_id) != null
