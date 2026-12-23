@abstract
extends Node
## Minimal Godot 4.5+ transport contract used by generated clients.
## Derive a test double or an alternative transport without inheriting the HTTP implementation.

const Types := preload("valio_types.gd")
const Request := Types.Request
const Response := Types.Response
const TransportFailure := Types.TransportFailure
const HttpFailure := Types.HttpFailure
const Validation := Types.Validation
const Parameters := preload("valio_parameters.gd")
const QueryList := Parameters.QueryList
const Form := preload("valio_form.gd")

## Encodes a scalar or a simple-style list for a single route placeholder.
static func encode_path_segment(value: Variant) -> String:
	return Parameters.encode_path_segment(value)

## Sends a single call. Implementations must resolve to one Response, including on failure.
## [param path] is already escaped. [param query] and [param request_headers] use wire names.
## [param body] may be JSON, Form, bytes or null for a request without a body.
@abstract func request(method: HTTPClient.Method, path: String, query: Dictionary = {},
		request_headers: Dictionary = {}, body: Variant = null) -> Response
