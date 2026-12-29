extends "valio_transport.gd"
## Shares in-flight GETs selected by the caller within a single session.
## This decorator never caches completed data. Put it between a generated client and its transport.

const Transport := preload("valio_transport.gd")

## A single pending read. Every waiter receives its own mutable JSON tree.
class _Read extends RefCounted:
	signal done(reply: Response)
	var result: Response

var _source: Transport
var _pending: Dictionary[String, _Read] = {}

## Select eligible read-only routes by encoded path. Empty disables sharing.
var include_path: Callable

func _init(source: Transport) -> void:
	_source = source

## Break sharing before changing account, locale, service or authorization policy.
## Existing calls still belong to their original callers. Cancel them on the source transport.
func invalidate() -> void:
	_pending.clear()

## Only equal GET paths with equal encoded query values can share a request.
## Bypass calls with custom headers, bodies or nonstandard parameter values.
func request(method: HTTPClient.Method, path: String, query: Dictionary = {},
		request_headers: Dictionary = {}, body: Variant = null) -> Response:
	return await _read(null, method, path, query, request_headers, body)

## Forward the owner's operation context and give each waiter its own join event.
func request_operation(operation: OperationCall, method: HTTPClient.Method, path: String,
		query: Dictionary, request_headers: Dictionary, body: Variant) -> Response:
	if get_script().get_base_script() != Transport:
		return await request(method, path, query, request_headers, body)
	return await _read(operation, method, path, query, request_headers, body)

func _read(operation: OperationCall, method: HTTPClient.Method, path: String,
		query: Dictionary, request_headers: Dictionary, body: Variant) -> Response:
	var source := _source
	if not is_instance_valid(source) or source.is_queued_for_deletion():
		return Response.adapter_failure("CANCELLED")
	var parts := PackedStringArray()
	var share := false
	if method == HTTPClient.METHOD_GET and body == null and request_headers.is_empty() \
			and _can_call(include_path, 1):
		var included: Variant = include_path.call(path)
		if not is_instance_valid(source) or source.is_queued_for_deletion():
			return Response.adapter_failure("CANCELLED")
		share = included is bool and included and Parameters.append_query(parts, query)
	if not share:
		var direct := await source.request_operation(operation, method, path, query, request_headers, body)
		return direct if direct != null else Response.missing()
	var key := (path + "?" + "&".join(parts)).sha256_text()
	if _pending.has(key):
		var pending := _pending[key]
		if operation != null:
			operation.enter(OperationPhase.JOIN)
			# A synchronous observer can cancel the owner before the await.
			if pending.result != null:
				return _copy(pending.result)
		var shared: Response = await pending.done
		return _copy(shared)
	var read := _Read.new()
	_pending[key] = read
	var reply := await source.request_operation(operation, method, path, query, request_headers, body)
	if reply == null:
		reply = Response.missing()
	if _pending.get(key) == read:
		_pending.erase(key)
	read.result = reply
	read.done.emit(reply)
	return reply

func _copy(reply: Response) -> Response:
	var copy := Response.new(reply.error)
	copy.status = reply.status
	copy.engine_result = reply.engine_result
	copy.start_error = reply.start_error
	copy.client_status = reply.client_status
	copy.json_error_line = reply.json_error_line
	copy.body_size_limit = reply.body_size_limit
	copy.web_https_to_http = reply.web_https_to_http
	copy.transport_failure = reply.transport_failure
	copy.ok = reply.ok
	if not copy.ok:
		copy.failed_stage = FailureStage.JOIN
	copy.duration_ms = reply.duration_ms
	copy.has_error_data = reply.has_error_data
	copy.error_data = _copy_payload(reply.error_data)
	if reply.validation == null:
		copy.validation = null
	else:
		copy.validation.merge(reply.validation)
	copy.headers = reply.headers.duplicate()
	copy.raw = reply.raw.duplicate()
	copy.data = _copy_payload(reply.data)
	return copy

static func _copy_payload(value: Variant) -> Variant:
	if value is Dictionary or value is Array:
		return value.duplicate(true)
	if value is PackedByteArray:
		return value.duplicate()
	return value
