extends SceneTree
## Real TCP loopback tests for the standalone transport, with no external server or dependencies.

const Transport := preload("res://addons/valio/valio_http.gd")
const Codec := preload("res://addons/valio/valio_codec.gd")
const Stage := Transport.FailureStage
signal _resume
signal _phase(event: Transport.OperationEvent)

var _server := TCPServer.new()
var _client := Transport.new()
var _peers: Dictionary[StreamPeerTCP, PackedByteArray] = {}
var _received: Array[Dictionary] = []
var _checked := 0
var _failed := 0
var _started := Time.get_ticks_msec()


func _initialize() -> void:
	_run.call_deferred()


func _run() -> void:
	if _server.listen(0, "127.0.0.1") != OK:
		push_error("Cannot start the loopback server")
		quit(1)
		return
	root.add_child(_client)
	_client.base_url = "http://127.0.0.1:%d/v1/" % _server.get_local_port()
	_client.headers = {"X-Client": "default", "x-list": "override me"}
	_client.timeout = 2.0
	await _test_request()
	await _test_path_styles()
	await _test_forms()
	await _test_responses()
	_test_failure_diagnostics()
	await _test_duration()
	await _test_validation()
	await _test_attempts()
	await _test_failed_stages()
	await _test_lifecycle()
	await _test_handlers()
	await _test_authentication()
	await _test_parallel()
	await _test_cancellation()
	_client.queue_free()
	_server.stop()
	_peers.clear()
	await process_frame
	print("ValIO HTTP checks: %d, failures: %d" % [_checked, _failed])
	quit(0 if _failed == 0 else 1)


func _test_request() -> void:
	var path := "/a/" + Transport.encode_path_segment("a /+?#%ы")
	var response := await _client.request(HTTPClient.METHOD_PATCH, path,
			{"a &b": ["x+y", "z #"], "b": false, "omit": null},
			{"X-List": ["one", "two"], "X-Skip": null}, {&"text": &"你好", "number": 123})
	_check(response.ok and response.status == 201 and response.error.is_empty(), "PATCH status")
	var success := Transport.OperationDiagnostic.new("patch", response)
	_check(success.ok and success.status == 201 and success.error.is_empty()
			and success.response_bytes == response.raw.size() and success.engine_result == HTTPRequest.RESULT_SUCCESS,
			"successful operation diagnostic")
	_check(response.data is Dictionary and response.data.get("ok") == true, "JSON envelope")
	_check(response.headers.has("X-Repeat: 1") and response.headers.has("X-Repeat: 2"), "repeated headers")
	if _received.is_empty():
		_check(false, "loopback request arrived")
		return
	var message := _received.back() as Dictionary
	_check(message.line == "PATCH /v1/a/a%20%2F%2B%3F%23%25%D1%8B?a%20%26b=x%2By&a%20%26b=z%20%23&b=false HTTP/1.1",
			"base prefix, method, segment, repeated query keys and UTF-8")
	_check(message.headers.has("Content-Type: application/json"), "default JSON MIME type")
	_check(message.headers.has("X-Client: default") and message.headers.has("X-List: one,two")
			and not message.headers.has("x-list: override me") and not message.headers.has("X-Skip: "),
			"case-insensitive override and omitted nulls")
	_check(message.body == '{"number":123,"text":"你好"}'.to_utf8_buffer(), "UTF-8 request body")
	var binary := PackedByteArray([0, 255, 7, 0, 254])
	response = await _client.request(HTTPClient.METHOD_PUT, "/echo", {}, {}, binary)
	_check(response.ok and response.raw == binary and response.data == binary, "byte-for-byte echo")
	_check(_received.back().headers.has("Content-Type: application/octet-stream"), "default binary MIME type")
	_check(_received.back().headers.has("x-list: override me"), "defaults unchanged")
	response = await _client.request(HTTPClient.METHOD_POST, "/echo", {},
			{"content-type": "application/vnd.test+json"}, false)
	_check(response.ok and response.raw == "false".to_utf8_buffer()
			and _received.back().headers.has("content-type: application/vnd.test+json")
			and not _received.back().headers.has("Content-Type: application/json"), "scalar and declared MIME type")


## Verify the request line before a router has a chance to collapse or decode dot segments.
func _test_path_styles() -> void:
	var path := "/styled/" + Transport.encode_path_segment(".") + "/" + Transport.encode_path_segment("..")
	path += "/" + Transport.encode_path_segment("v.2", Transport.PathStyle.LABEL, true)
	path += "/" + Transport.encode_path_segment(["a.b", "x/y"], Transport.PathStyle.LABEL, true)
	path += "/" + Transport.encode_path_segment([0, false], Transport.PathStyle.MATRIX, true, "k;= ?")
	path += "/" + Transport.encode_path_segment("a;b=c", Transport.PathStyle.MATRIX, true, "key")
	var reply := await _client.request(HTTPClient.METHOD_GET, path)
	var expected := "GET /v1/styled/%2E/%2E%2E/.v.2/.a%2Eb.x%2Fy/;k%3B%3D%20%3F=0;k%3B%3D%20%3F=false/;key=a%3Bb%3Dc HTTP/1.1"
	_check(reply.ok and _received.back().line == expected, "path styles escape only data and preserve delimiters")


