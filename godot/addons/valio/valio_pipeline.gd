extends RefCounted
## Per-call state. Awaited middleware may resume after cancellation or scene replacement.

const Types := preload("valio_types.gd")
const Request := Types.Request
const Response := Types.Response
const Policy := preload("valio_policy.gd")
const Codec := preload("valio_codec.gd")
const Transport := preload("valio_transport.gd")

signal prepared(message: Codec.Message)
signal completed(response: Response)

var request: Request
var response: Response
var operation: Types.OperationCall
var stage := Types.FailureStage.APPLICATION
var body_size_limit := -1
var web_https_to_http := false
var _started_ms := Time.get_ticks_msec()
var _base_url: String
var _headers: Dictionary
var _provider: Callable
var _before: Array[Callable]
var _after: Array[Callable]
var _errors: Array[Callable]
var _statuses: Dictionary[int, Array]


func _init(source: Request, policy: Policy, observer: Types.OperationCall = null) -> void:
	request = source.copy()
	operation = observer
	if operation != null:
		request.context.operation_id = operation.operation_id
	_base_url = policy.base_url
	_headers = policy.headers.duplicate(true)
	_provider = policy.bearer_token_provider
	_before = policy.before.duplicate()
	_after = policy.after.duplicate()
	_errors = policy.errors.duplicate()
	_statuses = policy.statuses.duplicate(true)


## Runs request middleware in order and resolves credentials immediately before encoding.
func start() -> void:
	if response != null:
		return
	var anonymous := request.skip_auth
	for handler in _before:
		if not Transport._can_call(handler, 1):
			finish(Response.new("INVALID_REQUEST", "transport.before_request", "INVALID_HANDLER", "one argument"))
			return
		await handler.call(request)
		if response != null:
			return
		anonymous = anonymous or request.skip_auth
	request.skip_auth = anonymous
	var token := ""
	if not anonymous and not _provider.is_null():
		if not Transport._can_call(_provider, 0):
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
		stage = Types.FailureStage.SERIALIZATION
		finish(invalid)
	else:
		prepared.emit(message)


## Processes the decoded response once, in registration order.
func accept(reply: Response) -> void:
	if response != null:
		return
	stage = Types.FailureStage.APPLICATION
	if operation != null:
		reply.operation_id = operation.operation_id
		reply.attempt = operation.attempt
	reply.duration_ms = Time.get_ticks_msec() - _started_ms
	for handler in _after:
		if not Transport._can_call(handler, 2):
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
	if reply.ok:
		reply.failed_stage = Types.FailureStage.NONE
	elif reply.failed_stage == Types.FailureStage.NONE:
		reply.failed_stage = stage
	reply.body_size_limit = body_size_limit
	reply.web_https_to_http = web_https_to_http
	if operation != null:
		reply.operation_id = operation.operation_id
		reply.attempt = operation.attempt
	reply.duration_ms = Time.get_ticks_msec() - _started_ms
	response = reply
	completed.emit(response)
	# A callback may still be awaiting application code after the call has settled.
	request = null
	_headers.clear()
	_provider = Callable()
	_before.clear()
	_after.clear()
	_errors.clear()
	_statuses.clear()


## Dispatches synchronous status and error observers after removal from the active set.
func notify_handlers() -> void:
	if response.error == "CANCELLED":
		return
	if response.status > 0:
		for handler: Callable in _statuses.get(response.status, []):
			if Transport._can_call(handler, 2):
				handler.call(request, response)
	if not response.ok:
		for handler in _errors:
			if Transport._can_call(handler, 2):
				handler.call(request, response)
