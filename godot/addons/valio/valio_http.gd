extends "valio_transport.gd"
## HTTP transport for generated ValIO clients. Add to the scene tree before sending requests.

const Policy := preload("valio_policy.gd")
const Pipeline := preload("valio_pipeline.gd")
const Codec := preload("valio_codec.gd")

var _policy := Policy.new()
var _pending: Dictionary[HTTPRequest, Pipeline] = {}
var _exiting := false

## Absolute HTTP(S) URL with an optional prefix. Changing it cancels calls to the prior URL.
var base_url: String:
	get: return _policy.base_url
	set(value):
		if value != _policy.base_url:
			_policy.base_url = value
			cancel_all()
## Per-client defaults. Request headers override matching names case-insensitively.
var headers: Dictionary:
	get: return _policy.headers
	set(value): _policy.headers = value
## Positive deadline in real-time seconds, including middleware and token acquisition.
var timeout: float:
	get: return _policy.timeout
	set(value): _policy.timeout = value
## Maximum accepted response size in bytes.
var body_size_limit: int:
	get: return _policy.body_size_limit
	set(value): _policy.body_size_limit = value
## Optional zero-argument supplier of a bearer token. Empty means no injected credentials.
var bearer_token_provider: Callable:
	get: return _policy.bearer_token_provider
	set(value): _policy.bearer_token_provider = value
## Optional synchronous browser observer for the configured API. Returns true only for an
## enforced connect-src violation against that API. The browser does not disclose CORS reasons.
var web_csp_blocked: Callable


func _enter_tree() -> void:
	_exiting = false


func _exit_tree() -> void:
	_exiting = true
	cancel_all()


## Appends a synchronous or asynchronous interceptor receiving the private Request copy.
func before_request(handler: Callable) -> void:
	_policy.before.append(handler)


## Appends an interceptor receiving Request and decoded Response before model conversion.
func after_response(handler: Callable) -> void:
	_policy.after.append(handler)


## Registers a synchronous Request and Response observer for one HTTP status.
func on_status(status: int, handler: Callable) -> void:
	_policy.on_status(status, handler)


## Registers a synchronous Request and Response observer for failures except cancellation.
func on_error(handler: Callable) -> void:
	_policy.errors.append(handler)


## Removes future middleware and observers, preserving the bearer supplier and HTTP defaults.
func clear_handlers() -> void:
	_policy.clear_handlers()


## Completes calls active at invocation with CANCELLED, without running status or error observers.
func cancel_all() -> void:
	for http: HTTPRequest in _pending.keys():
		_abort(http, "CANCELLED")


## Sends one request to an encoded path. Null omits the body, PackedByteArray sends raw bytes.
func request(method: HTTPClient.Method, path: String, query: Dictionary = {},
		request_headers: Dictionary = {}, body: Variant = null) -> Response:
	return await send(Request.new(method, path, query, request_headers, body))


## Keep custom request overrides in control of their own dispatch.
func request_operation(operation: OperationCall, method: HTTPClient.Method, path: String,
		query: Dictionary, request_headers: Dictionary, body: Variant) -> Response:
	if get_script().get_base_script() != preload("valio_transport.gd"):
		return await request(method, path, query, request_headers, body)
	return await _send(Request.new(method, path, query, request_headers, body), operation)


## Sends one isolated copy of a typed request. No operation is retried automatically.
func send(source: Request) -> Response:
	return await _send(source, null)


## Sends [param source] on behalf of [param operation], retaining middleware metadata and phase signals.
## A retry decorator can pass a fresh request while keeping the generated operation's clock.
func send_operation(source: Request, operation: OperationCall) -> Response:
	return await _send(source, operation)


