extends SceneTree
## Exercises the metrics signal contract without a generated API or network transport.

const Metrics := preload("res://addons/valio/valio_metrics.gd")
const Response := preload("res://addons/valio/valio_transport.gd").Response

class Client extends RefCounted:
	signal operation_completed(operation: String, status: int, error: String, duration_ms: int, issue_count: int)

var _failures := 0


func _initialize() -> void:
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


func _check(condition: bool, label: String) -> void:
	if not condition:
		_failures += 1
		push_error("Failed metrics check: " + label)
