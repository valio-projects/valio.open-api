extends SceneTree
## Byte-level checks for the same codec used by HTTPRequest, without external services.

const Codec := preload("res://addons/valio/valio_codec.gd")
const Transport := preload("res://addons/valio/valio_http.gd")
const Form := Transport.Form
const QueryList := Transport.QueryList
const Request := Transport.Request
const BASE_URL := "https://example.test/api"

var _failed := false


func _initialize() -> void:
	_url_encoded()
	_multipart()
	_parameters()
	_invalid_input()
	if not _failed:
		print("VALIO_FORMS_OK")
	quit(1 if _failed else 0)


func _check(condition: bool, label: String) -> void:
	if not condition:
		push_error(label)
		_failed = true


func _url_encoded() -> void:
	var fields := {&"имя": &"Л +&=🌐*~!", "a b": [0, false, 1.25, null], "empty": "", "absent": null}
	var form := Form.new(fields)
	var request := Request.new(HTTPClient.METHOD_POST, "/submit", {}, {}, form)
	var message := Codec.encode(request, BASE_URL, {"content-type": "application/json"}, "")
	_check(message.headers == PackedStringArray(["Content-Type: application/x-www-form-urlencoded"]),
			"form overrides default Content-Type once")
	var expected := "%D0%B8%D0%BC%D1%8F=%D0%9B+%2B%26%3D%F0%9F%8C%90*%7E%21&a+b=0&a+b=false&a+b=1.25&empty="
	_check(message.body == expected.to_utf8_buffer(), "UTF-8 form escaping and repeated keys")
	_check(Form.new({}).encode().body.is_empty(), "empty form has zero bytes")


func _multipart() -> void:
	var bytes := PackedByteArray([0, 255, 13, 10, 128, 42])
	var upload := Form.File.new("фото.png", bytes.duplicate(), "image/png")
	var docs: Array[Variant] = [upload, bytes.duplicate()]
	var fields := {"note": "Привет 🌐", "docs": docs, "meta": {"ok": true}, "skip": null}
	var files := {"docs": Form.FileField.new(true, true), "optional": Form.FileField.new(false, false)}
	var request := Request.new(HTTPClient.METHOD_POST, "/upload", {}, {}, Form.new(fields, true, files)).copy()
	upload.data[0] = 77
	upload.filename = "changed"
	fields.docs[1][1] = 99
	fields.meta.ok = false
	var message := Codec.encode(request, BASE_URL, {"Content-Type": "application/json"}, "")
	var prefix := "Content-Type: multipart/form-data; boundary="
	_check(message.headers.size() == 1 and message.headers[0].begins_with(prefix), "multipart Content-Type")
	var boundary := message.headers[0].trim_prefix(prefix)
	_check(not boundary.is_empty() and boundary.length() <= 70, "non-empty boundary")
	var part := "--" + boundary + "\r\nContent-Disposition: form-data; name="
	var expected := (part + "\"note\"\r\n\r\nПривет 🌐\r\n").to_utf8_buffer()
	for info in [["фото.png", "image/png"], ["file.bin", "application/octet-stream"]]:
		expected.append_array((part + "\"docs\"; filename=\"" + info[0] + "\"\r\nContent-Type: "
				+ info[1] + "\r\n\r\n").to_utf8_buffer())
		expected.append_array(bytes)
		expected.append_array("\r\n".to_utf8_buffer())
	expected.append_array((part + "\"meta\"\r\nContent-Type: application/json\r\n\r\n{\"ok\":true}\r\n"
			+ "--" + boundary + "--\r\n").to_utf8_buffer())
	_check(message.body == expected, "multipart exact framing, request isolation and unmodified binary data")


func _parameters() -> void:
	var source := ["a,b", "x/y"]
	var query := {&"a b": ["first+", "second"], "csv": QueryList.new(source, ","),
			"space": QueryList.new(["one", "two"], "%20"), "pipe": QueryList.new(["one", "two"], "%7C"),
			"missing": QueryList.new(null, ","), "empty": QueryList.new([""], ",")}
	source.clear()
	var route := "/items/" + Transport.encode_path_segment(["a,b", "x/y", ".."])
	var request := Request.new(HTTPClient.METHOD_GET, route, query, {"X-Tags": ["one", 2, false]})
	var message := Codec.encode(request, BASE_URL, {}, "")
	var expected := BASE_URL + "/items/a%2Cb,x%2Fy,%2E%2E?a%20b=first%2B&a%20b=second"
	expected += "&csv=a%2Cb,x%2Fy&space=one%20two&pipe=one%7Ctwo&empty="
	_check(message.url == expected, "simple path and repeated or delimited query arrays")
	_check(message.headers == PackedStringArray(["X-Tags: one,2,false"]), "simple header array")