func _test_forms() -> void:
	var encoded := Transport.Form.new({&"key name": [&"a b", "a+b"], "missing": null})
	var path := "/form/" + Transport.encode_path_segment(["a,b", "c/d"])
	var query := {"tag": Transport.QueryList.new(["one two", "three,four"], ",")}
	var reply := await _client.request(HTTPClient.METHOD_POST, path, query, {}, encoded)
	_check(reply.ok and _received.back().line == "POST /v1/form/a%2Cb,c%2Fd?tag=one%20two,three%2Cfour HTTP/1.1",
			"delimited arrays escape individual path and query items")
	_check(reply.validation.ok and reply.validation.issues.is_empty(), "clean successful form response")
	_check(_received.back().headers.has("Content-Type: application/x-www-form-urlencoded")
			and _received.back().body == "key+name=a+b&key+name=a%2Bb".to_ascii_buffer(), "URL-encoded form on wire")
	var binary := PackedByteArray([0, 7, 255, 0])
	var file := Transport.Form.File.new("preview.png", binary, "image/png")
	var form := Transport.Form.new({"meta": {"name": "item"}, "upload": file}, true)
	_client.before_request(func(req: Transport.Request) -> void:
		req.body.fields.upload.filename = "actual.png")
	reply = await _client.request(HTTPClient.METHOD_POST, "/echo", {}, {"Content-Type": "multipart/form-data"}, form)
	_client.clear_handlers()
	var boundary := ""
	for header: String in _received.back().headers:
		if header.begins_with("Content-Type: multipart/form-data; boundary="):
			boundary = header.get_slice("boundary=", 1)
	var expected := ("--" + boundary + "\r\nContent-Disposition: form-data; name=\"meta\"\r\n"
			+ "Content-Type: application/json\r\n\r\n{\"name\":\"item\"}\r\n--" + boundary
			+ "\r\nContent-Disposition: form-data; name=\"upload\"; filename=\"actual.png\"\r\n"
			+ "Content-Type: image/png\r\n\r\n").to_ascii_buffer()
	expected.append_array(binary)
	expected.append_array(("\r\n--" + boundary + "--\r\n").to_ascii_buffer())
	_check(reply.ok and not boundary.is_empty() and reply.raw == expected, "multipart header matches exact body bytes")
	_check(file.filename == "preview.png", "multipart middleware leaves original file unchanged")
	var count := _received.size()
	file.filename = "invalid\r\nname"
	reply = await _client.request(HTTPClient.METHOD_POST, "/echo", {}, {}, form)
	_check(reply.error == "INVALID_REQUEST" and _received.size() == count, "invalid multipart metadata never sent")
	_issue(reply, "request.body.upload.filename", "INVALID_FILENAME")


func _test_responses() -> void:
	var response := await _client.request(HTTPClient.METHOD_DELETE, "/empty")
	_check(response.ok and response.status == 204 and response.data == null and response.raw.is_empty(), "empty 204")
	response = await _client.request(HTTPClient.METHOD_GET, "/null")
	_check(response.ok and response.data == null and not response.raw.is_empty(), "JSON null")
	response = await _client.request(HTTPClient.METHOD_GET, "/array")
	_check(response.ok and response.data is Array and response.data.size() == 2, "JSON array")
	response = await _client.request(HTTPClient.METHOD_GET, "/error")
	_check(not response.ok and response.status == 422 and response.error == "HTTP_ERROR"
			and response.data is Dictionary and response.data.get("detail") == "failure", "problem+json error")
	_check(response.validation.ok and response.can_decode() and not response.has_error_data
			and response.error_data == null, "typed error conversion is reserved for the generated client")
	response = await _client.request(HTTPClient.METHOD_GET, "/no-detail")
	_check(response.status == 404 and response.error == "HTTP_ERROR" and response.can_decode()
			and not response.has_body() and response.data == null, "no error body retains HTTP outcome")
	response = await _client.request(HTTPClient.METHOD_GET, "/null-detail")
	_check(response.status == 404 and response.error == "HTTP_ERROR" and response.can_decode()
			and response.has_body() and response.raw == "null".to_utf8_buffer()
			and response.data == null, "declared JSON null remains distinguishable")
	response = await _client.request(HTTPClient.METHOD_GET, "/plain-error")
	_check(response.status == 503 and response.error == "HTTP_ERROR" and response.validation.ok
			and response.data == "{".to_utf8_buffer(), "plain error body is never guessed to be JSON")
	response = await _client.request(HTTPClient.METHOD_GET, "/bad")
	_check(not response.ok and response.status == 200 and response.error == "INVALID_RESPONSE"
			and response.raw == "{".to_utf8_buffer(), "invalid JSON")
	_issue(response, "response.body", "INVALID_JSON")
	response = await _client.request(HTTPClient.METHOD_GET, "/truncated")
	_check(not response.ok and response.error == "INVALID_RESPONSE", "reject a valid prefix truncated by NUL")
	_issue(response, "response.body", "INVALID_UTF8")
	var statuses: Array[int] = []
	var malformed := {400: "/broken-problem", 500: "/server-error"}
	for status: int in malformed:
		_client.on_status(status, func(_req, reply): statuses.append(reply.status))
		response = await _client.request(HTTPClient.METHOD_GET, malformed[status])
		_check(not response.ok and response.error == "INVALID_RESPONSE" and response.status == status
				and not response.can_decode(), "malformed JSON blocks model conversion while retaining status")
		_check(response.headers.has("X-Detail: retained") and response.raw == "{".to_utf8_buffer()
				and response.data == null and not response.has_error_data, "error headers and bytes remain available")
		_issue(response, "response.body", "INVALID_JSON")
	_check(statuses == [400, 500], "status observers still see both malformed HTTP errors")
	_client.clear_handlers()
	response = await _client.request(HTTPClient.METHOD_GET, "/disconnect")
	_check(not response.ok and response.status == 0 and response.error == "NETWORK", "disconnect before headers")
	_issue(response, "transport.connection", "NETWORK")
	response = await _client.request(HTTPClient.METHOD_GET, "/redirect")
	_check(not response.ok and response.error == "HTTP_ERROR" and response.status == 302, "redirect disabled")
	_client.body_size_limit = 2
	response = await _client.request(HTTPClient.METHOD_GET, "/array")
	_check(not response.ok and response.error == "BODY_TOO_LARGE" and response.body_size_limit == 2
			and response.issue_code() == "RESULT_BODY_SIZE_LIMIT_EXCEEDED", "body limit")
	_issue(response, "response.body", "BODY_TOO_LARGE")
	_client.body_size_limit = 4194304
	_client.timeout = 0.1
	paused = true
	Engine.time_scale = 0.0
	response = await _client.request(HTTPClient.METHOD_GET, "/wait")
	Engine.time_scale = 1.0
	paused = false
	_check(not response.ok and response.error == "TIMEOUT" and response.status == 0, "real-time timeout while paused")
	_check(response.duration_ms > 0, "timeout reports elapsed real time")
	var timeout := Transport.OperationDiagnostic.new("wait", response)
	_check(timeout.error == "TIMEOUT" and timeout.transport_failure == Transport.TransportFailure.TIMEOUT
			and timeout.client_status >= HTTPClient.STATUS_DISCONNECTED and timeout.issue_code == "TIMEOUT"
			and timeout.duration_ms == response.duration_ms and timeout.issue_count == 1, "deadline diagnostic")
	_issue(response, "transport.timeout", "TIMEOUT")
	_client.timeout = 2.0


