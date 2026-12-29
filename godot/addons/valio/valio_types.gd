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

## Ordered boundaries for one generated call. Only a shared read's owner sends HTTP.
enum OperationPhase {
	VALIDATION, SERIALIZATION, REQUEST, JOIN, HTTP_SEND, HTTP_RECEIVE, DESERIALIZATION, FAILED,
}

## Detached snapshot. No request values, response content or user-supplied error text.
class OperationEvent extends RefCounted:
	var operation: String
	var operation_id: int
	var phase: OperationPhase
	var elapsed_ms: int
	var status := 0
	var error := ""
	var transport_failure: TransportFailure = TransportFailure.NONE
	var http_failure: HttpFailure = HttpFailure.NONE

	func _init(call: OperationCall, stage: OperationPhase, elapsed: int, reply: Response) -> void:
		operation = call.operation
		operation_id = call.operation_id
		phase = stage
		elapsed_ms = elapsed
		if reply != null:
			status = reply.status if reply.status >= 100 and reply.status <= 599 else 0
			error = Response.metric_error_code(reply.error)
			transport_failure = reply.safe_transport_failure()
			http_failure = reply.http_failure()


## Per-invocation clock and signal, shared by the generated client and its transport.
class OperationCall extends RefCounted:
	static var _next_id := 0
	var operation_id: int
	var operation: String
	var _started_ms := Time.get_ticks_msec()
	var _timings: Dictionary[OperationPhase, int] = {}
	var _phases: Signal

	func _init(name: String, phases: Signal) -> void:
		_next_id += 1
		operation_id = _next_id
		operation = name if OperationDiagnostic.is_valid_operation(name) else ""
		_phases = phases

	## Allocate a snapshot only when observed. An observer cannot mutate the live reply.
	func enter(stage: OperationPhase, reply: Response = null) -> void:
		var elapsed := Time.get_ticks_msec() - _started_ms
		# Live listeners see all attempts. The response describes only the final exchange.
		if stage == OperationPhase.HTTP_SEND:
			_timings.erase(OperationPhase.HTTP_RECEIVE)
			_timings.erase(OperationPhase.HTTP_SEND)
		_timings[stage] = elapsed
		if not _phases.is_null() and _phases.has_connections():
			_phases.emit(OperationEvent.new(self, stage, elapsed, reply))

	## Attach this caller's own timing data after model decoding, including shared reads.
	func finish(reply: Response) -> void:
		if not reply.ok:
			enter(OperationPhase.FAILED, reply)
		reply.operation_id = operation_id
		reply.elapsed_ms = Time.get_ticks_msec() - _started_ms
		reply.phase_timings = _timings.duplicate()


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
	## Process-local generated call number. Zero for direct transport calls.
	var operation_id := 0
	## Elapsed time since entering the generated method, including model conversion.
	var elapsed_ms := 0
	## Entry time for each observed phase relative to the generated call's start.
	var phase_timings: Dictionary[OperationPhase, int] = {}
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

	## Keep custom transport values within the documented categories.
	func safe_transport_failure() -> TransportFailure:
		if transport_failure < TransportFailure.NONE or transport_failure > TransportFailure.WEB_CSP_BLOCKED:
			return TransportFailure.ENGINE_FAILURE
		return transport_failure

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
	static var _operation_name := RegEx.create_from_string(r"^[A-Za-z_][A-Za-z0-9_.-]*\z")

	## Static operation ID or an empty string when the supplied ID is malformed.
	var operation: String
	## Local invocation identity and a detached copy of its stage entry times.
	var operation_id: int
	var elapsed_ms: int
	var phase_timings: Dictionary[OperationPhase, int]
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

	## Copies safe scalar fields and phase timings from [param response] under the static contract [param name].
	func _init(name: String, response: Response) -> void:
		operation = name if is_valid_operation(name) else ""
		operation_id = response.operation_id
		elapsed_ms = response.elapsed_ms
		phase_timings = response.phase_timings.duplicate()
		ok = response.ok
		status = response.status if response.status >= 100 and response.status <= 599 else 0
		error = Response.metric_error_code(response.error)
		duration_ms = maxi(0, response.duration_ms)
		if response.validation != null:
			issue_count = mini(Validation.MAX_ISSUES, response.validation.issues.size())
		response_bytes = response.raw.size()
		transport_failure = response.safe_transport_failure()
		http_failure = response.http_failure()
		engine_result = response.engine_result
		if engine_result < HTTPRequest.RESULT_SUCCESS or engine_result > HTTPRequest.RESULT_TIMEOUT:
			engine_result = -1
		start_error = response.start_error
		if start_error < OK or start_error > ERR_PRINTER_ON_FIRE:
			start_error = FAILED

	## Use only IDs from the contract. A user-provided value could resemble an identifier.
	static func is_valid_operation(name: String) -> bool:
		return name.length() <= 128 and _operation_name.search(name) != null
