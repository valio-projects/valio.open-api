extends SceneTree
## Consumer of two independently generated API directories in a clean Godot project.

const Transport := preload("res://addons/valio/valio_transport.gd")
const Queries := preload("res://addons/valio/valio_queries.gd")
const Entries := preload("res://native/api_client.gd")
const Entry := preload("res://native/models/entry.gd")
const Items := preload("res://items/api_client.gd")
const Item := preload("res://items/models/base.gd")
const State := preload("res://items/enums/state.gd")
const Field := preload("res://recursive/models/field.gd")
const Record := preload("res://recursive/models/reference.gd")

var _failed := false


class RecordingTransport extends Transport:
	var calls := 0
	var verb: HTTPClient.Method
	var route: String
	var parameters: Dictionary
	var sent_headers: Dictionary
	var payload: Variant
	var status := 200
	var reply: Variant

	func request(method: HTTPClient.Method, path: String, query: Dictionary = {},
			request_headers: Dictionary = {}, body: Variant = null) -> Response:
		calls += 1
		verb = method
		route = path
		parameters = query
		sent_headers = request_headers
		payload = body
		await get_tree().process_frame
		var response := Response.new()
		response.status = status
		response.ok = status >= 200 and status < 300
		response.error = "" if response.ok else "HTTP_ERROR"
		response.data = reply
		return response


func _initialize() -> void:
	_run.call_deferred()


func _run() -> void:
	_check(State.READY == "ready" and State.DONE == "done", "enum constants retain wire values")
	var nested := {"Fields": {"a": {"Value": 10, "Reference": null}}, "Children": [{"Leaf": {"Name": "x"}}]}
	var record := Record.from_dict(nested)
	_check(record.fields.a is Field and record.children[0] is Field, "nested models in dictionaries and arrays")
	_check(record.children[0].leaf.name == "x", "nested model loaded from a sibling script")
	_check(record.to_dict() == nested, "original JSON casing, omitted keys and explicit nulls")
	var manual := Record.new()
	_check(manual.to_dict().is_empty(), "unset optional collections do not produce keys")
	manual.children.append(Field.from_dict({"Value": 10}))
	_check(manual.to_dict() == {"Children": [{"Value": 10}]}, "mutating a typed collection includes it in JSON")
	manual.fields = null
	_check(manual.to_dict().has("Fields") and manual.to_dict().Fields == null, "explicit null survives assignment")

	var http := RecordingTransport.new()
	root.add_child(http)
	var entries := Entries.new(http)
	var wire := {"id": 7, "label": "Привет 🌍", "score": -2.25, "active": false, "tags": ["a", "b"]}
	http.reply = JSON.parse_string(JSON.stringify(wire))
	var response := await entries.get_entry("a/b +?", "blue & green", "trace-1")
	_check(http.verb == HTTPClient.METHOD_GET and http.route == "/entries/a%2Fb%20%2B%3F", "encoded path segment")
	_check(http.parameters == {"query.value": "blue & green"}, "original query name and raw value")
	_check(http.sent_headers.get("X-Request-ID") == "trace-1", "original header name")
	_check(response.ok and response.data is Entry and response.data.id is int, "typed model and integer")
	_check(response.data.to_dict() == wire, "JSON round trip including Unicode, false, fractions and arrays")

	http.reply = [http.reply, http.reply]
	response = await entries.list_entries()
	_check(response.data.size() == 2 and response.data[0] is Entry and response.data[1] is Entry, "array of models")
	_check(http.reply[0] is Dictionary, "decoding does not overwrite the source array")
	await _shared_query(http)

	var malformed := wire.duplicate()
	malformed.id = "invalid"
	http.reply = malformed
	response = await entries.get_entry("bad-id")
	_check(not response.ok and response.status == 200 and response.error == "INVALID_RESPONSE"
			and response.data is Dictionary and response.data == malformed, "invalid response retains original JSON")
	http.reply = [wire, malformed]
	response = await entries.list_entries()
	_check(not response.ok and response.error == "INVALID_RESPONSE" and response.data[0] is Dictionary,
			"invalid array element does not partially convert the payload")
	http.reply = null
	response = await entries.get_entry("missing-data")
	_check(not response.ok and response.error == "INVALID_RESPONSE", "non-nullable success body is required")
	for invalid in ["yes", null, 1]:
		malformed = wire.duplicate()
		malformed.active = invalid
		http.reply = malformed
		response = await entries.get_entry("bad-boolean")
		_check(not response.ok and response.error == "INVALID_RESPONSE" and response.data == malformed,
				"boolean fields reject non-boolean values")
	for invalid in [1.5, 9007199254740992.0]:
		malformed = wire.duplicate()
		malformed.id = invalid
		http.reply = malformed
		response = await entries.get_entry("bad-number")
		_check(not response.ok and response.error == "INVALID_RESPONSE" and response.data == malformed,
				"integer fields reject fractional and unsafe JSON numbers")
	malformed = wire.duplicate()
	malformed.erase("active")
	_check(Entry.from_dict(malformed) == null, "required boolean cannot silently default to false")
	malformed = wire.duplicate()
	malformed.tags = ["ok", false]
	_check(Entry.from_dict(malformed) == null, "array elements honor their declared type")

	http.status = 404
	http.reply = {"detail": "missing"}
	response = await entries.get_entry("missing")
	_check(http.parameters.get("query.value") == null and http.sent_headers.get("X-Request-ID") == null, "optional arguments")
	_check(not response.ok and response.status == 404 and response.error == "HTTP_ERROR"
			and response.data == {"detail": "missing"}, "error payload bypasses success decoding")

	http.status = 204
	http.reply = null
	response = await entries.ping()
	_check(http.verb == HTTPClient.METHOD_POST and http.route == "/ping" and http.payload == null, "empty POST")
	_check(response.ok and response.status == 204 and response.data == null, "empty success")

	var items := Items.new(http)
	var submitted := {"id": "42", "kind": "base", "label": "New item"}
	http.status = 200
	http.reply = {"id": "42", "kind": "base", "label": "Saved item"}
	response = await items.create_item(Item.from_dict(submitted))
	_check(http.verb == HTTPClient.METHOD_POST and http.route == "/items" and http.payload == submitted, "model request body")
	_check(response.ok and response.data is Item and response.data.label == "Saved item", "typed response to POST")
	http.route = ""
	response = await items.create_item(null)
	_check(not response.ok and response.error == "INVALID_REQUEST" and http.route.is_empty(),
			"required null object fails before calling the transport")

	if not _failed:
		print("VALIO_GODOT_OK")
	quit(1 if _failed else 0)