func _test_duration() -> void:
	var samples: Array[int] = []
	_client.before_request(func(_req) -> void:
		var started := Time.get_ticks_msec()
		while Time.get_ticks_msec() - started < 5:
			await process_frame
		samples.append(Time.get_ticks_msec() - started))
	_client.after_response(func(_req, reply) -> void:
		samples.append(reply.duration_ms)
		var started := Time.get_ticks_msec()
		while Time.get_ticks_msec() - started < 5:
			await process_frame
		samples.append(Time.get_ticks_msec() - started))
	_client.on_status(422, func(_req, reply): samples.append(reply.duration_ms))
	var response := await _client.request(HTTPClient.METHOD_GET, "/error")
	_check(samples.size() == 4 and samples[0] > 0 and samples[1] >= samples[0],
			"wire duration includes the awaited request middleware")
	_check(samples.size() == 4 and samples[2] > 0 and samples[3] >= samples[1] + samples[2]
			and response.duration_ms == samples[3], "final duration includes response middleware before observers")
	_client.clear_handlers()


func _test_failure_diagnostics() -> void:
	var failure := Transport.TransportFailure
	# Check the complete Result enum in the running engine, including separate file failures.
	for name: String in ClassDB.class_get_integer_constant_list("HTTPRequest", true):
		if not name.begins_with("RESULT_") or name == "RESULT_SUCCESS":
			continue
		var code := ClassDB.class_get_integer_constant("HTTPRequest", name)
		var result := Codec.decode(code, 503, [], [])
		var event := Transport.OperationEvent.new(Transport.OperationCall.new("fetch", _phase),
				Transport.OperationPhase.FAILED, 0, result)
		var diagnostic := Transport.OperationDiagnostic.new("fetch", result)
		_check(event.issue_code == name and diagnostic.issue_code == name and event.engine_result == code
				and diagnostic.engine_result == code and diagnostic.status == 503 and not diagnostic.ok,
				"retain the precise HTTPRequest result and available status: " + name)
	var mapped := {
		HTTPRequest.RESULT_CANT_CONNECT: failure.CONNECT,
		HTTPRequest.RESULT_CANT_RESOLVE: failure.DNS,
		HTTPRequest.RESULT_CONNECTION_ERROR: failure.CONNECTION_LOST,
		HTTPRequest.RESULT_TLS_HANDSHAKE_ERROR: failure.TLS,
		HTTPRequest.RESULT_NO_RESPONSE: failure.NO_RESPONSE,
		HTTPRequest.RESULT_CHUNKED_BODY_SIZE_MISMATCH: failure.INCOMPLETE_BODY,
		HTTPRequest.RESULT_BODY_DECOMPRESS_FAILED: failure.DECOMPRESSION,
	}
	for result: int in mapped:
		var reply := Codec.decode(result, 0, [], [])
		_check(reply.error == "NETWORK" and reply.engine_result == result
				and reply.transport_failure == mapped[result], "separate Godot failure diagnostic")
		var sample := Transport.OperationDiagnostic.new("fetch", reply)
		_check(sample.error == "NETWORK" and sample.engine_result == result
				and sample.transport_failure == mapped[result], "retain the transport category after completion")
	var forbidden := Codec.decode(HTTPRequest.RESULT_SUCCESS, 403, ["cOnTeNt-TyPe: application/problem+json"], "{".to_utf8_buffer())
	_check(forbidden.error == "INVALID_RESPONSE" and forbidden.http_failure() == Transport.HttpFailure.FORBIDDEN,
			"malformed body keeps forbidden status category")
	var rejected := Transport.OperationDiagnostic.new("fetch", forbidden)
	_check(rejected.error == "INVALID_RESPONSE" and rejected.issue_count == 1
			and rejected.issue_code == "INVALID_JSON" and rejected.json_error_line == 1
			and rejected.failed_stage == Stage.HTTP_RECEIVE
			and rejected.data_failure == Transport.DataFailure.INVALID_JSON
			and rejected.http_failure == Transport.HttpFailure.FORBIDDEN, "retain HTTP and decoding failures together")
	var missing := Codec.decode(HTTPRequest.RESULT_SUCCESS, 0, [], [])
	_check(not missing.ok and missing.error == "NETWORK" and missing.transport_failure == failure.NO_RESPONSE,
			"no HTTP status is a transport failure even on engine success")
	var invalid := Codec.decode(HTTPRequest.RESULT_SUCCESS, 600, [], [])
	_check(not invalid.ok and invalid.error == "INVALID_RESPONSE" and invalid.metric_status() == 0
			and invalid.data_failure() == Transport.DataFailure.INVALID_ADAPTER, "invalid engine status")
	var truncated := Codec.decode(HTTPRequest.RESULT_SUCCESS, 200, ["Content-Type: application/json"], [49, 0, 50])
	_check(not truncated.ok and truncated.failed_stage == Stage.DESERIALIZATION
			and truncated.issue_code() == "INVALID_UTF8" and truncated.json_error_line == 0
			and truncated.data_failure() == Transport.DataFailure.INVALID_UTF8,
			"lossy conversion has a distinct category")
	var limited := Codec.decode(HTTPRequest.RESULT_SUCCESS, 429, ["Retry-After: Fri, 31 Dec 2032 10:30:45 GMT"], [])
	_check(limited.http_failure() == Transport.HttpFailure.RATE_LIMITED
			and limited.header_value("retry-after") == "Fri, 31 Dec 2032 10:30:45 GMT", "rate limit and complete header value")
	var syntax := Codec.decode(HTTPRequest.RESULT_SUCCESS, 200, ["Content-Type: application/json"],
			'{\n"private": }'.to_utf8_buffer())
	_check(syntax.issue_code() == "INVALID_JSON" and syntax.json_error_line == 2,
			"the failing parser line is one-based and excludes the offending text")
	var browser := Codec.decode(HTTPRequest.RESULT_CONNECTION_ERROR, 0, [], [])
	browser.transport_failure = failure.WEB_REJECTED
	browser.web_https_to_http = true
	var blocked := Transport.OperationDiagnostic.new("fetch", browser)
	_check(blocked.issue_code == "WEB_REJECTED" and blocked.web_https_to_http
			and blocked.engine_result == HTTPRequest.RESULT_CONNECTION_ERROR and blocked.status == 0,
			"browser rejection and page scheme do not imply a specific block reason")


