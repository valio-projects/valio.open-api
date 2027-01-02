extends SceneTree
## Real generated calls against the private Kestrel endpoint passed by the test runner.

const Http := preload("res://addons/valio/valio_http.gd")
const Api := preload("res://client/api_client.gd")
const Phase := Http.OperationPhase

var _failed := false
var _events: Array[String] = []
var _lifecycle: Array[Variant] = []


class StatusTransport extends Http:
	var code := 0
	var failure := "HTTP_ERROR"
	var payload: Variant
	var response_headers := PackedStringArray()
	var raw_body := PackedByteArray()

	## Supplies status cases that a real HTTP stack would follow or consume internally.
	func request(_method: HTTPClient.Method, _path: String, _query: Dictionary = {},
			_request_headers: Dictionary = {}, _body: Variant = null) -> Response:
		var reply := Response.new(failure)
		reply.status = code
		reply.data = payload
		reply.headers = response_headers
		reply.raw = raw_body
		reply.duration_ms = 17
		return reply


func _initialize() -> void:
	_run.call_deferred()


func _run() -> void:
	var http := Http.new()
	root.add_child(http)
	http.base_url = OS.get_cmdline_user_args()[0] + "/v1"
	http.timeout = 3.0
	var api := Api.new(http)
	api.validation_failed.connect(_on_validation_failed)
	api.operation_started.connect(func(operation: String) -> void: _lifecycle.append(operation))
	api.operation_phase.connect(func(event: Http.OperationEvent) -> void: _lifecycle.append(event))
	api.operation_completed.connect(func(operation: String, status: int, error: String, _duration: int, issues: int) -> void:
		_lifecycle.append([operation, status, error, issues])
	)
	var diagnostics: Array[Http.OperationDiagnostic] = []
	api.operation_diagnosed.connect(func(event: Http.OperationDiagnostic) -> void:
		diagnostics.append(event)
	)
	var result: Api.ChangeItemResponse = await api.change_item_request(null)
	_issue(result.validation, "request", "REQUIRED")
	_check_lifecycle([Phase.VALIDATION, Phase.FAILED], result.response)
	_check(diagnostics.size() == 1 and diagnostics[0].operation == "changeItem"
			and diagnostics[0].failed_stage == Http.FailureStage.VALIDATION
			and diagnostics[0].error == "INVALID_REQUEST" and diagnostics[0].status == 0
			and diagnostics[0].issue_count == 1, "one diagnostic before dispatch")
	_check(result.status_case == Api.ChangeItemResponse.Status.UNDECLARED, "local rejection has no HTTP case")
	var request := Api.ChangeItemRequest.new()
	request.path = null
	result = await api.change_item_request(request)
	_issue(result.validation, "request.path", "REQUIRED")
	request.path = Api.ChangeItemRequest.Path.new()
	request.query = null
	result = await api.change_item_request(request)
	_issue(result.validation, "request.query", "REQUIRED")
	request.query = Api.ChangeItemRequest.Query.new()
	request.headers = null
	result = await api.change_item_request(request)
	_issue(result.validation, "request.headers", "REQUIRED")
	request.headers = Api.ChangeItemRequest.Headers.new()
	result = await api.change_item_request(request)
	_issue(result.validation, "request.path.item_id", "REQUIRED")
	request.path.item_id = "omitted"
	result = await api.change_item_request(request)
	_issue(result.validation, "request.body", "REQUIRED")
	request.body = Api.ModelItemRequest.new()
	_lifecycle.clear()
	result = await api.change_item_request(request)
	_issue(result.validation, "request.query.search_term", "REQUIRED")
	_check_lifecycle([Phase.VALIDATION, Phase.FAILED], result.response)
	request.query.search_term = "blue & green"
	request.body.display_name = "Café 🌍"
	request.headers.x_client_id = "editor-42"
	result = await api.change_item_request(request)
	_issue(result.validation, "request.body.active", "REQUIRED")
	_check(not result.ok and result.error == "INVALID_REQUEST" and result.status == 0,
			"an unset required boolean is not the same as false")
	request.body.active = false
	request.headers = Api.ChangeItemRequest.Headers.new()
	result = await api.change_item_request(request)
	_check(not result.ok and result.error == "INVALID_REQUEST" and result.status == 0,
			"missing required header fails locally")
	_issue(result.validation, "request.headers.x_client_id", "REQUIRED")
	var rejected := await api.change_item("x", request.body, "x", "x", "secret")
	_issue(rejected.validation, "request.query.notify", "TYPE_MISMATCH")
	rejected = await api.change_item("x", request.body, "x", "x", null, "secret")
	_issue(rejected.validation, "request.headers.x_retry_attempt", "INVALID_INTEGER")
	_events.clear()

	request.headers.x_client_id = "editor-42"
	diagnostics.clear()
	_lifecycle.clear()
	var dispatched: Array[int] = []
	http.before_request(func(message: Http.Request) -> void: dispatched.append(message.context.operation_id))
	http.after_response(func(_message: Http.Request, reply: Http.Response) -> void: dispatched.append(reply.operation_id))
	result = await api.change_item_request(request)
	_check(result.ok, "omit unset optional parameters")
	var http_phases: Array[Http.OperationPhase] = [Phase.VALIDATION, Phase.SERIALIZATION, Phase.REQUEST,
		Phase.HTTP_SEND, Phase.HTTP_RECEIVE, Phase.DESERIALIZATION]
	_check_lifecycle(http_phases, result.response)
	_check(diagnostics.size() == 1 and diagnostics[0].ok and diagnostics[0].status == 200,
			"typed and positional entry points share one diagnostic")
	_check(diagnostics[0].failed_stage == Http.FailureStage.NONE, "success has no failure stage")
	var call_id := result.response.operation_id
	_check(call_id > 0 and dispatched == [call_id, call_id] and diagnostics[0].operation_id == call_id,
			"same operation ID in middleware, response and diagnostic")
	_check(diagnostics[0].phase_timings == result.response.phase_timings
			and diagnostics[0].elapsed_ms == result.response.elapsed_ms, "diagnostic includes the full operation clock")
	diagnostics[0].phase_timings.clear()
	_check(result.response.phase_timings.size() == http_phases.size(), "diagnostic timings are detached")
	_check(result.validation.ok and result.validation.issues.is_empty(), "fresh validation per response")
	request.path.item_id = "a/b +?#%"
	request.query.notify = false
	request.headers.x_retry_attempt = 0
	result = await api.change_item_request(request)
	_check(result.ok and result.status == 200 and result.has_data, "successful response: " + result.error)
	_check(result.data is Api.ModelItemResult and result.data.revision == 7, "typed success value")
	_check(result.status_case == Api.ChangeItemResponse.Status.HTTP_200, "matched success case")
	_check(not result.has_error_data and result.error_data == null, "success has no error value")
	_check(result.as_http_409() == null, "error reader excludes successful responses")
	_check(result.headers.has("X-Revision: 7") and result.raw.get_string_from_utf8() == '{"revision":7}',
			"original headers and bytes")

	request.path.item_id = "malformed"
	diagnostics.clear()
	_lifecycle.clear()
	result = await api.change_item_request(request)
	http_phases.append(Phase.FAILED)
	_check_lifecycle(http_phases, result.response)
	_check(diagnostics.size() == 1 and not diagnostics[0].ok and diagnostics[0].status == 200
			and diagnostics[0].error == "INVALID_RESPONSE" and diagnostics[0].issue_count == 1
			and diagnostics[0].data_failure == Http.DataFailure.RESPONSE_SCHEMA and diagnostics[0].attempt == 1
			and diagnostics[0].failed_stage == Http.FailureStage.DESERIALIZATION
			and diagnostics[0].response_bytes == result.raw.size(), "diagnostic includes the final schema error")
	_check(not result.ok and not result.has_data and result.data == null and result.status == 200
			and result.error == "INVALID_RESPONSE" and result.response.data == {"revision": "wrong"},
			"wrong JSON field type preserves the wire value outside typed data")
	_check(result.validation == result.response.validation, "typed and wire diagnostics are shared")
	_issue(result.validation, "response.body.revision", "INVALID_INTEGER")
	_check(result.status_case == Api.ChangeItemResponse.Status.HTTP_200, "invalid body keeps the HTTP case")
	_check(not result.has_error_data, "invalid success does not become an HTTP error value")
	_check(_events == ["changeItem INVALID_RESPONSE 200 response.body.revision"], "one event for the malformed reply")

	request.path.item_id = "conflict"
	result = await api.change_item_request(request)
	_check_lifecycle(http_phases, result.response)
	_check(not result.ok and not result.has_data and result.data == null and result.status == 409
			and result.response.failed_stage == Http.FailureStage.HTTP_RECEIVE
			and result.error == "HTTP_ERROR" and result.response.data == {"reason": "changed"},
			"HTTP errors remain available through the transport response")
	match result.status_case:
		Api.ChangeItemResponse.Status.HTTP_409:
			_check(result.has_error_data and result.error_data.reason == "changed", "typed HTTP error")
		_:
			_check(false, "expected the declared conflict case")
	var conflict := result.as_http_409()
	_check(conflict != null and conflict == result.response.error_data, "typed reader uses the decoded error")
	result.response.data = {"reason":false}
	_check(result.as_http_409() == conflict and result.error_data == conflict, "reader never reparses the wire value")
	_check(result.validation.ok and result.validation.issues.is_empty(), "reading the error leaves diagnostics unchanged")
	_check(_events.size() == 1, "valid HTTP errors and repeated reads emit no validation events")

	var form := Api.SubmitFormRequest.new()
	form.body = Api.ModelSubmitForm.new()
	form.body.name = "A + B & C"
	form.body.count = 0
	form.body.tags = ["a+b", "北"]
	var saved: Api.SubmitFormResponse = await api.submit_form_request(form)
	_check(saved.ok and saved.status == 204 and not saved.has_data, "URL-encoded form: " + saved.error)

	var upload := Api.UploadItemRequest.new()
	upload.body = Api.ModelUploadItemFormModel.new()
	upload.body.name = "Фото"
	upload.body.tags = ["one", "two"]
	var sent: Api.UploadItemResponse = await api.upload_item_request(upload)
	_check(not sent.ok and sent.status == 0 and sent.error == "INVALID_REQUEST", "required file is missing")
	_issue(sent.validation, "request.body.file", "REQUIRED")
	upload.body.file = "secret"
	sent = await api.upload_item_request(upload)
	_issue(sent.validation, "request.body.file", "TYPE_MISMATCH")
	upload.body.file = PackedByteArray([0, 255, 13, 10, 128, 0])
	sent = await api.upload_item_request(upload)
	_check(sent.ok and sent.status == 204 and not sent.has_data, "multipart upload: " + sent.error)
	await _path_and_bodyless_cases(api)
	await _styled_path_cases(api)
	await _status_cases()
	if not _failed:
		print("VALIO_LOOPBACK_OK")
	quit(1 if _failed else 0)


