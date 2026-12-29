extends SceneTree
## Exercises the metrics signal contract without a generated API or network transport.

const Metrics := preload("res://addons/valio/valio_metrics.gd")
const Transport := preload("res://addons/valio/valio_transport.gd")
const Response := Transport.Response

class Client extends RefCounted:
	signal operation_completed(operation: String, status: int, error: String, duration_ms: int, issue_count: int)

var _failures := 0


func _initialize() -> void:
	_test_operation_diagnostic()
	for code: String in ["", "HTTP_ERROR", "INVALID_REQUEST", "INVALID_RESPONSE",
			"NETWORK", "TIMEOUT", "BODY_TOO_LARGE", "CANCELLED"]:
		_check(Response.new(code).metric_error() == code, "standard transport error category")
	for code: String in ["CUSTOM", "private detail", "timeout", "TIMEOUT\nprivate"]:
		_check(Response.new(code).metric_error() == "OTHER", "unrecognized error text stays out of the signal")

	var client := Client.new()
	var metrics := Metrics.new(4)
	client.operation_completed.connect(metrics.record)
	# Send unsafe identifiers before filling the capacity so overflow cannot mask a leak.
	client.operation_completed.emit("/items?token=private", 400, "HTTP_ERROR", 14, 2)
	client.operation_completed.emit("private" + "x".repeat(122), 500, "HTTP_ERROR", 6, 1)
	client.operation_completed.emit("fetch", 200, "", 1, 0)
	client.operation_completed.emit("fetch", 422, "HTTP_ERROR", 3, 0)
	client.operation_completed.emit("fetch", 422, "private provider failure", 5, 3)
	client.operation_completed.emit("save", 200, "", 7, 0)
	client.operation_completed.emit("extra", 200, "", 11, 1)
	client.operation_completed.emit("fetch", 404, "HTTP_ERROR", 4, 2)
	client.operation_completed.emit("fetch", 200, "", 13, 1)
	client.operation_completed.emit("fetch", 422, "private detail", 9, 1)

	var sample := metrics.snapshot()
	_check(sample.total == 10 and sample.series.size() == 4, "bounded operation and status series")
	_check(sample.overflow.count == 4 and sample.overflow.duration_ms == 35
			and sample.overflow.max_duration_ms == 14 and sample.overflow.issue_count == 6,
			"overflow retains only aggregate counts and durations")
	_check(sample.series.has({"operation": "fetch", "status": 200, "error": "", "count": 2,
			"duration_ms": 14, "max_duration_ms": 13, "issue_count": 1}), "existing series still updates at capacity")
	_check(sample.series.has({"operation": "fetch", "status": 422, "error": "OTHER", "count": 2,
			"duration_ms": 14, "max_duration_ms": 9, "issue_count": 4}), "unknown error text shares a safe category")
	var serialized := JSON.stringify(sample)
	_check(not serialized.contains("private") and not serialized.contains("/items")
			and not serialized.contains("extra"), "no routes, custom messages or excess identifiers")
	sample.series[0].count = 0
	sample.series.clear()
	sample.overflow.count = 0
	_check(JSON.stringify(metrics.snapshot()) == serialized, "snapshots own their nested counters")
	metrics.reset()
	var empty := metrics.snapshot()
	_check(empty.total == 0 and empty.series.is_empty() and empty.overflow.count == 0, "reset clears every bucket")
	client.operation_completed.emit("fresh", 0, "TIMEOUT", 12, 0)
	var fresh := metrics.snapshot()
	_check(fresh.total == 1 and fresh.series.size() == 1 and fresh.series[0].error == "TIMEOUT",
			"signal stays connected after reset")
	client.operation_completed.emit("fresh", 700, "TIMEOUT", -1, -3)
	var normalized := metrics.snapshot()
	_check(normalized.series.size() == 1 and normalized.series[0].count == 2
			and normalized.series[0].status == 0 and normalized.series[0].duration_ms == 12
			and normalized.series[0].issue_count == 0, "invalid status and negative samples are normalized")
	var anonymous := Metrics.new(0)
	anonymous.record("fetch", 200, "", 3, 0)
	var bucket := anonymous.snapshot()
	_check(bucket.total == 1 and bucket.series.is_empty() and bucket.overflow.count == 1,
			"zero capacity retains only anonymous counts")
	print("ValIO metrics failures: ", _failures)
	quit(0 if _failures == 0 else 1)