func _test_validation() -> void:
	var count := _received.size()
	var missing := await _client.send(null)
	_check(missing.error == "INVALID_REQUEST" and missing.failed_stage == Stage.APPLICATION,
			"missing request fails before entering the pipeline")
	var response := await _client.request(HTTPClient.METHOD_GET, "//invalid")
	_check(response.error == "INVALID_REQUEST", "invalid path")
	_issue(response, "request.path", "INVALID_PATH")
	_check(response.issue_code() == "INVALID_PATH", "invalid address path has a stable detail")
	response = await _client.request(HTTPClient.METHOD_GET, "/a", {"invalid": {}})
	_check(response.error == "INVALID_REQUEST", "nested query")
	_issue(response, "request.query.invalid", "TYPE_MISMATCH")
	response = await _client.request(HTTPClient.METHOD_GET, "/a", {"filter.name": [1, {"private": "credential"}]})
	_issue(response, 'request.query["filter.name"][1]', "TYPE_MISMATCH")
	response = await _client.request(HTTPClient.METHOD_GET, "/a", {}, {"X-Invalid": "a\r\nb"})
	_check(response.error == "INVALID_REQUEST", "invalid header")
	_issue(response, 'request.headers["X-Invalid"]', "INVALID_HEADER_VALUE")
	response = await _client.request(HTTPClient.METHOD_GET, "/a", {}, {"private\r\nheader": "credential"})
	_issue(response, "request.headers", "INVALID_HEADER_NAME")
	_client.headers["Host"] = "private"
	response = await _client.request(HTTPClient.METHOD_GET, "/a")
	_client.headers.erase("Host")
	_issue(response, "transport.headers.Host", "RESERVED_HEADER")
	response = await _client.request(HTTPClient.METHOD_POST, "/a", {}, {}, {"invalid": INF})
	_check(response.error == "INVALID_REQUEST", "non-finite JSON")
	_issue(response, "request.body", "INVALID_JSON_VALUE")
	_check(response.data_failure() == Transport.DataFailure.INVALID_JSON_VALUE, "outgoing JSON failure")
	var saved := _client.base_url
	_client.base_url = "http://user:pass@127.0.0.1"
	response = await _client.request(HTTPClient.METHOD_GET, "/a")
	_client.base_url = saved
	_check(response.error == "INVALID_REQUEST", "invalid base URL")
	_issue(response, "transport.base_url", "INVALID_URL")
	_check(response.issue_code() == "INVALID_URL", "unsafe URL is never the diagnostic label")
	_client.base_url = "https://example.test:65536"
	response = await _client.request(HTTPClient.METHOD_GET, "/a")
	_client.base_url = saved
	_check(response.issue_code() == "INVALID_PORT" and response.engine_result == -1, "invalid port before dispatch")
	for address: String in ["http://[:::]", "http://127.0.0.999", "https://a..example"]:
		_client.base_url = address
		response = await _client.request(HTTPClient.METHOD_GET, "/a")
		_check(response.issue_code() == "INVALID_URL" and response.engine_result == -1,
				"malformed address rejected before DNS")
	_client.base_url = saved
	_check(Codec.encode(Transport.Request.new(HTTPClient.METHOD_GET, "/a"), "http://[::1]:8080", {}, "") != null,
			"valid bracketed IPv6 and port")
	_client.timeout = -1
	response = await _client.request(HTTPClient.METHOD_GET, "/a")
	_check(response.error == "INVALID_REQUEST", "invalid timeout")
	_issue(response, "transport.timeout", "OUT_OF_RANGE")
	_client.timeout = 2.0
	_client.before_request(func(): pass)
	response = await _client.request(HTTPClient.METHOD_GET, "/a")
	_check(response.error == "INVALID_REQUEST", "misconfigured middleware blocks the request")
	_issue(response, "transport.before_request", "INVALID_HANDLER")
	_client.clear_handlers()
	_check(_received.size() == count, "invalid requests never sent")


