extends SceneTree
## Verifies isolation across users, concurrent decoding and non-idempotent operations.
const Transport := preload("res://addons/valio/valio_transport.gd")
const Queries := preload("res://addons/valio/valio_queries.gd")

class Delayed extends Transport:
	signal release
	var calls := 0

	## Holds a synthetic response until the test releases all outstanding operations.
	func request(_verb: HTTPClient.Method, _path: String, _params: Dictionary = {},
			_headers: Dictionary = {}, _body: Variant = null) -> Response:
		calls += 1
		var number := calls
		await release
		var reply := Response.new()
		reply.ok = true
		reply.status = 200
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
	print("Concurrent query isolation ", ok)
	quit(0 if ok else 1)