func _invalid_input() -> void:
	var bytes := PackedByteArray([123, 10])
	var single := {"file": Form.FileField.new(true, false)}
	var multiple := {"file": Form.FileField.new(true, true)}
	_reject_form(Form.new({}, true, single), "request.body.file", "REQUIRED")
	_reject_form(Form.new({"file": "text"}, true, single), "request.body.file", "TYPE_MISMATCH")
	_reject_form(Form.new({"file": bytes}, true, multiple), "request.body.file", "TYPE_MISMATCH")
	_reject_form(Form.new({"file": [bytes, "text"]}, true, multiple), "request.body.file[1]", "TYPE_MISMATCH")
	_reject_form(Form.new({"file": bytes}), "request.body.file", "TYPE_MISMATCH")
	_reject_form(Form.new({"nested": [["x"]]}), "request.body.nested[0]", "TYPE_MISMATCH")
	_reject_form(Form.new({"bad": NAN}), "request.body.bad", "TYPE_MISMATCH")
	_reject_form(Form.new({"bad\r\nX-Injected: 1": "text"}, true), "request.body", "INVALID_FIELD_NAME")
	_reject_form(Form.new({"bad\"name": "text"}, true), "request.body", "INVALID_FIELD_NAME")
	_reject_form(Form.new({"doc": Form.File.new("../name", bytes)}, true),
			"request.body.doc.filename", "INVALID_FILENAME")
	_reject_form(Form.new({"doc": Form.File.new("a\r\nX-Injected: 1", bytes)}, true),
			"request.body.doc.filename", "INVALID_FILENAME")
	_reject_form(Form.new({"doc": Form.File.new("a", bytes, "text/plain\nX-Injected: 1")}, true),
			"request.body.doc.content_type", "INVALID_CONTENT_TYPE")
	_reject_form(Form.new({"bad": {"nested": INF}}, true), "request.body.bad", "TYPE_MISMATCH")
	_reject(Request.new(HTTPClient.METHOD_GET, "/a", {}, {"X-Bad": ["ok", "bad\r\nInjected: 1"]}),
			'request.headers["X-Bad"]', "INVALID_HEADER_VALUE")
	_reject(Request.new(HTTPClient.METHOD_GET, "/a", {"q": QueryList.new(["x"], "&other=")}),
			"request.query.q", "INVALID_QUERY_LIST")
	_reject(Request.new(HTTPClient.METHOD_GET, "/a", {"q": QueryList.new([INF], ",")}),
			"request.query.q[0]", "TYPE_MISMATCH")
	_reject(Request.new(HTTPClient.METHOD_GET, "/a/" + Transport.encode_path_segment([{}])),
			"request.path", "INVALID_PATH")
	_reject(Request.new(HTTPClient.METHOD_GET, "/a/" + Transport.encode_path_segment("x", Transport.PathStyle.MATRIX)),
			"request.path", "INVALID_PATH")
	_reject(Request.new(HTTPClient.METHOD_GET, "/a/" + Transport.encode_path_segment(["x", []], Transport.PathStyle.LABEL, true)),
			"request.path", "INVALID_PATH")


func _reject_form(form: Form, path: String, code: String) -> void:
	_reject(Request.new(HTTPClient.METHOD_POST, "/send", {}, {}, form), path, code)


func _reject(request: Request, path: String, code: String) -> void:
	var validation := Transport.Validation.new()
	_check(Codec.encode(request, BASE_URL, {}, "", validation) == null, "reject malformed " + path)
	_check(not validation.ok, "diagnostics mark rejected " + path)
	_check(validation.issues.size() == 1, "one issue at " + path)
	if validation.issues.is_empty():
		return
	var issue := validation.issues[0]
	_check(issue.path == path, "expected " + path + " but got " + issue.path)
	_check(issue.code == code, "expected " + code + " but got " + issue.code)
	_check(not issue.expected.contains("Injected"), "do not log rejected values")