func _test_operation_diagnostic() -> void:
	var reply := Response.new("private provider error", "private path", "private code", "private expected")
	reply.headers = ["X-Private: private"]
	reply.raw = "private".to_utf8_buffer()
	reply.data = {"private": true}
	reply.error_data = reply.data
	reply.status = 429
	reply.duration_ms = 9
	var sample := Transport.OperationDiagnostic.new("Store.fetch-v2", reply)
	_check(sample.operation == "Store.fetch-v2" and not sample.ok and sample.error == "OTHER"
			and sample.issue_code == "OTHER"
			and sample.status == 429 and sample.http_failure == Transport.HttpFailure.RATE_LIMITED,
			"only the static identifier and known categories supply text")
	_check(sample.duration_ms == 9 and sample.response_bytes == 7 and sample.issue_count == 1,
			"measurements do not require copying the body or issues")
	for property: Dictionary in sample.get_property_list():
		if property.usage & PROPERTY_USAGE_SCRIPT_VARIABLE:
			_check(property.name in ["operation", "operation_id", "elapsed_ms", "phase_timings", "attempt",
					"ok", "status", "error", "duration_ms", "issue_count", "response_bytes", "transport_failure",
					"http_failure", "data_failure", "failed_stage", "engine_result", "start_error", "issue_code",
					"client_status", "json_error_line", "body_size_limit", "web_https_to_http"],
					"no request, response, headers, payload or validation object on a diagnostic")
	reply.status = 700
	reply.duration_ms = -1
	reply.engine_result = 700
	reply.client_status = 700
	reply.json_error_line = 700
	reply.validation = null
	reply.raw.clear()
	_check(sample.status == 429 and sample.issue_count == 1 and sample.response_bytes == 7,
			"the diagnostic is detached from the reply")
	for invalid: String in ["/items?token=private", "x".repeat(129), "fetch\nprivate"]:
		sample = Transport.OperationDiagnostic.new(invalid, reply)
		_check(sample.operation.is_empty() and sample.status == 0 and sample.engine_result == -1
				and sample.client_status == -1 and sample.json_error_line == 0
				and sample.duration_ms == 0 and sample.issue_count == 0, "normalize custom transport results")
	reply = Response.new("INVALID_REQUEST", "private path", "REQUIRED")
	sample = Transport.OperationDiagnostic.new("fetch", reply)
	_check(sample.error == "INVALID_REQUEST" and sample.issue_count == 1 and sample.status == 0
			and sample.engine_result == -1 and sample.start_error == OK and sample.attempt == 0
			and sample.data_failure == Transport.DataFailure.REQUEST_SCHEMA, "rejected before dispatch")
	reply = Response.new("NETWORK")
	reply.start_error = ERR_CANT_CONNECT
	reply.transport_failure = Transport.TransportFailure.START_FAILED
	sample = Transport.OperationDiagnostic.new("fetch", reply)
	_check(sample.start_error == ERR_CANT_CONNECT and sample.issue_code == "ERR_CANT_CONNECT"
			and sample.transport_failure == Transport.TransportFailure.START_FAILED,
			"preserve request start failures independently of completion results")
	for code: Error in [ERR_UNCONFIGURED, ERR_BUSY, ERR_INVALID_PARAMETER, ERR_CANT_CONNECT, ERR_CANT_RESOLVE]:
		reply.start_error = code
		var event := Transport.OperationEvent.new(Transport.OperationCall.new("fetch", Signal()),
				Transport.OperationPhase.FAILED, 0, reply)
		_check(event.start_error == code and event.engine_result == -1 and event.issue_code.begins_with("ERR_"),
				"the failure event retains dispatch errors without inventing an engine completion")


func _check(condition: bool, label: String) -> void:
	if not condition:
		_failures += 1
		push_error("Failed metrics check: " + label)
