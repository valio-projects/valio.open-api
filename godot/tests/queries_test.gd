extends SceneTree
## Verifies isolation across users, concurrent decoding and non-idempotent operations.
const Transport := preload("res://addons/valio/valio_transport.gd")
const Queries := preload("res://addons/valio/valio_queries.gd")
signal _phase(event: Transport.OperationEvent)

class Delayed extends Transport:
	signal release
	var calls := 0

	## Holds a synthetic response until the test releases all outstanding operations.
	func request(_verb: HTTPClient.Method, path: String, _params: Dictionary = {},
			_headers: Dictionary = {}, _body: Variant = null) -> Response:
		calls += 1
		var number := calls
		await release
		if path == "/missing":
			return null
		if path == "/error" or path == "/null":
			var failure := Response.new("HTTP_ERROR")
			failure.status = 422
			failure.duration_ms = 25
			failure.body_size_limit = 1234
			failure.web_https_to_http = true
			failure.has_error_data = true
			if path == "/error":
				failure.error_data = {"items": [7]}
			return failure
		var reply := Response.new()
		reply.ok = true
		reply.status = 200
		if path == "/missing-validation":
			reply.validation = null
		elif path == "/invalid-validation":
			reply.validation.ok = false
		reply.data = {"items":[number]}
		if number == 1:
			reply.ok = false
			reply.error = "INVALID_RESPONSE"
			reply.validation.add("response.body.items[0]", "TYPE_MISMATCH", "string")
		return reply

var _source := Delayed.new()
var _reads := Queries.new(_source)
var _results: Dictionary[String, int] = {}
var _issues: Dictionary[String, String] = {}

func _initialize() -> void:
	_run.call_deferred()

func _record(tag: String, method := HTTPClient.METHOD_GET, page := 1, headers := {}) -> void:
	var result := await _reads.request(method, "/items", {"page":page}, headers)
	_results[tag] = result.data.items[0]
	result.data.items[0] = 0
	if not result.validation.ok:
		_issues[tag] = result.validation.issues[0].code
		result.validation.issues[0].code = "changed"

func _collect(path: String, replies: Array[Transport.Response]) -> void:
	replies.append(await _reads.request(HTTPClient.METHOD_GET, path))

func _check_shared_errors() -> bool:
	_reads.include_path = func(_path: String) -> bool: return true
	for path: String in ["/error", "/null", "/missing", "/missing-validation", "/invalid-validation"]:
		var replies: Array[Transport.Response] = []
		var previous := _source.calls
		_collect(path, replies)
		_collect(path, replies)
		_source.release.emit()
		if replies.size() != 2 or _source.calls != previous + 1:
			return false
		for reply in replies:
			if path == "/missing-validation" or path == "/invalid-validation":
				if reply.can_decode():
					return false
				reply.normalize_failure()
				if reply.error != "INVALID_RESPONSE" or reply.data_failure() != Transport.DataFailure.INVALID_ADAPTER:
					return false
				continue
			if path == "/missing":
				if not reply or reply.error != "INVALID_RESPONSE" or reply.validation.ok:
					return false
				continue
			if not reply.has_error_data or reply.duration_ms != 25 or reply.status != 422 \
					or reply.body_size_limit != 1234 or not reply.web_https_to_http:
				return false
			if path == "/null" and reply.error_data != null:
				return false
			if path == "/error":
				if reply.error_data != {"items": [7]}:
					return false
				reply.error_data.items[0] = 0
	return true

func _check_synchronous_join(path: String) -> bool:
	var replies: Array[Transport.Response] = []
	var operation := Transport.OperationCall.new("list", _phase)
	var previous := _source.calls
	_collect(path, replies)
	_phase.connect(func(event: Transport.OperationEvent) -> void:
		if event.phase == Transport.OperationPhase.JOIN:
			_source.release.emit()
	, CONNECT_ONE_SHOT)
	var joined := await _reads.request_operation(operation, HTTPClient.METHOD_GET, path, {}, {}, null)
	operation.finish(joined)
	var expected := Transport.FailureStage.JOIN if path == "/error" else Transport.FailureStage.NONE
	return _source.calls == previous + 1 and replies.size() == 1 and joined != replies[0] \
			and joined.failed_stage == expected \
			and joined.phase_timings.has(Transport.OperationPhase.JOIN) and joined.data == replies[0].data

func _run() -> void:
	root.add_child(_source)
	root.add_child(_reads)
	_reads.include_path = func(path: String) -> bool: return path == "/items"
	_record("first")
	_record("second")
	_record("page", HTTPClient.METHOD_GET, 2)
	_record("header", HTTPClient.METHOD_GET, 1, {"X-Filter":"all"})
	_record("create", HTTPClient.METHOD_POST)
	_record("create_again", HTTPClient.METHOD_POST)
	_reads.invalidate()
	_record("new_session")
	_source.release.emit()
	_record("refresh")
	_source.release.emit()
	var ok := _source.calls == 7 and _results == {
		"first":1, "second":1, "page":2, "header":3, "create":4,
		"create_again":5, "new_session":6, "refresh":7}
	ok = ok and _issues == {"first":"TYPE_MISMATCH", "second":"TYPE_MISMATCH"}
	ok = ok and _check_shared_errors()
	ok = ok and await _check_synchronous_join("/items")
	ok = ok and await _check_synchronous_join("/error")
	print("Concurrent query isolation ", ok)
	quit(0 if ok else 1)
