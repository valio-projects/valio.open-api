extends RefCounted
## Client configuration and ordered middleware registrations for future requests.

var base_url := ""
var headers: Dictionary = {}
var timeout := 12.0
var body_size_limit := 4194304
var bearer_token_provider := Callable()
var before: Array[Callable] = []
var after: Array[Callable] = []
var errors: Array[Callable] = []
var statuses: Dictionary[int, Array] = {}


## Records an observer for an exact HTTP status, preserving registration order.
func on_status(status: int, handler: Callable) -> void:
	statuses.get_or_add(status, []).append(handler)


## Removes all middleware and observers from future requests.
func clear_handlers() -> void:
	before.clear()
	after.clear()
	errors.clear()
	statuses.clear()