func _shared_query(http: RecordingTransport) -> void:
	var reads := Queries.new(http)
	root.add_child(reads)
	reads.include_path = func(_path: String) -> bool: return true
	var api := Entries.new(reads)
	var started: Array[String] = []
	var completed: Array[Transport.OperationDiagnostic] = []
	var joins: Array[int] = []
	api.operation_started.connect(func(name: String) -> void: started.append(name))
	api.operation_diagnosed.connect(func(event: Transport.OperationDiagnostic) -> void: completed.append(event))
	api.operation_phase.connect(func(event: Transport.OperationEvent) -> void:
		if event.phase == Transport.OperationPhase.JOIN:
			joins.append(event.operation_id)
	)
	var previous := http.calls
	_start_read(api)
	var result := await api.list_entries_request(Entries.ListEntriesRequest.new())
	_check(result.ok and http.calls == previous + 1 and started.size() == 2, "one dispatch for two generated calls")
	_check(joins == [result.response.operation_id] and result.response.phase_timings.has(Transport.OperationPhase.JOIN),
			"only the waiter records JOIN")
	await process_frame
	_check(completed.size() == 2 and completed[0].operation_id != completed[1].operation_id,
			"concurrent completions retain their local IDs")
	for sample in completed:
		_check(sample.phase_timings.has(Transport.OperationPhase.JOIN) == joins.has(sample.operation_id),
				"shared payloads have separate timing snapshots")
	await api.list_entries()
	_check(http.calls == previous + 2 and joins.size() == 1, "completed GETs are never reused")
	reads.queue_free()


func _start_read(api: Entries) -> void:
	await api.list_entries()


func _check(condition: bool, label: String) -> void:
	if not condition:
		_failed = true
		push_error("Generated client failed: " + label)