func _test_attempts() -> void:
	var events: Array[Transport.OperationEvent] = []
	var observer := func(event: Transport.OperationEvent) -> void: events.append(event)
	_phase.connect(observer)
	var operation := Transport.OperationCall.new("fetch", _phase)
	var previous := _received.size()
	var request := Transport.Request.new(HTTPClient.METHOD_GET, "/broken-problem")
	var first := await _client.send_operation(request, operation)
	request.path = "/empty"
	var second := await _client.send_operation(request, operation)
	_check(first.attempt == 1 and second.attempt == 2 and events.size() == 4
			and first.failed_stage == Stage.HTTP_RECEIVE and second.failed_stage == Stage.NONE
			and events[1].attempt == 1 and events[1].data_failure == Transport.DataFailure.INVALID_JSON
			and events[3].attempt == 2 and events[3].data_failure == Transport.DataFailure.NONE,
			"each explicit GET attempt has its own identity and data outcome")
	request.path = "//invalid"
	var rejected := await _client.send_operation(request, operation)
	operation.finish(rejected)
	_phase.disconnect(observer)
	var sample := Transport.OperationDiagnostic.new("fetch", rejected)
	_check(_received.size() == previous + 2 and sample.attempt == 2 and sample.status == 0
			and sample.failed_stage == Stage.SERIALIZATION
			and not sample.phase_timings.has(Transport.OperationPhase.HTTP_SEND)
			and not sample.phase_timings.has(Transport.OperationPhase.HTTP_RECEIVE),
			"rejected preparation retains dispatch count without stale network timings")


func _test_failed_stages() -> void:
	var failures: Array[Transport.FailureStage] = []
	var observer := func(event: Transport.OperationEvent) -> void:
		if event.phase == Transport.OperationPhase.FAILED:
			failures.append(event.failed_stage)
	_phase.connect(observer)
	for route: String in ["/bad", "/plain-error", "/empty"]:
		if route == "/empty":
			_client.after_response(func(_request, reply): reply.status = 503)
		var operation := Transport.OperationCall.new("fetch", _phase)
		operation.enter(Transport.OperationPhase.REQUEST)
		var reply := await _client.request_operation(operation, HTTPClient.METHOD_GET, route, {}, {}, null)
		if reply.can_decode():
			operation.enter(Transport.OperationPhase.DESERIALIZATION, reply)
		operation.finish(reply)
		var sample := Transport.OperationDiagnostic.new("fetch", reply)
		_check(sample.failed_stage == failures.back() and reply.failed_stage == failures.back(),
				"response, failure event and final diagnostic agree")
	_client.clear_handlers()
	var dns := Codec.decode(HTTPRequest.RESULT_CANT_RESOLVE, 0, [], [])
	var lookup := Transport.OperationCall.new("fetch", _phase)
	lookup.enter(Transport.OperationPhase.HTTP_SEND)
	lookup.enter(Transport.OperationPhase.HTTP_RECEIVE, dns)
	lookup.finish(dns)
	_phase.disconnect(observer)
	_check(failures == [Stage.DESERIALIZATION, Stage.HTTP_RECEIVE, Stage.APPLICATION, Stage.HTTP_SEND],
			"decode, wire status, middleware status and connection failure preserve their actual stage")


