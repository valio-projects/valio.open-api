extends SceneTree
## Exercise a generated client with real HTTP, a retry decorator and explicit adapter failures.

const Http := preload("res://addons/valio/valio_http.gd")
const Api := preload("res://client/api_client.gd")
const REQUEST := "2a3244b0-23c1-4ad0-a878-d10751aa45e2"
const RESPONSE := "fe87eb5f-67f3-484c-8091-511a854cacb8"
const TRACE := "af013aca96414ff6ae62c6444a16d17d"

var _events: Array[Dictionary] = []
var _failed := false


class Retry extends Http:
	func request_operation(operation: OperationCall, method: HTTPClient.Method, path: String,
			query: Dictionary, request_headers: Dictionary, body: Variant) -> Response:
		var source := Request.new(method, path, query, request_headers, body)
		source.headers["X-Request-Id"] = REQUEST
		await send_operation(source, operation)
		source.path = "/items/retry"
		source.headers.erase("X-Request-Id")
		return await send_operation(source, operation)


class Substitute extends Http:
	var reply: Response
	var last_body: Variant
	var last_headers: Dictionary

	func request(_method: HTTPClient.Method, _path: String, _query: Dictionary = {},
			request_headers: Dictionary = {}, body: Variant = null) -> Response:
		last_body = body
		last_headers = request_headers
		return reply


func _initialize() -> void:
	_run.call_deferred()


