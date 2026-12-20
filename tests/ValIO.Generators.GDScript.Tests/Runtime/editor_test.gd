@tool
extends EditorPlugin
## Exercises generated classes in the editor process before the game starts.

const Cart = preload("res://values/models/cart.gd")
const Order = preload("res://values/models/order.gd")


func _enter_tree() -> void:
	assert(Engine.is_editor_hint())
	assert((Cart as Script).is_tool())
	var cart := Cart.new()
	assert(cart.featured.amount == 2)
	cart.featured.amount = 0
	var encoded := cart.serialize()
	assert(encoded.ok and encoded.has_payload and encoded.payload.featured.amount == 0)
	var bad := Order.parse({})
	assert(not bad.ok and bad.value == null)
	assert(bad.issues[0].path.begins_with("$."))
	print("VALIO_EDITOR_OK")
