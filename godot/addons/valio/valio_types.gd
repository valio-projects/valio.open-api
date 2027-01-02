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

## Stable data failures, independent of HTTP status and free of field names or values.
enum DataFailure {
	NONE, INVALID_JSON_VALUE, INVALID_UTF8, INVALID_JSON, UNSUPPORTED_MEDIA_TYPE,
	REQUEST_SCHEMA, RESPONSE_SCHEMA, INVALID_ADAPTER,
}

## Where this caller first failed, independent of the error category and terminal FAILED event.
enum FailureStage {
	NONE, VALIDATION, SERIALIZATION, HTTP_SEND, HTTP_RECEIVE, DESERIALIZATION, APPLICATION, JOIN,
}

## Ordered boundaries for one generated call. Only a shared read's owner sends HTTP.
enum OperationPhase {
	VALIDATION, SERIALIZATION, REQUEST, JOIN, HTTP_SEND, HTTP_RECEIVE, DESERIALIZATION, FAILED,
}

## Typed equivalents of the lowercase transport event codes.
enum DiagnosticCode {
	NONE, REQUEST_SENT, RESPONSE_RECEIVED, REQUEST_VALIDATION_FAILED, REQUEST_SERIALIZATION_FAILED,
	REQUEST_INTERCEPTOR_FAILED, TRANSPORT_FAILED, TIMEOUT, CANCELLED, RESPONSE_RECEIVE_FAILED,
	RESPONSE_INTERCEPTOR_FAILED, HTTP_ERROR, INVALID_JSON, RESPONSE_VALIDATION_FAILED, RESPONSE_PROCESSING_FAILED,
}

## Local failure details. Only diagnostic is safe to send to telemetry.
class CallFailure extends RefCounted:
	## Stable classification of the final failure.
	var code: DiagnosticCode
	## Detached read-only metadata without the native payload or exception text.
	var diagnostic: Dictionary
	## Original response, including the native result, validation and raw contents.
	var cause: Response

	func _init(source: Response) -> void:
		code = source._diagnostic_code
		diagnostic = source._diagnostic
		cause = source

## Detached snapshot. No request values, response content or user-supplied error text.
class OperationEvent extends RefCounted:
	var operation: String
	var operation_id: int
	var phase: OperationPhase
	var elapsed_ms: int
	var attempt: int
	var status := 0
	var error := ""
	var transport_failure: TransportFailure = TransportFailure.NONE
	var http_failure: HttpFailure = HttpFailure.NONE
	var data_failure: DataFailure = DataFailure.NONE
	var failed_stage: FailureStage = FailureStage.NONE
	var issue_code := ""
	var engine_result := -1
	var start_error: Error = OK
	var client_status := -1
	var json_error_line := 0
	var body_size_limit := -1
	var web_https_to_http := false

	func _init(call: OperationCall, stage: OperationPhase, elapsed: int, reply: Response) -> void:
		operation = call.operation
		operation_id = call.operation_id
		phase = stage
		elapsed_ms = elapsed
		attempt = call.attempt
		if reply != null:
			status = reply.metric_status()
			error = Response.metric_error_code(reply.error)
			transport_failure = reply.safe_transport_failure()
			http_failure = reply.http_failure()
			data_failure = reply.data_failure()
			failed_stage = reply.failed_stage
			issue_code = reply.issue_code()
			engine_result = reply.safe_engine_result()
			start_error = reply.safe_start_error()
			client_status = reply.safe_client_status()
			json_error_line = reply.safe_json_error_line()
			body_size_limit = maxi(-1, reply.body_size_limit)
			web_https_to_http = reply.web_https_to_http


