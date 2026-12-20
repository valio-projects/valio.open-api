extends SceneTree
## Real generated calls against the private Kestrel endpoint passed by the test runner.

const Http := preload("res://addons/valio/valio_http.gd")
const Api := preload("res://client/api_client.gd")

var _failed := false


func _initialize() -> void:
	_run.call_deferred()


func _run() -> void:
	var http := Http.new()
	root.add_child(http)
	http.base_url = OS.get_cmdline_user_args()[0] + "/v1"
	http.timeout = 3.0
	var api := Api.new(http)
	var request := Api.ChangeItemRequest.new()
	request.path.item_id = "omitted"
	request.query.search_term = "blue & green"
	request.body = Api.ModelItemRequest.new()
	request.body.display_name = "Café 🌍"
	request.headers.x_client_id = "editor-42"
	var result: Api.ChangeItemResponse = await api.change_item_request(request)
	_check(not result.ok and result.error == "INVALID_REQUEST" and result.status == 0,
			"an unset required boolean is not the same as false")
	request.body.active = false
	request.headers = Api.ChangeItemRequest.Headers.new()
	result = await api.change_item_request(request)
	_check(not result.ok and result.error == "INVALID_REQUEST" and result.status == 0,
			"missing required header fails locally")

	request.headers.x_client_id = "editor-42"
	result = await api.change_item_request(request)
	_check(result.ok, "omit unset optional parameters")
	request.path.item_id = "a/b +?"
	request.query.notify = false
	request.headers.x_retry_attempt = 0
	result = await api.change_item_request(request)
	_check(result.ok and result.status == 200 and result.has_data, "successful response: " + result.error)
	_check(result.data is Api.ModelItemResult and result.data.revision == 7, "typed success value")
	_check(result.as_http_409() == null, "error reader excludes successful responses")
	_check(result.headers.has("X-Revision: 7") and result.raw.get_string_from_utf8() == '{"revision":7}',
			"original headers and bytes")

	request.path.item_id = "malformed"
	result = await api.change_item_request(request)
	_check(not result.ok and not result.has_data and result.data == null and result.status == 200
			and result.error == "INVALID_RESPONSE" and result.response.data == {"revision": "wrong"},
			"wrong JSON field type preserves the wire value outside typed data")

	request.path.item_id = "conflict"
	result = await api.change_item_request(request)
	_check(not result.ok and not result.has_data and result.data == null and result.status == 409
			and result.error == "HTTP_ERROR" and result.response.data == {"reason": "changed"},
			"HTTP errors remain available through the transport response")
	var conflict := result.as_http_409()
	_check(conflict != null and conflict.reason == "changed", "typed HTTP error")
	result.response.data = {"reason":false}
	_check(result.as_http_409() == null, "unexpected error shape")

	var form := Api.SubmitFormRequest.new()
	form.body = Api.ModelSubmitForm.new()
	form.body.name = "A + B & C"
	form.body.count = 0
	form.body.tags = ["a+b", "北"]
	var saved: Api.SubmitFormResponse = await api.submit_form_request(form)
	_check(saved.ok and saved.status == 204 and not saved.has_data, "URL-encoded form: " + saved.error)

	var upload := Api.UploadItemRequest.new()
	upload.body = Api.ModelUploadItemFormModel.new()
	upload.body.name = "Фото"
	upload.body.tags = ["one", "two"]
	var sent: Api.UploadItemResponse = await api.upload_item_request(upload)
	_check(not sent.ok and sent.status == 0 and sent.error == "INVALID_REQUEST", "required file is missing")
	upload.body.file = PackedByteArray([0, 255, 13, 10, 128, 0])
	sent = await api.upload_item_request(upload)
	_check(sent.ok and sent.status == 204 and not sent.has_data, "multipart upload: " + sent.error)
	if not _failed:
		print("VALIO_LOOPBACK_OK")
	quit(1 if _failed else 0)


func _check(condition: bool, label: String) -> void:
	if not condition:
		_failed = true
		push_error("Loopback check failed: " + label)