func _test_lifecycle() -> void:
	var phases: Array[Transport.OperationPhase] = []
	var observer := func(event: Transport.OperationEvent) -> void:
		phases.append(event.phase)
		_check(event.operation.is_empty(), "malformed operation IDs are never included")
		if event.phase == Transport.OperationPhase.HTTP_SEND:
			_client.cancel_all()
	_phase.connect(observer)
	var operation := Transport.OperationCall.new("/private?token=hidden", _phase)
	var previous := _received.size()
	var aborted := await _client.request_operation(operation, HTTPClient.METHOD_GET, "/empty", {}, {}, null)
	operation.finish(aborted)
	_phase.disconnect(observer)
	_check(aborted.error == "CANCELLED" and _received.size() == previous
			and aborted.failed_stage == Stage.HTTP_SEND
			and phases == [Transport.OperationPhase.HTTP_SEND, Transport.OperationPhase.FAILED],
			"a phase listener can cancel before dispatch")
	var results: Array[Transport.Response] = []
	_collect(results)
	_collect(results)
	var other := await _client.request(HTTPClient.METHOD_GET, "/empty")
	_check(other.ok and results.is_empty(), "independent concurrent requests")
	_client.cancel_all()
	_client.cancel_all()
	await process_frame
	_check(results.size() == 2 and results[0].error == "CANCELLED" and results[1].error == "CANCELLED",
			"cancelled each outstanding request exactly once")
	var cancelled := Transport.OperationDiagnostic.new("wait", results[0])
	_check(not cancelled.ok and cancelled.error == "CANCELLED" and cancelled.status == 0
			and cancelled.engine_result == -1, "cancellation diagnostic without an HTTP result")
	_collect(results)
	root.remove_child(_client)
	_check(results.size() == 3 and results[2].error == "CANCELLED", "exit tree wakes callers")
	_collect(results)
	_check(results.size() == 4 and results[3].error == "CANCELLED"
			and results[3].failed_stage == Stage.APPLICATION, "request outside scene tree")
	root.add_child(_client)
	other = await _client.request(HTTPClient.METHOD_GET, "/empty")
	_check(other.ok and results.size() == 4, "reuse after cancellation")
	await process_frame
	_check(_client.get_child_count() == 0, "no pending request nodes")


func _test_handlers() -> void:
	var events: Array[String] = []
	_client.before_request(func(req: Transport.Request) -> void:
		await process_frame
		req.headers[&"X-Tag"] = &"value"
		req.context.note = "local"
		req.body["names"].append("changed")
		events.append("before1"))
	_client.before_request(func(req: Transport.Request) -> void:
		events.append("before2" if req.context.get("note") == "local" else "unexpected"))
	_client.after_response(func(req: Transport.Request, reply: Transport.Response) -> void:
		await process_frame
		events.append("after1" if req.path == "/error" and reply.data.detail == "failure" else "unexpected"))
	_client.after_response(func(_req, _reply): events.append("after2"))
	_client.on_status(422, func(_req, _reply): events.append("422a"))
	_client.on_status(422, func(_req, _reply): events.append("422b"))
	_client.on_status(200, func(_req, _reply): events.append("unexpected"))
	_client.on_error(func(_req, reply): events.append(reply.error))
	var source := Transport.Request.new(HTTPClient.METHOD_POST, "/error", {}, {}, {"names": ["original"]})
	var reply := await _client.send(source)
	_check(not reply.ok and events == ["before1", "before2", "after1", "after2", "422a", "422b", "HTTP_ERROR"],
			"await middleware and notify matching observers in order")
	_check(source.headers.is_empty() and source.context.is_empty() and source.body.names == ["original"],
			"middleware cannot mutate caller's request")
	_check(_received.back().headers.has("X-Tag: value") and _received.back().body == '{"names":["original","changed"]}'.to_utf8_buffer(),
			"before middleware changes outgoing headers and body")
	_client.clear_handlers()
	events.clear()
	_client.on_error(func(_req, result): events.append(result.error))
	_client.on_status(201, func(_req, _reply): events.append("created"))
	_client.after_response(func(_req, result): result.error = "UNEXPECTED_BODY")
	reply = await _client.request(HTTPClient.METHOD_GET, "/added", {&"key": &"a/b"})
	_check(not reply.ok and events == ["created", "UNEXPECTED_BODY"], "application rejection reaches error handler")
	_check(_received.back().line == "GET /v1/added?key=a%2Fb HTTP/1.1", "StringName parameter and value")
	events.clear()
	reply = await _client.request(HTTPClient.METHOD_GET, "/#")
	_check(not reply.ok and events == ["INVALID_REQUEST"], "validation failure reaches error handler")
	_client.clear_handlers()


