extends SceneTree
## Exercises callback validation and call teardown without an external server.

const Transport := preload("res://addons/valio/valio_transport.gd")
const Http := preload("res://addons/valio/valio_http.gd")
const Queries := preload("res://addons/valio/valio_queries.gd")

signal resume_callback


class Delayed extends Transport:
	signal release
	var calls := 0

	func request(_verb: HTTPClient.Method, path: String, _params: Dictionary = {},
			_headers: Dictionary = {}, _body: Variant = null) -> Response:
		calls += 1
		await release
		return null if path == "/missing" else Response.new()


class Receiver extends Node:
	var events: Array[String] = []

	func select(path: String, enabled: bool = true) -> bool:
		return path == "/items" and enabled

	func before(_request: Transport.Request, note: String = "default", suffix: String = "!") -> void:
		events.append(note + suffix)

	func csp(blocked: bool = true) -> bool:
		return blocked


var _failures := 0


func _initialize() -> void:
	_run.call_deferred()


func _run() -> void:
	await _test_queries()
	await _test_http()
	print("ValIO callback failures: %d" % _failures)
	quit(0 if _failures == 0 else 1)


func _test_queries() -> void:
	var source := Delayed.new()
	var reads := Queries.new(source)
	var receiver := Receiver.new()
	root.add_child(source)
	root.add_child(reads)
	root.add_child(receiver)
	for hook: Callable in [
		receiver.select, receiver.select.bind(true),
		func() -> bool: return true,
		func(_path: String): return 1,
		func(_path: String): return null,
		Callable(),
	]:
		reads.include_path = hook
		var replies: Array[Transport.Response] = []
		var previous := source.calls
		_collect(reads, "/items", replies)
		_collect(reads, "/items", replies)
		source.release.emit()
		var shares := hook == receiver.select or hook == receiver.select.bind(true)
		_check(source.calls - previous == (1 if shares else 2) and replies.size() == 2,
				"GET shares only with a boolean predicate of compatible arity: " + str(hook))

	for hook: Callable in [Callable(), func(_path: String) -> bool: return true]:
		reads.include_path = hook
		var missing: Array[Transport.Response] = []
		var previous := source.calls
		_collect(reads, "/missing", missing)
		_collect(reads, "/missing", missing)
		source.release.emit()
		_check(source.calls - previous == (2 if hook.is_null() else 1) and missing.size() == 2
				and _has_issue(missing[0], "INVALID_RESPONSE", "MISSING_RESPONSE")
				and _has_issue(missing[1], "INVALID_RESPONSE", "MISSING_RESPONSE"),
				"missing responses become diagnostics in both direct and shared GETs")

	reads.include_path = func(_path: String) -> bool:
		source.free()
		return false
	var cancelled := await reads.request(HTTPClient.METHOD_GET, "/items")
	_check(cancelled != null and cancelled.error == "CANCELLED", "predicate can release its source")
	cancelled = await reads.request(HTTPClient.METHOD_GET, "/items")
	_check(cancelled != null and cancelled.error == "CANCELLED", "freed source is rejected before the predicate")
	reads.queue_free()
	receiver.queue_free()
	await process_frame


func _test_http() -> void:
	var http := Http.new()
	var receiver := Receiver.new()
	root.add_child(http)
	root.add_child(receiver)
	http.before_request(receiver.before)
	http.before_request(receiver.before.bind("bound"))
	var reply := await http.request(HTTPClient.METHOD_GET, "/items")
	_check(receiver.events == ["default!", "bound!"] and _has_issue(reply, "INVALID_REQUEST", "INVALID_URL"),
			"named and bound middleware accept trailing defaults")
	http.clear_handlers()

	http.web_csp_blocked = receiver.csp
	_check(http._browser_failure() == Http.TransportFailure.WEB_CSP_BLOCKED, "CSP accepts true")
	http.web_csp_blocked = func(): return 1
	_check(http._browser_failure() == Http.TransportFailure.WEB_REJECTED, "CSP rejects non-boolean output")
	http.web_csp_blocked = Callable()
	http.bearer_token_provider = func() -> Variant: return null
	reply = await http.request(HTTPClient.METHOD_GET, "/items")
	_check(_has_issue(reply, "INVALID_REQUEST", "TYPE_MISMATCH"), "bearer provider rejects null")
	http.bearer_token_provider = Callable()

	http.before_request(receiver.before)
	receiver.queue_free()
	reply = await http.request(HTTPClient.METHOD_GET, "/items")
	_check(receiver.events.size() == 2 and _has_issue(reply, "INVALID_REQUEST", "INVALID_HANDLER"),
			"queued receiver is rejected before invocation")
	http.clear_handlers()
	await process_frame

	http.before_request(func(_request: Transport.Request) -> void: await resume_callback)
	var weak_capture := _retain_in_observer(http)
	var replies: Array[Transport.Response] = []
	_collect(http, "/items", replies)
	http.clear_handlers()
	var node := http._pending.keys()[0] as HTTPRequest
	var deadline := node.get_child(-1) as Timer
	_check(_capture_alive(weak_capture) and not deadline.is_stopped(), "active call retains its snapshot")
	http.cancel_all()
	_check(replies.size() == 1 and replies[0].error == "CANCELLED", "cancellation completes once")
	_check(not _capture_alive(weak_capture), "cancelled call releases unused delegates before resumption")
	_check(deadline.is_stopped() and deadline.timeout.get_connections().is_empty()
			and node.request_completed.get_connections().is_empty(), "settlement detaches HTTP and deadline signals")
	resume_callback.emit()
	await process_frame
	_check(http.get_child_count() == 0 and replies.size() == 1, "late resumption leaves no active HTTP nodes")

	http.before_request(func(_request: Transport.Request) -> void: _check(false, "early cancellation prevents middleware"))
	http.child_entered_tree.connect(func(_child: Node) -> void: http.cancel_all(), CONNECT_ONE_SHOT)
	reply = await http.request(HTTPClient.METHOD_GET, "/items")
	_check(reply != null and reply.error == "CANCELLED", "cancellation during node attachment settles the request")
	http.queue_free()
	await process_frame


func _collect(transport: Transport, path: String, replies: Array[Transport.Response]) -> void:
	replies.append(await transport.request(HTTPClient.METHOD_GET, path))


func _observe(_request: Transport.Request, _reply: Transport.Response, _capture: RefCounted) -> void:
	_check(false, "cancelled call cannot run response middleware")


func _retain_in_observer(http: Http) -> WeakRef:
	var captured := RefCounted.new()
	http.after_response(_observe.bind(captured))
	return weakref(captured)


func _capture_alive(reference: WeakRef) -> bool:
	return reference.get_ref() != null


func _has_issue(reply: Transport.Response, error: String, code: String) -> bool:
	return reply != null and reply.error == error and not reply.validation.issues.is_empty() \
			and reply.validation.issues[0].code == code


func _check(condition: bool, label: String) -> void:
	if not condition:
		_failures += 1
		push_error(label)
