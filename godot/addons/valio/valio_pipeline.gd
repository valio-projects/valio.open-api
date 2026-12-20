extends RefCounted
## Per-call state. Awaited middleware may resume after cancellation or scene replacement.

const Types := preload("valio_types.gd")
const Request := Types.Request
const Response := Types.Response
const Policy := preload("valio_policy.gd")
const Codec := preload("valio_codec.gd")

signal prepared(message: Codec.Message)
signal completed(response: Response)

var request: Request
var response: Response
var _started_ms := Time.get_ticks_msec()
var _base_url: String
var _headers: Dictionary
var _provider: Callable
var _before: Array[Callable]
var _after: Array[Callable]
var _errors: Array[Callable]
var _statuses: Dictionary[int, Array]


func _init(source: Request, policy: Policy) -> void:
	request = source.copy()
	_base_url = policy.base_url
	_headers = policy.headers.duplicate(true)
	_provider = policy.bearer_token_provider
	_before = policy.before.duplicate()
	_after = policy.after.duplicate()
	_errors = policy.errors.duplicate()
	_statuses = policy.statuses.duplicate(true)


## Runs request middleware in order and resolves credentials immediately before encoding.
func start() -> void:
	var anonymous := request.skip_auth
	for handler in _before:
		if not handler.is_valid() or handler.get_argument_count() != 1:
			finish(Response.new("INVALID_REQUEST", "transport.before_request", "INVALID_HANDLER", "one argument"))
			return
		await handler.call(request)
		if response != null:
			return
		anonymous = anonymous or request.skip_auth
	request.skip_auth = anonymous
	var token := ""
	if not anonymous and not _provider.is_null():
		if not _provider.is_valid() or _provider.get_argument_count() != 0:
			finish(Response.new("INVALID_REQUEST", "transport.bearer_token_provider", "INVALID_HANDLER", "no arguments"))
			return
		var supplied: Variant = await _provider.call()
		if response != null:
			return
		if not (supplied is String or supplied is StringName):
			finish(Response.new("INVALID_REQUEST", "transport.bearer_token_provider", "TYPE_MISMATCH", "string"))
			return
		token = str(supplied)
	var invalid := Response.new("INVALID_REQUEST")
	var message := Codec.encode(request, _base_url, _headers, token, invalid.validation)
	if message == null:
		finish(invalid)
	else:
		prepared.emit(message)


## Processes the decoded response once, in registration order.
func accept(reply: Response) -> void:
	reply.duration_ms = Time.get_ticks_msec() - _started_ms
	for handler in _after:
		if not handler.is_valid() or handler.get_argument_count() != 2:
			reply.error = "INVALID_RESPONSE"
			reply.validation.add("transport.after_response", "INVALID_HANDLER", "two arguments")
			break
		await handler.call(request, reply)
		if response != null:
			return
	reply.ok = reply.error.is_empty() and reply.status >= 200 and reply.status < 300
	finish(reply)


## Settles exactly once, including cancellation during a suspended callback.
func finish(reply: Response) -> void:
	if response != null:
		return
	reply.duration_ms = Time.get_ticks_msec() - _started_ms
	response = reply
	completed.emit(response)


## Dispatches synchronous status and error observers after removal from the active set.
func notify_handlers() -> void:
	if response.error == "CANCELLED":
		return
	if response.status > 0:
		for handler: Callable in _statuses.get(response.status, []):
			if handler.is_valid() and handler.get_argument_count() == 2:
				handler.call(request, response)
	if not response.ok:
		for handler in _errors:
			if handler.is_valid() and handler.get_argument_count() == 2:
				handler.call(request, response)
