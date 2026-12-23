extends "valio_transport.gd"
## Shares in-flight GETs selected by the caller within a single session.
## This decorator never caches completed data. Put it between a generated client and its transport.

const Transport := preload("valio_transport.gd")

## A single pending read. Every waiter receives its own mutable JSON tree.
class _Read extends RefCounted:
	signal done(reply: Response)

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
	if not is_instance_valid(_source):
		return Response.new("CANCELLED")
	var parts := PackedStringArray()
	if method != HTTPClient.METHOD_GET or body != null or not request_headers.is_empty() \
			or not include_path.is_valid() or not include_path.call(path) \
			or not Parameters.append_query(parts, query):
		return await _source.request(method, path, query, request_headers, body)
	var key := (path + "?" + "&".join(parts)).sha256_text()
	if _pending.has(key):
		var shared: Response = await _pending[key].done
		return _copy(shared)
	var read := _Read.new()
	_pending[key] = read
	var reply := await _source.request(method, path, query, request_headers, body)
	if reply == null:
		reply = Response.missing()
	if _pending.get(key) == read:
		_pending.erase(key)
	read.done.emit(reply)
	return reply

func _copy(reply: Response) -> Response:
	var copy := Response.new(reply.error)
	copy.status = reply.status
	copy.engine_result = reply.engine_result
	copy.start_error = reply.start_error
	copy.transport_failure = reply.transport_failure
	copy.ok = reply.ok
	copy.duration_ms = reply.duration_ms
	copy.has_error_data = reply.has_error_data
	copy.error_data = _copy_payload(reply.error_data)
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