## Per-invocation clock and signal, shared by the generated client and its transport.
class OperationCall extends RefCounted:
	static var _next_id := 0
	var operation_id: int
	var operation: String
	## Number of HTTP_SEND boundaries reached by this caller. A joined read stays at zero.
	var attempt := 0
	var _started_ms := Time.get_ticks_msec()
	var _timings: Dictionary[OperationPhase, int] = {}
	var _phases: Signal
	var _stage := FailureStage.APPLICATION
	var _diagnostics: _CallDiagnostics

	func _init(name: String, phases: Signal) -> void:
		_next_id += 1
		operation_id = _next_id
		operation = name if OperationDiagnostic.is_valid_operation(name) else ""
		_phases = phases

	## Attach the generated method and path template once, before either entry point checks its inputs.
	func observe_transport(method: String, path: String, observer: Signal) -> OperationCall:
		_diagnostics = _CallDiagnostics.new(operation, method, path, observer)
		return self

	## Only the HTTP adapter sees the final headers after middleware and credential injection.
	func dispatched(headers: PackedStringArray, accepted: bool) -> void:
		if _diagnostics != null:
			_diagnostics.dispatched(headers, accepted)

	## Drop the preceding exchange even if new middleware rejects the request before HTTP_SEND.
	func reset_exchange() -> void:
		_timings.erase(OperationPhase.HTTP_RECEIVE)
		_timings.erase(OperationPhase.HTTP_SEND)
		_stage = FailureStage.APPLICATION
		if _diagnostics != null:
			_diagnostics.reset_exchange()

	## Allocate a snapshot only when observed. An observer cannot mutate the live reply.
	func enter(stage: OperationPhase, reply: Response = null) -> void:
		var elapsed := Time.get_ticks_msec() - _started_ms
		# Live listeners see all attempts. The response describes only the final exchange.
		match stage:
			OperationPhase.VALIDATION: _stage = FailureStage.VALIDATION
			OperationPhase.SERIALIZATION: _stage = FailureStage.SERIALIZATION
			OperationPhase.REQUEST: _stage = FailureStage.APPLICATION
			OperationPhase.JOIN: _stage = FailureStage.JOIN
			OperationPhase.HTTP_SEND:
				reset_exchange()
				attempt += 1
				_stage = FailureStage.HTTP_SEND
			OperationPhase.HTTP_RECEIVE: _stage = FailureStage.HTTP_RECEIVE
		# An HTTP error can still have a declared payload. Keep its origin before decoding.
		if reply != null and not reply.ok and reply.failed_stage == FailureStage.NONE:
			reply.failed_stage = _stage
		if stage == OperationPhase.DESERIALIZATION:
			_stage = FailureStage.DESERIALIZATION
		_timings[stage] = elapsed
		if _diagnostics != null and reply != null:
			if stage == OperationPhase.HTTP_RECEIVE:
				_diagnostics.received(reply)
			elif stage == OperationPhase.FAILED:
				_diagnostics.failed(reply)
		if not _phases.is_null() and _phases.has_connections():
			_phases.emit(OperationEvent.new(self, stage, elapsed, reply))

	## Attach this caller's own timing data after model decoding, including shared reads.
	func finish(reply: Response) -> void:
		# A custom adapter may reuse a response object across different operations.
		if reply._diagnostic_code != DiagnosticCode.NONE:
			reply._diagnostic_code = DiagnosticCode.NONE
			reply._diagnostic = {}
		if reply.ok:
			reply.failed_stage = FailureStage.NONE
		else:
			enter(OperationPhase.FAILED, reply)
		reply.operation_id = operation_id
		reply.attempt = attempt
		reply.elapsed_ms = Time.get_ticks_msec() - _started_ms
		reply.phase_timings = _timings.duplicate()