## Send reserved characters through the real request stack, including a repeated placeholder.
func _path_and_bodyless_cases(api: Api) -> void:
	var events: Array[Dictionary] = []
	var observer := func(event: Dictionary) -> void: events.append(event)
	if api.has_signal("transport_diagnostic"):
		api.connect("transport_diagnostic", observer)
	var keys: Array[String] = ["a/b?#%", "x,y", "%2F", "北"]
	var direct := await api.submit_segments("u/{keys}?#%", keys)
	_check(direct.ok and direct.status == 201 and direct.validation.ok and not direct.has_body(),
			"an empty 201 matches a bodyless 2XX declaration")
	var request := Api.SubmitSegmentsRequest.new()
	request.path.owner_name = "v+1"
	request.path.keys = keys
	var grouped := await api.submit_segments_request(request)
	_check(grouped.ok and grouped.status_case == Api.SubmitSegmentsResponse.Status.HTTP_2XX
			and not grouped.has_data and not grouped.has_error_data, "grouped simple path array")
	if api.has_signal("transport_diagnostic"):
		api.disconnect("transport_diagnostic", observer)
		_check(events.size() == 4, "one dispatch and one receipt per path request")
		for event: Dictionary in events:
			_check(event.operationId == "submitSegments" and event.method == "POST"
					and event.path == "/segments/{owner-name}/{keys}/by-{owner-name}",
					"diagnostics preserve the template across repeated substitutions")
	var empty := await api.read_bodyless()
	_check(empty.ok and empty.status == 204 and empty.validation.ok and not empty.has_body(),
			"204 bypasses the 2XX model reader")
	var reset := await api.read_bodyless_request(Api.ReadBodylessRequest.new())
	_check(reset.ok and reset.status == 205 and reset.status_case == Api.ReadBodylessResponse.Status.HTTP_2XX
			and reset.validation.ok and not reset.has_data and not reset.has_error_data,
			"205 bypasses the 2XX model reader")