func _run() -> void:
	var http := Http.new()
	root.add_child(http)
	var api := Api.new(http)
	api.transport_diagnostic.connect(_observe)
	var invalid := await api.change_item_request(null)
	_check(invalid.error == "INVALID_REQUEST", "preserve grouped request failure")
	_expect("request-validation", "request_validation_failed")
	var body := Api.ModelItemRequest.new()
	body.display_name = "private-name"
	body.active = false
	http.base_url = "private-invalid-url"
	var reply := await api.change_item("private-id", body, "private-query", "private-client")
	_check(reply.error == "INVALID_REQUEST", "preserve serialization failure")
	_expect("request-serialization", "request_serialization_failed")

	http.base_url = OS.get_cmdline_user_args()[0]
	http.headers = {"Authorization": "Bearer private-token", "X-Response-ID": REQUEST}
	http.before_request(func(message: Http.Request) -> void:
		message.headers["X-Request-Id"] = REQUEST
		message.headers["TraceParent"] = "00-" + TRACE + "-faca1244b98712ac-01"
	)
	reply = await api.change_item("private-id", body, "private-query", "private-client")
	_check(reply.ok and reply.data.revision == 1, "preserve typed success")
	_check(reply.call_failure() == null, "successful calls have no failure metadata")
	_check(_events.size() == 2, "one dispatch and one receipt")
	if _events.size() == 2:
		_check(_events[0].stage == "transport" and _events[0].code == "request_sent"
				and _events[0].get("requestId") == REQUEST and _events[0].get("traceId") == TRACE
				and not _events[0].has("responseId") and not _events[0].has("status"), "final request headers")
		_check(_events[1].get("responseId") == RESPONSE and _events[1].get("requestId") == REQUEST
				and _events[1].get("traceId") == TRACE, "receipt correlation")
	_expect("response-receive", "response_received", 200)

	reply = await api.change_item("conflict", body, "private-query", "private-client")
	_check(reply.error == "HTTP_ERROR" and reply.error_data.reason == "private-conflict", "preserve HTTP error")
	_check(_events.size() == 3 and _events[1].get("retryAfterSeconds") == 45
			and _events[2].get("retryAfterSeconds") == 45, "numeric Retry-After on receipt and failure")
	_expect("http", "http_error", 409)
	reply = await api.change_item("malformed", body, "private-query", "private-client")
	_check(reply.error == "INVALID_RESPONSE" and reply.raw.get_string_from_utf8() == "{", "preserve malformed JSON")
	var failure: Http.CallFailure = reply.call_failure()
	_check(failure != null and failure.code == Http.DiagnosticCode.INVALID_JSON and failure.cause == reply
			and failure.diagnostic == _events.back() and failure.diagnostic.is_read_only(), "typed JSON cause")
	_expect("response-json", "invalid_json", 200)
	reply = await api.change_item("invalid", body, "private-query", "private-client")
	_check(reply.error == "INVALID_RESPONSE" and reply.data.revision == "private-invalid", "preserve invalid field")
	_expect("response-validation", "response_validation_failed", 200)

	http.before_request(func(): pass)
	reply = await api.change_item("private-id", body, "private-query", "private-client")
	_check(reply.error == "INVALID_REQUEST" and reply.attempt == 0, "invalid before handler")
	_expect("request-interceptor", "request_interceptor_failed")
	http.clear_handlers()
	http.after_response(func(): pass)
	reply = await api.change_item("private-id", body, "private-query", "private-client")
	_check(reply.error == "INVALID_RESPONSE" and reply.attempt == 1, "invalid after handler")
	_expect("response-interceptor", "response_interceptor_failed", 200)
	http.clear_handlers()
	http.timeout = 0.1
	reply = await api.change_item("pending", body, "private-query", "private-client")
	_check(reply.error == "TIMEOUT" and reply.attempt == 1, "real HTTP deadline")
	_expect("transport", "timeout")
	http.timeout = 3.0
	http.cancel_all.call_deferred()
	reply = await api.change_item("pending", body, "private-query", "private-client")
	_check(reply.error == "CANCELLED" and reply.attempt == 1, "cancel accepted HTTP request")
	_expect("transport", "cancelled")

	var retry := Retry.new()
	retry.base_url = http.base_url
	root.add_child(retry)
	api = Api.new(retry)
	api.transport_diagnostic.connect(_observe)
	reply = await api.change_item("conflict", body, "private-query", "private-client")
	_check(reply.ok and reply.data.revision == 2 and reply.attempt == 2, "decorator retains control over retry")
	_check(_events.size() == 4 and _events[1].get("responseId") == RESPONSE and _events[1].status == 409
			and not _events[2].has("responseId") and not _events[2].has("requestId")
			and not _events[2].has("status") and not _events[3].has("responseId")
			and not _events[2].has("retryAfterSeconds") and not _events[3].has("retryAfterSeconds"), "fresh attempt metadata")
	_expect("response-receive", "response_received", 200)

	var adapter := Substitute.new()
	api = Api.new(adapter)
	api.transport_diagnostic.connect(_observe)
	adapter.reply = Http.Response.new("NETWORK")
	reply = await api.change_item("private-id", body, "private-query", "private-client")
	_check(reply == adapter.reply and reply.error == "NETWORK", "native failure identity")
	_expect("transport", "transport_failed")
	adapter.reply = Http.Response.new("BODY_TOO_LARGE")
	adapter.reply.status = 200
	await api.change_item("private-id", body, "private-query", "private-client")
	_expect("response-receive", "response_receive_failed", 200)
	adapter.reply = Http.Response.new("private-error")
	adapter.reply.headers = PackedStringArray(["X-Request-Id: 00000000-0000-0000-0000-000000000000", "X-Trace-Id: private-message"])
	adapter.reply.data = {"requestId": "private-value", "responseId": RESPONSE, "traceId": TRACE, "nested": {"requestId": REQUEST}}
	await api.change_item("private-id", body, "private-query", "private-client")
	_check(_events.size() == 1 and not _events[0].has("requestId") and _events[0].get("responseId") == RESPONSE
			and _events[0].get("traceId") == TRACE, "validated envelope fields only")
	_expect("response-processing", "response_processing_failed")
	var indexed: Dictionary[int, String] = {1: "private-message"}
	adapter.reply.data = indexed
	await api.change_item("private-id", body, "private-query", "private-client")
	_expect("response-processing", "response_processing_failed")
	for pair: Array in [
		["Sun, 06 Nov 1994 08:50:22 GMT", 45], ["Sun, 06 Nov 1994 08:49:00 GMT", 0],
		["Mon, 06 Nov 1994 08:50:22 GMT", null], ["Sun, 06 Nov 1994 08:49:99 GMT", null],
		["Fri, 31 Feb 1994 12:00:00 GMT", null], ["9007199254740992", null], ["-1", null],
		["0", 0], ["private-retry", null]
	]:
		adapter.reply = Http.Response.new("HTTP_ERROR")
		adapter.reply.status = 503
		adapter.reply.headers = PackedStringArray(["rEtRy-AfTeR: " + pair[0], "Date: Sun, 06 Nov 1994 08:49:37 GMT"])
		await api.change_item("private-id", body, "private-query", "private-client")
		_check(_events.size() == 1 and _events[0].get("retryAfterSeconds") == pair[1], "validated retry timing")
		_expect("http", "http_error", 503)
	await _wire_contracts(adapter)
	adapter.free()
	if not _failed:
		print("VALIO_DIAGNOSTICS_OK")
	quit(1 if _failed else 0)


