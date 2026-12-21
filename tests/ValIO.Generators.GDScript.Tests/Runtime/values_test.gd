extends SceneTree
## Verifies field presence, defaults and JSON conversions in the generated model scripts.

const OrderModel = preload("res://values/models/order.gd")
const Revision = preload("res://values/models/revision.gd")
const Cart = preload("res://values/models/cart.gd")
const LineItem = preload("res://values/models/line_item.gd")


func _initialize() -> void:
	var cart: Cart = Cart.from_dict({})
	assert(cart.featured is LineItem and cart.featured.amount == 2)
	assert(cart.groups[0].is_typed() and cart.groups[0][0] is LineItem and cart.groups[0][0].amount == 3)
	assert(cart.lookup.is_typed() and cart.lookup.main is LineItem and cart.lookup.main.amount == 4)
	assert(cart.samples.is_typed() and cart.samples[0] is LineItem and cart.samples[0].amount == 5)
	assert(cart.to_dict().is_empty(), "reading defaults must not mark fields as supplied")
	cart.featured.amount = 0
	cart.groups[0][0].amount = 1
	cart.lookup.main.sku = "modified"
	cart.samples.append(cart.featured)
	var changed := cart.to_dict()
	assert(changed.featured.amount == 0 and changed.groups[0][0].amount == 1)
	assert(changed.lookup.main.sku == "modified" and changed.samples[1].amount == 0)
	assert(Cart.from_dict(changed).to_dict() == changed)
	var pristine := Cart.new()
	assert(pristine.to_dict().is_empty(), "instances must not share mutable defaults")
	pristine.featured = LineItem.from_dict({"sku": "A", "amount": 2})
	assert(pristine.to_dict() == {"featured": {"sku": "A", "amount": 2}})

	var wire := {"code": "00123", "active": false, "quantity": "0", "total": "1.25", "note": null,
			"revision": "1234567890123456789", "extra": "0042"}
	var order: OrderModel = OrderModel.from_dict(wire)
	assert(order != null)
	assert(order.code == "00123" and order.extra == "0042")
	assert(order.active == false and order.quantity == 0 and order.total == 1.25)
	assert(order.revision == 1234567890123456789 and order.note == null)
	var note: String = order.get_note_or("absent")
	assert(note == "absent" and order.note == null)
	assert(order.get_discount_or(9) == 3)
	var empty := OrderModel.new()
	assert(not empty.to_dict().has("note") and not empty.to_dict().has("quantity"))
	assert(empty.to_dict().active == true, "the schema supplies the required boolean default")
	empty.note = null
	empty.active = false
	empty.discount = 0
	assert(empty.to_dict().has("note") and empty.to_dict().active == false and empty.get_discount_or(9) == 0)
	assert(order.status == "pending" and order.discount == 3 and order.attempts == 7 and order.visible)
	assert(order.tags == ["new"] and order.tags.is_typed())
	var expected := wire.duplicate()
	expected.quantity = 0
	expected.total = 1.25
	expected.revision = 1234567890123456789
	assert(order.to_dict() == expected, "defaults must not introduce absent JSON keys")
	order.attempts = 0
	order.visible = false
	order.discount = null
	assert(order.get_discount_or(9) == 9)
	order.tags.append("paid")
	expected.merge({"attempts": 0, "visible": false, "discount": null, "tags": ["new", "paid"]})
	assert(order.to_dict() == expected, "false, zero and explicit null are independent from omission")
	assert(OrderModel.from_dict(expected).to_dict() == expected)
	assert(OrderModel.new().tags == ["new"], "default collections must be unique to each instance")

	var complete := wire.duplicate()
	complete.counts = {"a": "2", "b": 3.0}
	complete.quantity = 10
	complete.cursor = "9007199254740992"
	complete.status = "paid"
	var decoded: OrderModel = OrderModel.from_dict(complete)
	assert(decoded != null and decoded.counts == {"a": 2, "b": 3})
	assert(decoded.counts.is_typed() and decoded.to_dict().counts.a is int)
	assert(decoded.cursor == 9007199254740992)
	assert(Revision.from_dict("9223372036854775807").to_dict() == 9223372036854775807)
	assert(Revision.from_dict("-1") == null)
	assert(Revision.from_dict("9223372036854775808") == null)

	for key in ["active", "note", "quantity", "revision"]:
		var missing := wire.duplicate()
		missing.erase(key)
		assert(OrderModel.from_dict(missing) == null, "even a default or nullable field can be required")
	for invalid in [
		{"active": "false"}, {"active": null}, {"quantity": -1}, {"quantity": 11},
		{"quantity": "1.5"}, {"quantity": "4x"}, {"quantity": true}, {"quantity": 2.5},
		{"attempts": "2147483648"}, {"attempts": null}, {"discount": -1},
		{"code": "x"}, {"code": "too long"}, {"code": 123}, {"note": ""},
		{"status": "other"}, {"total": "-1"}, {"total": "100"}, {"total": "inf"},
		{"revision": 9007199254740992.0}, {"cursor": "9007199254740993"}, {"counts": {"a": "x"}}
	]:
		var broken := wire.duplicate()
		broken.merge(invalid, true)
		assert(OrderModel.from_dict(broken) == null, "invalid field accepted: %s" % [invalid])

	_check_diagnostics(wire)
	print("VALIO_VALUES_OK")
	quit(0)


func _check_diagnostics(wire: Dictionary) -> void:
	var parsed := OrderModel.parse(wire)
	assert(parsed.ok and parsed.value is OrderModel)
	var typed := parsed.value as OrderModel
	assert(typed.serialize().has_payload)
	typed.quantity = 11
	var rejected := typed.serialize("input")
	assert(not rejected.ok and not rejected.has_payload)
	assert(rejected.issues[0].path == "input.quantity")
	var missing := OrderModel.parse({})
	assert(not missing.ok and missing.value == null and missing.issues.size() >= 4)
	assert(OrderModel.parse(null).issues[0].path == "$")
	assert(not Revision.parse("3.4").ok)
	var bad := Cart.parse({"groups": [[{"amount": false, "sku": 2}]]}, "cart")
	assert(not bad.ok and bad.issues.size() == 2)
	assert(bad.issues[0].path.begins_with("cart.groups[0][0]."))
	var lookup := Cart.parse({"lookup": {"x.y": {"sku": "A", "amount": true}}})
	assert(lookup.issues[0].path == '$.lookup["x.y"].amount')
	var invalid := wire.duplicate()
	invalid.extra = {"items": [INF]}
	var wrong := OrderModel.parse(invalid)
	assert(not wrong.ok and wrong.issues[0].path == "$.extra.items[0]")
	typed.quantity = 1
	typed.extra = {1: "not a JSON key"}
	assert(not typed.serialize().ok)
	var recursive := []
	recursive.append(recursive)
	invalid.extra = recursive
	var nested := OrderModel.parse(invalid)
	recursive.clear()
	assert(not nested.ok and nested.issues[0].code == "MAX_DEPTH")