## Per-invocation allowlist. Retain only detached scalar metadata for the active attempt.
class _CallDiagnostics extends RefCounted:
	const MONTHS := ["Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec"]
	const WEEKDAYS := ["Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat"]
	const MAX_SAFE_INTEGER := 9007199254740991
	static var _uuid := RegEx.create_from_string(r"(?i)^(?!00000000-0000-0000-0000-000000000000)[a-f0-9]{8}-(?:[a-f0-9]{4}-){3}[a-f0-9]{12}\z")
	static var _trace := RegEx.create_from_string(r"(?i)^(?!0{32})[a-f0-9]{32}\z")
	static var _parent := RegEx.create_from_string(r"(?i)^(?!ff)[a-f0-9]{2}-([a-f0-9]{32})-(?!0{16})[a-f0-9]{16}-[a-f0-9]{2}\z")
	static var _seconds := RegEx.create_from_string(r"^[0-9]+\z")
	static var _http_date := RegEx.create_from_string(
			r"^([A-Z][a-z]{2}), ([0-9]{2}) ([A-Z][a-z]{2}) ([0-9]{4}) ([01][0-9]|2[0-3]):([0-5][0-9]):([0-5][0-9]) GMT\z")
	var _observer: Signal
	var _contract: Dictionary
	var _exchange := {}

	func _init(operation: String, method: String, path: String, observer: Signal) -> void:
		_observer = observer
		_contract = {"operationId": operation, "method": method, "path": path}

	func reset_exchange() -> void:
		_exchange.clear()

	func dispatched(headers: PackedStringArray, accepted: bool) -> void:
		_headers(headers, false)
		if accepted:
			_report("transport", DiagnosticCode.REQUEST_SENT)

	func received(reply: Response) -> void:
		_response(reply)
		if reply.metric_status() != 0 and reply.engine_result == HTTPRequest.RESULT_SUCCESS:
			_report("response-receive", DiagnosticCode.RESPONSE_RECEIVED)

	## Read only top-level fields on dictionaries that accept string keys, including custom adapters.
	func _response(reply: Response) -> void:
		if reply.metric_status() != 0:
			_exchange["status"] = reply.metric_status()
		_headers(reply.headers, true)
		if reply.data is Dictionary and reply.data.get_typed_key_builtin() in [TYPE_NIL, TYPE_STRING, TYPE_STRING_NAME]:
			for key: String in ["requestId", "responseId", "traceId"]:
				if not _exchange.has(key):
					_id(key, reply.data.get(key))

	func _headers(headers: PackedStringArray, response: bool) -> void:
		var parent := ""
		var direct_trace := ""
		var after := ""
		var after_count := 0
		var date := ""
		for header: String in headers:
			var separator := header.find(":")
			if separator < 1:
				continue
			match header.left(separator).strip_edges().to_lower():
				"x-request-id": _id("requestId", header.substr(separator + 1).strip_edges())
				"x-response-id" when response: _id("responseId", header.substr(separator + 1).strip_edges())
				"x-trace-id": direct_trace = header.substr(separator + 1).strip_edges()
				"traceparent": parent = header.substr(separator + 1).strip_edges()
				"retry-after" when response:
					after_count += 1
					after = header.substr(separator + 1).strip_edges()
				"date" when response: date = header.substr(separator + 1).strip_edges()
		if not direct_trace.is_empty():
			_id("traceId", direct_trace)
		elif parent.length() == 55:
			var parsed := _parent.search(parent)
			if parsed != null:
				_id("traceId", parsed.get_string(1))
		if response:
			_exchange.erase("retryAfterSeconds")
			if after_count == 1:
				var seconds := _retry_seconds(after, date)
				if seconds >= 0:
					_exchange["retryAfterSeconds"] = seconds

	## Project Retry-After to whole seconds without scheduling retries or keeping the header text.
	static func _retry_seconds(after: String, date: String) -> int:
		if _seconds.search(after) != null:
			var digits := after.lstrip("0")
			if digits.length() > 16:
				return -1
			var seconds := 0 if digits.is_empty() else int(digits)
			return seconds if seconds <= MAX_SAFE_INTEGER else -1
		var target := _timestamp(after)
		if not is_finite(target):
			return -1
		var source := _timestamp(date)
		if not is_finite(source):
			source = Time.get_unix_time_from_system()
		return maxi(0, ceili(target - source))

	## Construct a valid first of the month, then verify the day and weekday without engine errors.
	static func _timestamp(text: String) -> float:
		if text.length() != 29:
			return NAN
		var fields := _http_date.search(text)
		if fields == null:
			return NAN
		var month := MONTHS.find(fields.get_string(3)) + 1
		var day := int(fields.get_string(2))
		if month == 0 or day < 1 or day > 31:
			return NAN
		var stamp := Time.get_unix_time_from_datetime_dict({
			"year": int(fields.get_string(4)), "month": month, "day": 1,
			"hour": int(fields.get_string(5)), "minute": int(fields.get_string(6)), "second": int(fields.get_string(7))
		}) + (day - 1) * 86400
		var actual := Time.get_datetime_dict_from_unix_time(stamp)
		if actual.day != day or WEEKDAYS[actual.weekday] != fields.get_string(1):
			return NAN
		return float(stamp)

	func _id(key: String, value: Variant) -> void:
		if value is String:
			var pattern := _trace if key == "traceId" else _uuid
			if value.length() <= 36 and pattern.search(value) != null:
				_exchange[key] = value

	## Keep protocol, codec and model failures distinct even when Godot uses one legacy error string.
	func failed(reply: Response) -> void:
		_response(reply)
		if reply.error == "CANCELLED":
			_report("transport", DiagnosticCode.CANCELLED, reply)
		elif reply.error == "TIMEOUT" or reply.transport_failure == TransportFailure.TIMEOUT:
			_report("transport", DiagnosticCode.TIMEOUT, reply)
		elif reply.failed_stage == FailureStage.HTTP_SEND or reply.start_error != OK:
			_report("transport", DiagnosticCode.TRANSPORT_FAILED, reply)
		elif reply.error == "BODY_TOO_LARGE" or reply.transport_failure in [
				TransportFailure.INCOMPLETE_BODY, TransportFailure.BODY_LIMIT, TransportFailure.DECOMPRESSION,
				TransportFailure.FILE_ACCESS]:
			_report("response-receive", DiagnosticCode.RESPONSE_RECEIVE_FAILED, reply)
		elif reply.error == "NETWORK":
			if reply.metric_status() != 0:
				_report("response-receive", DiagnosticCode.RESPONSE_RECEIVE_FAILED, reply)
			else:
				_report("transport", DiagnosticCode.TRANSPORT_FAILED, reply)
		elif reply.failed_stage == FailureStage.SERIALIZATION:
			_report("request-serialization", DiagnosticCode.REQUEST_SERIALIZATION_FAILED, reply)
		elif reply.issue_code() == "INVALID_HANDLER":
			if reply.error == "INVALID_REQUEST":
				_report("request-interceptor", DiagnosticCode.REQUEST_INTERCEPTOR_FAILED, reply)
			else:
				_report("response-interceptor", DiagnosticCode.RESPONSE_INTERCEPTOR_FAILED, reply)
		elif reply.error == "INVALID_REQUEST":
			_report("request-validation", DiagnosticCode.REQUEST_VALIDATION_FAILED, reply)
		else:
			var http := reply.error == "HTTP_ERROR" or reply.metric_status() >= 300
			if http:
				_report("http", DiagnosticCode.HTTP_ERROR, reply)
			match reply.data_failure():
				DataFailure.INVALID_JSON, DataFailure.INVALID_UTF8:
					_report("response-json", DiagnosticCode.INVALID_JSON, reply)
				DataFailure.RESPONSE_SCHEMA, DataFailure.UNSUPPORTED_MEDIA_TYPE:
					_report("response-validation", DiagnosticCode.RESPONSE_VALIDATION_FAILED, reply)
				_ when not http:
					_report("response-processing", DiagnosticCode.RESPONSE_PROCESSING_FAILED, reply)

	func _report(stage: String, code: DiagnosticCode, failure: Response = null) -> void:
		var observed := not _observer.is_null() and _observer.has_connections()
		if not observed and failure == null:
			return
		var diagnostic := _contract.merged(_exchange)
		diagnostic["stage"] = stage
		diagnostic["code"] = str(DiagnosticCode.find_key(code)).to_lower()
		diagnostic.make_read_only()
		if failure != null:
			failure._diagnostic_code = code
			failure._diagnostic = diagnostic
		if observed:
			_observer.emit(diagnostic)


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
	## Number of HTTP_SEND boundaries reached by the generated caller.
	var attempt := 0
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
	## HTTPClient.Status sampled before aborting an active request. Unknown otherwise.
	var client_status := -1
	## One-based JSON parse error line. Zero when no syntax error was reported.
	var json_error_line := 0
	## Configured HTTP response byte limit, or -1 without an active limit.
	var body_size_limit := -1
	## An HTTPS document requested HTTP. The browser may allow, upgrade or reject it.
	var web_https_to_http := false
	## Stable diagnosis from the transport, with a browser hint when available.
	var transport_failure: TransportFailure = TransportFailure.NONE
	## First failed stage of the final attempt. A later model check cannot replace a wire failure.
	var failed_stage: FailureStage = FailureStage.NONE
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
	var _diagnostic_code := DiagnosticCode.NONE
	var _diagnostic: Dictionary

	## Construct on demand so the original response never retains a reference cycle.
	func call_failure() -> CallFailure:
		return CallFailure.new(self) if _diagnostic_code != DiagnosticCode.NONE else null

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
		var value: Variant = _header(name)
		return value if value != null else ""

	## Check presence independently from the value. An empty field is still present.
	func require_header(name: String) -> bool:
		if _header(name) != null:
			return true
		ok = false
		error = "INVALID_RESPONSE"
		validation.add(Validation.field("response.headers", name), "REQUIRED", "HTTP header")
		return false

	func _header(name: String) -> Variant:
		var normalized := name.to_lower()
		for header: String in headers:
			var separator := header.find(":")
			if separator >= 0 and header.left(separator).strip_edges().to_lower() == normalized:
				return header.substr(separator + 1).strip_edges()
		return null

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

	## Report the first structural failure without copying paths, expectations or custom text.
	func data_failure() -> DataFailure:
		if error != "INVALID_REQUEST" and error != "INVALID_RESPONSE":
			return DataFailure.NONE
		if validation == null or validation.issues.is_empty() or validation.issues[0] == null:
			return DataFailure.INVALID_ADAPTER
		var issue := validation.issues[0]
		match issue.code:
			"INVALID_JSON_VALUE": return DataFailure.INVALID_JSON_VALUE
			"INVALID_UTF8": return DataFailure.INVALID_UTF8
			"INVALID_JSON": return DataFailure.INVALID_JSON
			"UNSUPPORTED_MEDIA_TYPE": return DataFailure.UNSUPPORTED_MEDIA_TYPE
			"MISSING_VALIDATION", "MISSING_RESPONSE", "HTTP_STATUS_MISMATCH": return DataFailure.INVALID_ADAPTER
		if issue.path.begins_with("transport."):
			return DataFailure.NONE
		return DataFailure.REQUEST_SCHEMA if error == "INVALID_REQUEST" else DataFailure.RESPONSE_SCHEMA

	## A fixed machine-readable detail. Never forward a custom code, path or parser message.
	func issue_code() -> String:
		match transport_failure:
			TransportFailure.WEB_REJECTED: return "WEB_REJECTED"
			TransportFailure.WEB_OFFLINE: return "WEB_OFFLINE"
			TransportFailure.WEB_CSP_BLOCKED: return "WEB_CSP_BLOCKED"
		if start_error != OK:
			match start_error:
				ERR_INVALID_PARAMETER: return "ERR_INVALID_PARAMETER"
				ERR_UNCONFIGURED: return "ERR_UNCONFIGURED"
				ERR_BUSY: return "ERR_BUSY"
				ERR_CANT_CONNECT: return "ERR_CANT_CONNECT"
				ERR_CANT_RESOLVE: return "ERR_CANT_RESOLVE"
				_: return "START_FAILED"
		match engine_result:
			HTTPRequest.RESULT_CANT_CONNECT: return "RESULT_CANT_CONNECT"
			HTTPRequest.RESULT_CANT_RESOLVE: return "RESULT_CANT_RESOLVE"
			HTTPRequest.RESULT_CONNECTION_ERROR: return "RESULT_CONNECTION_ERROR"
			HTTPRequest.RESULT_TLS_HANDSHAKE_ERROR: return "RESULT_TLS_HANDSHAKE_ERROR"
			HTTPRequest.RESULT_NO_RESPONSE: return "RESULT_NO_RESPONSE"
			HTTPRequest.RESULT_CHUNKED_BODY_SIZE_MISMATCH: return "RESULT_CHUNKED_BODY_SIZE_MISMATCH"
			HTTPRequest.RESULT_BODY_SIZE_LIMIT_EXCEEDED: return "RESULT_BODY_SIZE_LIMIT_EXCEEDED"
			HTTPRequest.RESULT_BODY_DECOMPRESS_FAILED: return "RESULT_BODY_DECOMPRESS_FAILED"
			HTTPRequest.RESULT_REQUEST_FAILED: return "RESULT_REQUEST_FAILED"
			HTTPRequest.RESULT_DOWNLOAD_FILE_CANT_OPEN: return "RESULT_DOWNLOAD_FILE_CANT_OPEN"
			HTTPRequest.RESULT_DOWNLOAD_FILE_WRITE_ERROR: return "RESULT_DOWNLOAD_FILE_WRITE_ERROR"
			HTTPRequest.RESULT_REDIRECT_LIMIT_REACHED: return "RESULT_REDIRECT_LIMIT_REACHED"
			HTTPRequest.RESULT_TIMEOUT: return "RESULT_TIMEOUT"
		if validation == null or validation.issues.is_empty() or validation.issues[0] == null:
			return ""
		var code := validation.issues[0].code
		match code:
			"INVALID_URL", "INVALID_PORT", "INVALID_PATH", "INVALID_METHOD", "INVALID_HANDLER", "INVALID_TOKEN", \
			"INVALID_QUERY_KEY", "INVALID_QUERY_LIST", "INVALID_HEADER_NAME", "INVALID_HEADER_VALUE", "RESERVED_HEADER", \
			"INVALID_FIELD_NAME", "INVALID_FILE_FIELD", "INVALID_FILENAME", "INVALID_CONTENT_TYPE", \
			"INVALID_JSON_VALUE", "INVALID_UTF8", "INVALID_JSON", "UNSUPPORTED_MEDIA_TYPE", "TYPE_MISMATCH", \
			"REQUIRED", "NULL_NOT_ALLOWED", "INVALID_INTEGER", "INVALID_NUMBER", "NOT_FINITE", "MAX_DEPTH", \
			"MIN_LENGTH", "MAX_LENGTH", "ENUM", "OUT_OF_RANGE", "VALUE_NEGATIVE", "DISCRIMINATOR_INVALID", \
			"DISCRIMINATOR_REQUIRED", "ONE_OF_AMBIGUOUS", "ONE_OF_NO_MATCH", "ANY_OF_NO_MATCH", \
			"ALL_OF_MISMATCH", "COMPOSITION_CONFLICT", "HTTP_STATUS_MISMATCH", "MISSING_VALIDATION", \
			"MISSING_RESPONSE", "START_FAILED", "TIMEOUT", "NETWORK", "BODY_TOO_LARGE", "REDIRECT_DISABLED":
				return code
			_:
				return "OTHER"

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

	## Failure at the adapter boundary, including direct sends without an OperationCall.
	static func adapter_failure(code: String, path := "", reason := "", expected := "") -> Response:
		var reply := Response.new(code, path, reason, expected)
		reply.failed_stage = FailureStage.APPLICATION
		return reply

	## Represents a custom transport that returned null instead of a response.
	static func missing() -> Response:
		return adapter_failure("INVALID_RESPONSE", "response", "MISSING_RESPONSE", "Response")

	## Bound custom transport statuses to the HTTP range before publishing them.
	func metric_status() -> int:
		return status if status >= 100 and status <= 599 else 0

	## Classifies this response without exposing arbitrary application or server error text.
	func metric_error() -> String:
		return metric_error_code(error)

	## Keep custom transport values within the documented categories.
	func safe_transport_failure() -> TransportFailure:
		if transport_failure < TransportFailure.NONE or transport_failure > TransportFailure.WEB_CSP_BLOCKED:
			return TransportFailure.ENGINE_FAILURE
		return transport_failure

	## Preserve only Godot's HTTPRequest.Result values in detached snapshots.
	func safe_engine_result() -> int:
		return engine_result if engine_result >= HTTPRequest.RESULT_SUCCESS and engine_result <= HTTPRequest.RESULT_TIMEOUT else -1

	## Guard against arbitrary integer values cast to Error by custom adapters.
	func safe_start_error() -> Error:
		return start_error if start_error >= OK and start_error <= ERR_PRINTER_ON_FIRE else FAILED

	## A cancelled HTTPRequest resets its internal client before completion.
	func safe_client_status() -> int:
		return client_status if client_status >= HTTPClient.STATUS_DISCONNECTED and client_status <= HTTPClient.STATUS_TLS_HANDSHAKE_ERROR else -1

	## Any reported line must fit in the original response bytes.
	func safe_json_error_line() -> int:
		return json_error_line if json_error_line > 0 and json_error_line <= raw.size() + 1 else 0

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
	## Count of HTTP_SEND phases for this caller, including any external retry decorator.
	var attempt: int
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
	## Structural failure category independent of the status and transport.
	var data_failure: DataFailure
	## First failed stage, or NONE when this call succeeded.
	var failed_stage: FailureStage
	## Godot HTTPRequest completion code or -1 before dispatch or when unknown.
	var engine_result: int
	## Godot error returned by the initial dispatch, normalized to a known error.
	var start_error: Error
	## Safe engine or validation code, without arbitrary issue text.
	var issue_code: String
	## HTTPClient.Status before local cancellation or timeout, or -1 when unknown.
	var client_status: int
	## One-based JSON syntax error line, or zero when absent.
	var json_error_line: int
	## Configured HTTP response byte limit, or -1 when unavailable.
	var body_size_limit: int
	## Observed scheme combination, independent of the browser's blocking decision.
	var web_https_to_http: bool

	## Copies safe scalar fields and phase timings from [param response] under the static contract [param name].
	func _init(name: String, response: Response) -> void:
		operation = name if is_valid_operation(name) else ""
		operation_id = response.operation_id
		elapsed_ms = response.elapsed_ms
		phase_timings = response.phase_timings.duplicate()
		attempt = response.attempt
		ok = response.ok
		status = response.metric_status()
		error = Response.metric_error_code(response.error)
		duration_ms = maxi(0, response.duration_ms)
		if response.validation != null:
			issue_count = mini(Validation.MAX_ISSUES, response.validation.issues.size())
		response_bytes = response.raw.size()
		transport_failure = response.safe_transport_failure()
		http_failure = response.http_failure()
		data_failure = response.data_failure()
		failed_stage = response.failed_stage
		issue_code = response.issue_code()
		engine_result = response.safe_engine_result()
		start_error = response.safe_start_error()
		client_status = response.safe_client_status()
		json_error_line = response.safe_json_error_line()
		body_size_limit = maxi(-1, response.body_size_limit)
		web_https_to_http = response.web_https_to_http

	## Use only IDs from the contract. A user-provided value could resemble an identifier.
	static func is_valid_operation(name: String) -> bool:
		return name.length() <= 128 and _operation_name.search(name) != null