func _wire_contracts(adapter: Substitute) -> void:
	var api := Api.new(adapter)
	adapter.reply = Http.Response.new()
	adapter.reply.status = 204
	adapter.reply.ok = true
	var note := Api.SetNoteRequest.new()
	await api.set_note_request(note)
	_check(adapter.last_body == null and not adapter.last_headers.has("Content-Type"), "omit an unset note")
	note.body = null
	await api.set_note_request(note)
	_check(adapter.last_body is PackedByteArray and adapter.last_body.get_string_from_utf8() == "null"
			and adapter.last_headers.get("Content-Type") == "application/json", "preserve an explicit nullable note")
	await api.set_note()
	_check(adapter.last_body == null and not adapter.last_headers.has("Content-Type"), "direct omission")
	var missing := await api.read_bodyless()
	var failure: Http.CallFailure = missing.call_failure()
	_check(failure != null and failure.code == Http.DiagnosticCode.RESPONSE_VALIDATION_FAILED
			and failure.cause == missing and failure.diagnostic.status == 204
			and missing.validation.issues[0].code == "REQUIRED", "header failure without a signal listener")
	for status: int in [204, 205, 304]:
		adapter.reply = Http.Response.new("HTTP_ERROR" if status == 304 else "")
		adapter.reply.status = status
		adapter.reply.ok = status != 304
		adapter.reply.headers = PackedStringArray(["x-RECEIPT: "])
		var result := await api.read_bodyless_request(Api.ReadBodylessRequest.new())
		_check(result.validation.ok and result.ok == (status != 304) and not result.has_data
				and not result.has_error_data, "HTTP forbids fallback decoding for %d" % status)
	var json := PackedStringArray(["Content-Type: application/json"])
	var bytes := "{".to_utf8_buffer()
	var head := Http.Codec.decode(HTTPRequest.RESULT_SUCCESS, 200, json, bytes, true)
	_check(head.ok and head.data == null and head.raw == bytes, "HEAD preserves bytes without parsing")
	_check(Http.Codec.decode(HTTPRequest.RESULT_SUCCESS, 205, json, bytes).ok, "reset content skips JSON")
	_check(Http.encode_path_segment(["..", "a,b", "x/y", "q?#%"]) == "%2E%2E,a%2Cb,x%2Fy,q%3F%23%25",
			"encode path values separately from array separators")


func _observe(event: Dictionary) -> void:
	_check(event.is_read_only() and not JSON.stringify(event).contains("private"), "immutable safe metadata")
	_check(event.operationId == "changeItem" and event.method == "POST"
			and event.path == "/items/{item-id}", "static contract metadata")
	_events.append(event)


func _expect(stage: String, code: String, status := 0) -> void:
	_check(not _events.is_empty() and _events.back().stage == stage and _events.back().code == code
			and _events.back().get("status", 0) == status, code)
	_events.clear()


func _check(condition: bool, label: String) -> void:
	if not condition:
		_failed = true
		push_error("Diagnostic check failed: " + label)