## Exercise both client entry points. Kestrel inspects the actual request targets before URL decoding.
func _styled_path_cases(api: Api) -> void:
	var request := Api.ReadStyledRequest.new()
	request.path.owner_name = "team/a"
	request.path.item_keys = ["a,b", "x?#%"]
	request.path.labels = ["x.y", "a/b"]
	request.path.ids = ["a;b", "x=y"]
	request.path.tag = "p/q"
	request.path.groups = ["m,n", "o"]
	request.path.literal = [".."]
	var grouped := await api.read_styled_request(request)
	_check(grouped.ok and grouped.status == 204, "grouped label and matrix path")
	var direct := await api.read_styled("a=b", ["a;b", "{labels}"], [".", ".."], ["a,b", "x/y"],
			"v.2", ["a.b", "%2E"], [".", "a,b"])
	_check(direct.ok and direct.status == 204, "positional label and matrix path")


func _status_cases() -> void:
	var transport := StatusTransport.new()
	var api := Api.new(transport)
	var request := Api.ReadCaseRequest.new()
	transport.code = 103
	transport.payload = 0.0
	var result := await api.read_case_request(request)
	_check(result.duration_ms == 17, "duration copied from the original response")
	_check(result.status_case == Api.ReadCaseResponse.Status.HTTP_1XX and result.as_http_1xx(-1) == 0,
			"informational range preserves zero")
	transport.code = 302
	transport.payload = "next"
	result = await api.read_case_request(request)
	_check(result.as_http_3xx() == "next" and result.as_http_1xx(-1) == -1, "redirect range")
	transport.code = 304
	transport.payload = null
	result = await api.read_case_request(request)
	_check(result.status_case == Api.ReadCaseResponse.Status.HTTP_304 and not result.has_error_data
			and result.validation.ok, "explicit empty response overrides redirect range")
	transport.code = 403
	transport.payload = false
	result = await api.read_case_request(request)
	_check(result.has_error_data and not result.as_http_4xx(true), "false is present")
	transport.payload = null
	result = await api.read_case_request(request)
	_check(not result.has_error_data and result.validation.ok and result.error == "HTTP_ERROR",
			"empty error body is distinct from nullable JSON")
	transport.raw_body = "null".to_utf8_buffer()
	result = await api.read_case_request(request)
	_check(result.has_error_data and result.error_data == null and result.as_http_4xx(true),
			"nullable error preserves null and supplies a typed fallback")
	transport.raw_body = PackedByteArray()
	transport.code = 422
	transport.response_headers = PackedStringArray(["Content-Type: application/json"])
	transport.payload = "missing"
	result = await api.read_case_request(request)
	_check(result.has_error_data and result.as_http_422() == "missing", "plain JSON schema")
	transport.response_headers = PackedStringArray(["CONTENT-TYPE: Application/Problem+JSON; charset=utf-8"])
	transport.payload = {"reason": "missing"}
	result = await api.read_case_request(request)
	_check(result.has_error_data and result.as_http_422() is Api.ModelEditConflict
			and result.as_http_422().reason == "missing", "media type selects the alternate schema")
	transport.payload = "wrong schema"
	result = await api.read_case_request(request)
	_check(not result.has_error_data and result.error == "INVALID_RESPONSE",
			"do not fall back to another schema after a decoding failure")
	transport.response_headers = PackedStringArray(["Content-Type: application/other+json"])
	result = await api.read_case_request(request)
	_issue(result.validation, "response.headers.content-type", "UNSUPPORTED_MEDIA_TYPE")
	_check(result.response.data_failure() == Http.DataFailure.UNSUPPORTED_MEDIA_TYPE, "unsupported media category")
	transport.response_headers = PackedStringArray()
	transport.code = 500
	transport.failure = ""
	transport.payload = [{"reason": "another edit"}]
	result = await api.read_case_request(request)
	var conflicts := result.as_http_default()
	_check(result.status_case == Api.ReadCaseResponse.Status.DEFAULT and conflicts.size() == 1
			and result.error == "HTTP_ERROR"
			and conflicts[0].reason == "another edit" and result.response.data[0] is Dictionary,
			"default decodes typed error objects without replacing the original array")
	var statuses: Array[int] = []
	api.operation_completed.connect(func(_name: String, status: int, _error: String, _time: int, _issues: int) -> void:
		statuses.append(status)
	)
	api.validation_failed.connect(func(_name: String, _error: String, status: int, _issues: Array[Api.Validation.Issue]) -> void:
		statuses.append(status)
	)
	transport.code = 700
	result = await api.read_case_request(request)
	_check(result.status == 700 and result.error == "INVALID_RESPONSE" and statuses == [0, 0],
			"invalid adapter statuses stay on the original response only")
	transport.free()


