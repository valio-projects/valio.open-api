@abstract
extends Node
## Minimal Godot 4.5+ transport contract used by generated clients.
## Derive a test double or an alternative transport without inheriting the HTTP implementation.

const Types := preload("valio_types.gd")
const Request := Types.Request
const Response := Types.Response
const OperationDiagnostic := Types.OperationDiagnostic
const OperationPhase := Types.OperationPhase
const OperationEvent := Types.OperationEvent
const OperationCall := Types.OperationCall
const TransportFailure := Types.TransportFailure
const HttpFailure := Types.HttpFailure
const DataFailure := Types.DataFailure
const FailureStage := Types.FailureStage
const DiagnosticCode := Types.DiagnosticCode
const CallFailure := Types.CallFailure
const Validation := Types.Validation
const Parameters := preload("valio_parameters.gd")
const PathStyle := Parameters.PathStyle
const QueryList := Parameters.QueryList
const Form := preload("valio_form.gd")

## Encodes one route placeholder. Matrix paths require the original, unescaped parameter name.
static func encode_path_segment(value: Variant, style: PathStyle = PathStyle.SIMPLE,
		explode := false, wire_name := "") -> String:
	return Parameters.encode_path_segment(value, style, explode, wire_name)

## Checks callback lifetime and arity, including trailing defaults on named methods.
static func _can_call(handler: Callable, count: int) -> bool:
	if not handler.is_valid() or handler.get_unbound_arguments_count() > count:
		return false
	var receiver := handler.get_object()
	if receiver != null and receiver.is_queued_for_deletion():
		return false
	var declared := handler.get_argument_count()
	if declared == count:
		return true
	if receiver == null or declared < count:
		return false
	var method_name := handler.get_method()
	if receiver.has_method(method_name):
		for method: Dictionary in receiver.get_method_list():
			if method.name == method_name:
				return declared - method.default_args.size() <= count
	return false


## Sends a single call. Implementations must resolve to one Response, including on failure.
## [param path] is already escaped. [param query] and [param request_headers] use wire names.
## [param body] may be JSON, Form, bytes or null for a request without a body.
@abstract func request(method: HTTPClient.Method, path: String, query: Dictionary = {},
		request_headers: Dictionary = {}, body: Variant = null) -> Response


## Generated entry point. Existing transport implementations keep their five-argument request.
func request_operation(_operation: OperationCall, method: HTTPClient.Method, path: String,
		query: Dictionary, request_headers: Dictionary, body: Variant) -> Response:
	return await request(method, path, query, request_headers, body)
