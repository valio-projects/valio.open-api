extends RefCounted
## Opt-in, in-memory counters for the generated client's operation_completed signal.

const Response := preload("valio_types.gd").Response

static var _operation_id := RegEx.create_from_string(r"^[A-Za-z_][A-Za-z0-9_.-]*\z")

var _max_series: int
var _series: Dictionary[String, Dictionary] = {}
var _overflow := _counters()
var _total := 0


func _init(max_series := 256) -> void:
	_max_series = clampi(max_series, 0, 4096)


## Records one completion using a static operation ID. Never supply request values as IDs.
func record(operation: String, status: int, error: String, duration_ms: int, issue_count: int) -> void:
	var counters := _overflow
	if operation.length() <= 128 and _operation_id.search(operation) != null:
		var http_status := status if status >= 100 and status <= 599 else 0
		var category := Response.metric_error_code(error)
		var key := "%s|%d|%s" % [operation, http_status, category]
		if _series.has(key):
			counters = _series[key]
		elif _series.size() < _max_series:
			counters = _counters()
			counters.operation = operation
			counters.status = http_status
			counters.error = category
			_series[key] = counters
	_total += 1
	counters.count += 1
	counters.duration_ms += maxi(0, duration_ms)
	counters.max_duration_ms = maxi(counters.max_duration_ms, duration_ms)
	counters.issue_count += maxi(0, issue_count)


## Returns detached counters in first-seen order and a single unlabeled overflow bucket.
func snapshot() -> Dictionary:
	return {"total": _total, "series": _series.values().duplicate(true), "overflow": _overflow.duplicate()}


## Discards counters and frees all series slots without disconnecting the signal.
func reset() -> void:
	_total = 0
	_series.clear()
	_overflow = _counters()


static func _counters() -> Dictionary:
	return {"count": 0, "duration_ms": 0, "max_duration_ms": 0, "issue_count": 0}