func _send(source: Request, operation: OperationCall) -> Response:
	if operation != null and operation.attempt > 0:
		operation.reset_exchange()
	if _exiting or not is_inside_tree() or is_queued_for_deletion():
		return Response.adapter_failure("CANCELLED")
	if source == null:
		return Response.adapter_failure("INVALID_REQUEST", "request", "REQUIRED", "Request")
	var call := Pipeline.new(source, _policy, operation)
	var http := HTTPRequest.new()
	var deadline := Timer.new()
	http.add_child(deadline)
	_pending[http] = call
	call.completed.connect(_finish.bind(http, deadline), CONNECT_ONE_SHOT)
	if not is_finite(timeout) or timeout <= 0.0:
		call.finish(Response.new("INVALID_REQUEST", "transport.timeout", "OUT_OF_RANGE", "positive seconds"))
		return call.response
	if body_size_limit < 0:
		call.finish(Response.new("INVALID_REQUEST", "transport.body_size_limit", "OUT_OF_RANGE", "nonnegative bytes"))
		return call.response

	http.body_size_limit = body_size_limit
	call.body_size_limit = http.body_size_limit
	http.max_redirects = 0
	http.process_mode = Node.PROCESS_MODE_ALWAYS
	http.request_completed.connect(_on_completed.bind(http), CONNECT_ONE_SHOT)
	call.prepared.connect(_dispatch.bind(http), CONNECT_ONE_SHOT)
	deadline.ignore_time_scale = true
	deadline.one_shot = true
	deadline.timeout.connect(_abort.bind(http, "TIMEOUT"))
	add_child(http)
	if call.response != null:
		return call.response
	deadline.start(timeout)
	call.start()
	if call.response != null:
		return call.response
	return await call.completed


func _dispatch(message: Codec.Message, http: HTTPRequest) -> void:
	var call := _pending[http]
	call.stage = FailureStage.HTTP_SEND
	if OS.has_feature("web") and message.url.begins_with("http://"):
		var location := JavaScriptBridge.get_interface("location")
		call.web_https_to_http = location != null and location.protocol == "https:"
	if call.operation != null:
		call.operation.enter(OperationPhase.HTTP_SEND)
		if call.response != null:
			return
	var result := http.request_raw(message.url, message.headers, call.request.method, message.body)
	if call.operation != null:
		call.operation.dispatched(message.headers, result == OK)
	if result != OK:
		var reply := Response.new("NETWORK", "transport.connection", "START_FAILED")
		if result == ERR_INVALID_PARAMETER:
			reply.error = "INVALID_REQUEST"
		reply.start_error = result
		reply.transport_failure = TransportFailure.START_FAILED
		call.finish(reply)


func _abort(http: HTTPRequest, code: String) -> void:
	if _pending.has(http):
		var reply := Response.new(code)
		if _pending[http].stage == FailureStage.HTTP_SEND:
			reply.client_status = http.get_http_client_status()
			if reply.client_status == HTTPClient.STATUS_BODY:
				reply.failed_stage = FailureStage.HTTP_RECEIVE
		http.cancel_request()
		if code == "TIMEOUT":
			reply.transport_failure = TransportFailure.TIMEOUT
			reply.validation.add("transport.timeout", "TIMEOUT")
		_pending[http].finish(reply)


func _on_completed(result: int, status: int, response_headers: PackedStringArray,
		body: PackedByteArray, http: HTTPRequest) -> void:
	var call := _pending.get(http) as Pipeline
	if call == null:
		return
	call.stage = FailureStage.HTTP_RECEIVE
	var reply := Codec.decode(result, status, response_headers, body, call.request.method == HTTPClient.METHOD_HEAD)
	reply.body_size_limit = call.body_size_limit
	reply.web_https_to_http = call.web_https_to_http
	if OS.has_feature("web") and status == 0 and result == HTTPRequest.RESULT_CONNECTION_ERROR:
		reply.transport_failure = _browser_failure()
		if reply.transport_failure == TransportFailure.WEB_CSP_BLOCKED:
			reply.failed_stage = FailureStage.HTTP_SEND
	if call.operation != null:
		call.operation.enter(OperationPhase.HTTP_RECEIVE, reply)
	call.accept(reply)


func _browser_failure() -> TransportFailure:
	if _can_call(web_csp_blocked, 0):
		var blocked: Variant = web_csp_blocked.call()
		if blocked is bool and blocked:
			return TransportFailure.WEB_CSP_BLOCKED
	var navigator := JavaScriptBridge.get_interface("navigator")
	if navigator != null and navigator.onLine == false:
		return TransportFailure.WEB_OFFLINE
	return TransportFailure.WEB_REJECTED


func _finish(_response: Response, http: HTTPRequest, deadline: Timer) -> void:
	var call := _pending[http]
	_pending.erase(http)
	deadline.stop()
	var timeout_handler := _abort.bind(http, "TIMEOUT")
	if deadline.timeout.is_connected(timeout_handler):
		deadline.timeout.disconnect(timeout_handler)
	var response_handler := _on_completed.bind(http)
	if http.request_completed.is_connected(response_handler):
		http.request_completed.disconnect(response_handler)
	var dispatch_handler := _dispatch.bind(http)
	if call.prepared.is_connected(dispatch_handler):
		call.prepared.disconnect(dispatch_handler)
	http.queue_free()
	call.notify_handlers()
