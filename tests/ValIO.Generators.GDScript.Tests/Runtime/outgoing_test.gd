extends SceneTree
## Invalid outgoing values must fail before either client entry point reaches the transport.

const Api := preload("res://outgoing/api_client.gd")
const Transport := preload("res://addons/valio/valio_http.gd")
const Phase := Transport.OperationPhase

var _failures: Array[String] = []
var _lifecycle: Array[Variant] = []


class FailedWriter extends Api.ModelItem:
	## Mimics a nested writer returning an otherwise acceptable payload after reaching its depth limit.
	func to_dict(validation: Transport.Validation = null, path: String = "$") -> Dictionary:
		validation.add(path + ".values", "MAX_DEPTH", "64")
		return {"values": [null]}


class Recorder extends Transport:
	var calls := 0
	var payload: Variant
	var forced_error := ""
	var forced_failure := Transport.TransportFailure.NONE

	## Records the original wire value and returns an empty success.
	func request(_method: HTTPClient.Method, _path: String, _query: Dictionary = {},
			_request_headers: Dictionary = {}, body: Variant = null) -> Response:
		calls += 1
		payload = body
		var response := Response.new()
		if not forced_error.is_empty():
			response.status = 200
			response.error = forced_error
			response.transport_failure = forced_failure
			response.validation.add("response.body", "INVALID_JSON", "JSON")
			response.raw = "private".to_utf8_buffer()
			return response
		response.ok = true
		response.status = 204
		return response


func _initialize() -> void:
	var http := Recorder.new()
	var api := Api.new(http)
	api.validation_failed.connect(_on_validation_failed)
	api.operation_started.connect(func(operation: String) -> void: _lifecycle.append(operation))
	api.operation_phase.connect(func(event: Transport.OperationEvent) -> void: _lifecycle.append(event))
	api.operation_completed.connect(func(operation: String, status: int, error: String, _duration: int, issues: int) -> void:
		_lifecycle.append([operation, status, error, issues])
	)
	var missing := await api.submit_item_request(null)
	_assert_rejected(missing.response, http, "request", "REQUIRED")
	assert(missing.response.failed_stage == Transport.FailureStage.VALIDATION)
	_assert_lifecycle("submitItem", [Phase.VALIDATION, Phase.FAILED], missing.response)
	assert(_failures == ["submitItem INVALID_REQUEST 0 request"])
	_failures.clear()
	var item := Api.ModelItem.new()
	item.amount = "oops"
	var result := await api.submit_item(null)
	_assert_rejected(result, http, "request.body", "TYPE_MISMATCH")
	_lifecycle.clear()
	result = await api.submit_item(FailedWriter.new())
	_assert_rejected(result, http, "request.body.values", "MAX_DEPTH")
	assert(result.failed_stage == Transport.FailureStage.SERIALIZATION)
	assert(result.issue_code() == "MAX_DEPTH")
	_assert_lifecycle("submitItem", [Phase.VALIDATION, Phase.SERIALIZATION, Phase.FAILED], result)
	result = await api.submit_batch([item, FailedWriter.new()])
	_assert_rejected(result, http, "request.body[1].values", "MAX_DEPTH")
	result = await api.submit_item(item)
	_assert_rejected(result, http, "request.body.amount", "INVALID_INTEGER")
	assert(result.issue_code() == "INVALID_INTEGER")

	var request := Api.SubmitItemRequest.new()
	request.body = item
	item.amount = 0
	item.values.append("oops")
	var typed := await api.submit_item_request(request)
	assert(typed.validation == typed.response.validation)
	_assert_rejected(typed.response, http, "request.body.values[0]", "INVALID_INTEGER")
	assert(_failures.size() == 5)
	assert(_failures.back() == "submitItem INVALID_REQUEST 0 request.body.values[0]")

	result = await api.submit_batch([item])
	_assert_rejected(result, http, "request.body[0].values[0]", "INVALID_INTEGER")
	result = await api.submit_batch([{"values": [1.5]}])
	_assert_rejected(result, http, "request.body[0].values[0]", "INVALID_INTEGER")
	result = await api.submit_count("oops")
	_assert_rejected(result, http, "request.body", "INVALID_INTEGER")
	assert(_failures.size() == 8)
	assert(_failures.back() == "submitCount INVALID_REQUEST 0 request.body")
	_failures.clear()

	item.values[0] = null
	item.values.append(5)
	_lifecycle.clear()
	typed = await api.submit_item_request(request)
	assert(typed.validation.ok and typed.validation.issues.is_empty())
	assert(typed.ok and http.calls == 1 and http.payload == {"amount": 0, "values": [null, 5]})
	_assert_lifecycle("submitItem", [Phase.VALIDATION, Phase.SERIALIZATION, Phase.REQUEST, Phase.DESERIALIZATION],
			typed.response)
	result = await api.submit_batch([item])
	assert(result.ok and http.calls == 2 and http.payload == [item.to_dict()])
	_assert_lifecycle("submitBatch", [Phase.VALIDATION, Phase.SERIALIZATION, Phase.REQUEST, Phase.DESERIALIZATION],
			result)
	result = await api.submit_batch()
	assert(result.ok and http.calls == 3 and http.payload == null)
	result = await api.submit_count(null)
	assert(result.ok and http.calls == 4 and http.payload == "null".to_utf8_buffer())
	result = await api.submit_count(0)
	assert(result.ok and http.calls == 5 and http.payload == 0)
	assert(_failures.is_empty())
	http.forced_error = "INVALID_RESPONSE"
	typed = await api.submit_item_request(request)
	assert(_failures == ["submitItem INVALID_RESPONSE 200 response.body"])
	assert(typed.validation.issues[0].path == "response.body")
	assert(typed.validation.issues[0].code == "INVALID_JSON")
	assert(typed.raw.get_string_from_utf8() == "private")
	http.forced_error = "private"
	http.forced_failure = Transport.TransportFailure.INCOMPLETE_BODY
	_lifecycle.clear()
	result = await api.submit_count(0)
	assert(result.error == "private" and _failures.size() == 1)
	assert(result.metric_error() == "OTHER")
	assert(result.failed_stage == Transport.FailureStage.APPLICATION)
	_assert_lifecycle("submitCount", [Phase.VALIDATION, Phase.SERIALIZATION, Phase.REQUEST, Phase.FAILED], result)
	http.free()
	var completions: Array[String] = []
	api.operation_completed.connect(func(operation: String, status: int, error: String, _duration: int, issues: int) -> void:
		completions.append("%s %d %s %d" % [operation, status, error, issues])
	)
	typed = await api.submit_item_request(request)
	assert(not typed.ok and typed.response.error == "CANCELLED")
	assert(completions == ["submitItem 0 CANCELLED 0"] and _failures.size() == 1)
	print("VALIO_OUTGOING_OK")
	quit()