func _check_lifecycle(phases: Array[Http.OperationPhase], response: Http.Response) -> void:
	var lifecycle := _lifecycle
	_lifecycle = []
	var operation := "changeItem"
	_check(lifecycle.size() == phases.size() + 2, "one start and one completion around the expected phases")
	if lifecycle.size() != phases.size() + 2:
		return
	_check(lifecycle.front() == operation, "operation starts before any phase")
	_check(lifecycle.back() == [operation, response.status, response.metric_error(), response.validation.issues.size()],
			"operation completes with the final response")
	var previous := 0
	for index in phases.size():
		var event := lifecycle[index + 1] as Http.OperationEvent
		_check(event != null, "expected an operation phase")
		if event == null:
			continue
		_check(event.operation == operation and event.phase == phases[index] and event.elapsed_ms >= previous,
				"phase order and timing")
		_check(event.operation_id == response.operation_id and event.elapsed_ms <= response.elapsed_ms
				and event.elapsed_ms == response.phase_timings.get(event.phase), "matching local ID and timestamp")
		previous = event.elapsed_ms
		if event.phase == Phase.FAILED:
			_check(event.failed_stage == response.failed_stage, "same failure stage before and after completion")
			_check(event.attempt == response.attempt and event.data_failure == response.data_failure(),
					"final failure attempt and data category")
			_check(event.status == response.status and event.error == response.metric_error(), "final failure status and error")
			_check(event.transport_failure == response.transport_failure and event.http_failure == response.http_failure(),
					"final transport and HTTP failure categories")


func _on_validation_failed(operation: String, error: String, status: int, issues: Array[Api.Validation.Issue]) -> void:
	_events.append("%s %s %d %s" % [operation, error, status, issues[0].path])


func _issue(validation: Http.Validation, path: String, code: String) -> void:
	_check(not validation.ok, "expected rejection at " + path)
	_check(validation.issues.size() == 1, "one issue at " + path)
	if validation.issues.is_empty():
		return
	var issue := validation.issues[0]
	_check(issue.path == path, "expected " + path + " but got " + issue.path)
	_check(issue.code == code, "expected " + code + " but got " + issue.code)
	_check(not issue.expected.contains("secret"), "diagnostic excludes the rejected value")


func _check(condition: bool, label: String) -> void:
	if not condition:
		_failed = true
		push_error("Loopback check failed: " + label)