func _test_authentication() -> void:
	var tokens: Array[int] = []
	_client.bearer_token_provider = func() -> String:
		tokens.append(tokens.size() + 1)
		return "example-%d" % tokens.back()
	_client.before_request(func(req: Transport.Request): req.skip_auth = req.path == "/login")
	_client.after_response(func(req: Transport.Request, _reply):
		_check(not req.headers.has("Authorization"), "injected token stays outside middleware request"))
	var count := _received.size()
	var reply := await _client.request(HTTPClient.METHOD_POST, "/redirect", {}, {}, {"amount": 1})
	_check(reply.status == 302 and _received.size() == count + 1 and _received.back().headers.has("Authorization: Bearer example-1"),
			"authenticated redirect sends one request only")
	reply = await _client.request(HTTPClient.METHOD_POST, "/server-error", {}, {}, {"amount": 1})
	_check(reply.status == 500 and _received.size() == count + 2 and _received.back().headers.has("Authorization: Bearer example-2"),
			"new token for each call and no retry on failed POST")
	_client.headers["authorization"] = "Basic example"
	reply = await _client.request(HTTPClient.METHOD_POST, "/login")
	_check(reply.ok and not _has_auth() and tokens.size() == 2, "middleware disables default and injected authorization")
	var source := Transport.Request.new(HTTPClient.METHOD_GET, "/public", {}, {"AUTHORIZATION": "Bearer example"})
	source.skip_auth = true
	reply = await _client.send(source)
	_check(reply.ok and not _has_auth() and tokens.size() == 2, "typed request remains anonymous despite middleware")
	_client.headers.erase("authorization")
	_client.clear_handlers()
	reply = await _client.request(HTTPClient.METHOD_GET, "/private", {}, {"authorization": "Basic explicit"})
	_check(reply.ok and _received.back().headers.has("authorization: Basic explicit")
			and not _received.back().headers.has("Authorization: Bearer example-3"), "explicit authorization wins")
	_client.bearer_token_provider = func() -> String: return ""
	reply = await _client.request(HTTPClient.METHOD_GET, "/public")
	_check(reply.ok and not _has_auth(), "no authorization for empty token")
	_client.bearer_token_provider = func(): return "bad\r\nvalue"
	count = _received.size()
	reply = await _client.request(HTTPClient.METHOD_GET, "/private")
	_check(reply.error == "INVALID_REQUEST" and _received.size() == count, "invalid token never sent")
	_issue(reply, "transport.bearer_token_provider", "INVALID_TOKEN")
	_client.bearer_token_provider = func() -> String:
		await process_frame
		return "example"
	reply = await _client.request(HTTPClient.METHOD_POST, "/temporary", {}, {}, {"amount": 1})
	_check(reply.status == 307 and _received.size() == count + 1 and _received.back().headers.has("Authorization: Bearer example"),
			"await provider and refuse absolute redirect without repeating the body")
	_client.bearer_token_provider = Callable()


func _has_auth() -> bool:
	for header: String in _received.back().headers:
		if header.to_lower().begins_with("authorization:"):
			return true
	return false


func _test_parallel() -> void:
	var events: Array[String] = []
	var earlier: Array[Transport.Response] = []
	_client.headers["X-Batch"] = "first"
	_client.before_request(func(req: Transport.Request):
		await _resume
		req.query["tag"] = 1)
	_client.on_status(201, func(_req, _reply): events.append("first"))
	var source := Transport.Request.new(HTTPClient.METHOD_GET, "/batch")
	_collect_typed(source, earlier)
	_client.headers["X-Batch"] = "second"
	_client.clear_handlers()
	_client.on_status(201, func(_req, _reply): events.append("second"))
	var reply := await _client.send(source)
	_check(reply.ok and earlier.is_empty() and events == ["second"]
			and _received.back().headers.has("X-Batch: second"), "parallel call uses current policy")
	_resume.emit()
	while earlier.is_empty():
		await process_frame
	_check(earlier[0].ok and events == ["second", "first"] and _received.back().headers.has("X-Batch: first")
			and _received.back().line == "GET /v1/batch?tag=1 HTTP/1.1" and source.query.is_empty(),
			"earlier request retains isolated headers, middleware and metadata")
	_client.clear_handlers()
	_client.headers.erase("X-Batch")


func _test_cancellation() -> void:
	var results: Array[Transport.Response] = []
	var events: Array[String] = []
	_client.on_status(401, func(_req, _reply):
		events.append("expired")
		_client.cancel_all())
	_client.on_error(func(_req, reply): events.append(reply.error))
	_collect(results)
	var expired := await _client.request(HTTPClient.METHOD_GET, "/expired")
	_check(expired.status == 401 and events == ["expired", "HTTP_ERROR"] and results.size() == 1
			and results[0].error == "CANCELLED", "401 cancels peers without cancelling itself")
	events.clear()
	var count := _received.size()
	_client.bearer_token_provider = func() -> String:
		await _resume
		return "stale"
	_collect(results)
	var saved := _client.base_url
	_client.base_url = saved + "next"
	_client.base_url = saved
	_resume.emit()
	await process_frame
	_check(results.size() == 2 and results[1].error == "CANCELLED" and events.is_empty()
			and _received.size() == count, "rebind cancels suspended token acquisition before dispatch")
	_client.timeout = 0.1
	var response := await _client.request(HTTPClient.METHOD_GET, "/expired")
	_resume.emit()
	await process_frame
	_check(response.error == "TIMEOUT" and events == ["TIMEOUT"] and _received.size() == count,
			"deadline covers token acquisition and late return is ignored")
	_client.timeout = 2.0
	_client.bearer_token_provider = Callable()
	events.clear()
	_client.after_response(func(_req, _reply):
		events.append("started")
		await _resume)
	_client.after_response(func(_req, _reply): events.append("unexpected"))
	_collect_typed(Transport.Request.new(HTTPClient.METHOD_GET, "/expired"), results)
	while events.is_empty():
		await process_frame
	root.remove_child(_client)
	root.add_child(_client)
	await process_frame
	_resume.emit()
	await process_frame
	_check(results.size() == 3 and results[2].error == "CANCELLED" and events == ["started"],
			"no stale status, error or later middleware after reattachment")
	_client.clear_handlers()
	_check(_client.get_child_count() == 0, "middleware leaves no request nodes")


