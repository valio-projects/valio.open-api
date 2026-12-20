extends SceneTree
## Invalid outgoing values must fail before either client entry point reaches the transport.

const Api := preload("res://outgoing/api_client.gd")
const Transport := preload("res://addons/valio/valio_http.gd")


class Recorder extends Transport:
	var calls := 0
	var payload: Variant

	## Records the original wire value and returns an empty success.
	func request(_method: HTTPClient.Method, _path: String, _query: Dictionary = {},
			_request_headers: Dictionary = {}, body: Variant = null) -> Response:
		calls += 1
		payload = body
		var response := Response.new()
		response.ok = true
		response.status = 204
		return response


func _initialize() -> void:
	var http := Recorder.new()
	var api := Api.new(http)
	var item := Api.ModelItem.new()
	item.amount = "oops"
	var result := await api.submit_item(item)
	assert(not result.ok and result.error == "INVALID_REQUEST" and http.calls == 0)

	var request := Api.SubmitItemRequest.new()
	request.body = item
	item.amount = 0
	item.values.append("oops")
	var typed := await api.submit_item_request(request)
	assert(not typed.ok and typed.error == "INVALID_REQUEST" and http.calls == 0)

	result = await api.submit_batch([item])
	assert(not result.ok and result.error == "INVALID_REQUEST" and http.calls == 0)
	result = await api.submit_batch([{"values": [1.5]}])
	assert(not result.ok and result.error == "INVALID_REQUEST" and http.calls == 0)
	result = await api.submit_count("oops")
	assert(not result.ok and result.error == "INVALID_REQUEST" and http.calls == 0)

	item.values[0] = null
	item.values.append(5)
	typed = await api.submit_item_request(request)
	assert(typed.ok and http.calls == 1 and http.payload == {"amount": 0, "values": [null, 5]})
	result = await api.submit_batch([item])
	assert(result.ok and http.calls == 2 and http.payload == [item.to_dict()])
	result = await api.submit_batch()
	assert(result.ok and http.calls == 3 and http.payload == null)
	result = await api.submit_count(null)
	assert(result.ok and http.calls == 4 and http.payload == "null".to_utf8_buffer())
	result = await api.submit_count(0)
	assert(result.ok and http.calls == 5 and http.payload == 0)
	http.free()
	print("VALIO_OUTGOING_OK")
	quit()