func _assert_lifecycle(operation: String, phases: Array[Transport.OperationPhase], response: Transport.Response) -> void:
	assert(_lifecycle.size() == phases.size() + 2)
	assert(_lifecycle.front() == operation)
	assert(_lifecycle.back() == [operation, response.status, response.metric_error(), response.validation.issues.size()])
	for index in phases.size():
		var event: Transport.OperationEvent = _lifecycle[index + 1]
		assert(event.operation == operation and event.phase == phases[index] and event.elapsed_ms >= 0)
		if event.phase == Phase.FAILED:
			assert(event.failed_stage == response.failed_stage)
			assert(event.status == response.status and event.error == response.metric_error())
			assert(event.transport_failure == response.transport_failure and event.http_failure == response.http_failure())
	_lifecycle.clear()


func _on_validation_failed(operation: String, error: String, status: int, issues: Array[Api.Validation.Issue]) -> void:
	assert(issues.size() == 1)
	var issue := issues[0]
	_failures.append("%s %s %d %s" % [operation, error, status, issue.path])
	# Mutating the event must never change the diagnostics a caller receives.
	issue.path = "observer"
	issue.code = "observer"
	issues.clear()


func _assert_rejected(result: Transport.Response, http: Recorder, path: String, code: String) -> void:
	assert(not result.ok)
	assert(result.error == "INVALID_REQUEST")
	assert(http.calls == 0)
	assert(not result.validation.ok)
	assert(result.validation.issues.size() == 1)
	var issue := result.validation.issues[0]
	assert(issue.path == path)
	assert(issue.code == code)
	assert(not issue.expected.contains("oops"))