func _collect_typed(source: Transport.Request, results: Array[Transport.Response]) -> void:
	results.append(await _client.send(source))


func _collect(results: Array[Transport.Response]) -> void:
	results.append(await _client.request(HTTPClient.METHOD_GET, "/wait"))


func _issue(reply: Transport.Response, path: String, reason: String) -> void:
	var validation: Transport.Validation = reply.validation
	_check(not validation.ok and validation.issues.size() == 1 and validation.issues[0].path == path
			and validation.issues[0].code == reason and validation.value == null and not validation.has_payload
			and not validation.issues[0].expected.contains("private") and not validation.issues[0].expected.contains("credential"),
			"safe diagnostic for " + path)


func _check(condition: bool, label: String) -> void:
	_checked += 1
	if not condition:
		_failed += 1
		push_error("Failed HTTP check: " + label)


func _process(_delta: float) -> bool:
	if Time.get_ticks_msec() - _started > 15000:
		push_error("Loopback test timed out")
		quit(1)
		return false
	while _server.is_connection_available():
		_peers[_server.take_connection()] = PackedByteArray()
	for peer: StreamPeerTCP in _peers.keys():
		peer.poll()
		if peer.get_status() != StreamPeerTCP.STATUS_CONNECTED:
			_peers.erase(peer)
			continue
		var count := peer.get_available_bytes()
		if count == 0:
			continue
		var bytes := _peers[peer]
		bytes.append_array(peer.get_data(count)[1])
		_peers[peer] = bytes
		var offset := bytes.get_string_from_ascii().find("\r\n\r\n")
		if offset < 0:
			continue
		var headers := bytes.slice(0, offset).get_string_from_ascii().split("\r\n")
		var length := 0
		for header in headers:
			if header.to_lower().begins_with("content-length:"):
				length = int(header.get_slice(":", 1))
		var body := bytes.slice(offset + 4)
		if body.size() < length:
			continue
		_received.append({"line": headers[0], "headers": headers, "body": body})
		var path := headers[0].get_slice(" ", 1)
		if path != "/v1/wait":
			_reply(peer, path, body)
			_peers.erase(peer)
	return false


func _reply(peer: StreamPeerTCP, path: String, request_body: PackedByteArray) -> void:
	var content_type := "Application/Json; charset=UTF-8"
	var status := "200 OK"
	var extra := ""
	var body := PackedByteArray()
	match path:
		"/v1/disconnect":
			peer.disconnect_from_host()
			return
		"/v1/empty":
			status = "204 No Content"
		"/v1/null":
			body = "null".to_utf8_buffer()
		"/v1/array":
			body = "[1,2]".to_utf8_buffer()
		"/v1/error":
			status = "422 Unprocessable Entity"
			content_type = "application/problem+json"
			body = '{"detail":"failure"}'.to_utf8_buffer()
		"/v1/no-detail":
			status = "404 Not Found"
		"/v1/null-detail":
			status = "404 Not Found"
			body = "null".to_utf8_buffer()
		"/v1/plain-error":
			status = "503 Service Unavailable"
			content_type = "text/plain"
			body = "{".to_utf8_buffer()
		"/v1/expired":
			status = "401 Unauthorized"
			body = '{"detail":"expired"}'.to_utf8_buffer()
		"/v1/bad":
			body = "{".to_utf8_buffer()
		"/v1/truncated":
			body = PackedByteArray([123, 125, 0, 123])
		"/v1/broken-problem", "/v1/server-error":
			status = "400 Bad Request" if path == "/v1/broken-problem" else "500 Internal Server Error"
			if path == "/v1/broken-problem":
				content_type = "application/problem+json; charset=UTF-8"
			extra = "X-Detail: retained\r\n"
			body = "{".to_utf8_buffer()
		"/v1/redirect":
			status = "302 Found"
			extra = "Location: /v1/empty\r\n"
		"/v1/temporary":
			status = "307 Temporary Redirect"
			extra = "Location: %sempty\r\n" % _client.base_url
		"/v1/echo":
			content_type = "application/octet-stream"
			body = request_body
		_:
			status = "201 Created"
			extra = "X-Repeat: 1\r\nX-Repeat: 2\r\n"
			body = '{"ok":true}'.to_utf8_buffer()
	var head := "HTTP/1.1 %s\r\nContent-Type: %s\r\nContent-Length: %d\r\n%sConnection: close\r\n\r\n"
	var output := (head % [status, content_type, body.size(), extra]).to_ascii_buffer()
	output.append_array(body)
	peer.put_data(output)
