class_name BuboPerformanceFaceDriver
extends Node
## Apply the sample after the host AnimationPlayer or AnimationTree has evaluated the body.

const MAX_BYTES := 64 * 1024 * 1024
const MAX_KEYS := 1200000
var _tracks: Array[Dictionary] = []
var _actor: Node
var _rate := 0
var _length := 0


func bind_curves(converted: PackedByteArray, converted_sha: String, package_sha: String,
		rig_fingerprint: String, clip: String, actor: Node, routes: Array[Dictionary]) -> Error:
	if not _tracks.is_empty() or not is_instance_valid(actor) or converted.is_empty() or converted.size() > MAX_BYTES:
		return ERR_INVALID_PARAMETER
	var hasher := HashingContext.new()
	if hasher.start(HashingContext.HASH_SHA256) != OK or hasher.update(converted) != OK:
		return ERR_INVALID_DATA
	if hasher.finish().hex_encode() != converted_sha:
		return ERR_INVALID_DATA
	var packet: Variant = JSON.parse_string(converted.get_string_from_utf8())
	if not packet is Dictionary or packet.get("schemaVersion") != "hephaera-performance-native-curves/v1" or \
			package_sha.length() != 64 or packet.get("packageSha256") != package_sha or \
			rig_fingerprint.length() != 64 or packet.get("rigFingerprint") != rig_fingerprint or \
			clip.strip_edges().is_empty() or packet.get("clip") != clip:
		return ERR_INVALID_DATA
	var clock: Variant = packet.get("clock")
	var channels: Variant = packet.get("channels")
	if not clock is Dictionary or not channels is Array or channels.is_empty() or channels.size() > 512 or \
			channels.size() != routes.size() or not _integer_in(clock.get("rate"), 1, 1000000000):
		return ERR_INVALID_DATA
	var rate: int = int(clock.rate)
	var length_text: Variant = clock.get("length")
	if not length_text is String or length_text.length() > 13 or not length_text.is_valid_int():
		return ERR_INVALID_DATA
	var length: int = int(length_text)
	if length < 1 or length > rate * 3600 or str(length) != length_text:
		return ERR_INVALID_DATA
	var next_tracks: Array[Dictionary] = []
	var targets := {}
	var key_count := 0
	var tolerance := maxf(1.0 / rate, 0.000001)
	for i in range(channels.size()):
		var source: Variant = channels[i]
		var route := routes[i]
		if not source is Dictionary or not source.get("id") is String or source.id.is_empty() or \
				source.id != route.get("id") or not _integer_in(source.get("node"), 0, 2147483647) or \
				source.node != route.get("node") or source.get("nodeName") != route.get("source_node_name") or \
				source.get("name") != route.get("source_target_name"):
			return ERR_INVALID_DATA
		var times: Variant = source.get("times")
		if not times is Array or times.size() < 2:
			return ERR_INVALID_DATA
		key_count += times.size()
		if key_count > MAX_KEYS or not _valid_times(times, float(length) / rate, tolerance):
			return ERR_INVALID_DATA
		var entry := {"times": times, "source": source}
		var owner: Node
		var target_index: int
		if source.get("kind") == "shapeKeyWeight":
			var mesh: Variant = route.get("mesh")
			var target_name: Variant = route.get("morph_name")
			if not mesh is MeshInstance3D or not _owned(actor, mesh) or mesh.mesh == null or \
					mesh.mesh != route.get("imported_mesh") or not target_name is StringName or target_name.is_empty() or \
					not _integer_in(source.get("primitive"), 0, 2147483647) or source.primitive != route.get("primitive") or \
					not _integer_in(source.get("targetIndex"), 0, 2147483647) or source.targetIndex != route.get("source_target_index") or \
					not _number(source.get("neutral")) or not _numeric_array(source.get("weights"), times.size()):
				return ERR_INVALID_DATA
			owner = mesh
			target_index = mesh.find_blend_shape_by_name(target_name)
			if target_index < 0:
				return ERR_INVALID_DATA
			entry.merge({"mesh": mesh.mesh, "neutral": source.neutral, "weights": source.weights})
		else:
			var skeleton: Variant = route.get("skeleton")
			var target_name: Variant = route.get("bone_name")
			var local_rest: Variant = route.get("imported_bone_rest")
			var axis_basis: Variant = route.get("axial_basis")
			if source.get("kind") != "boneRotation" or not skeleton is Skeleton3D or \
					not _owned(actor, skeleton) or not target_name is StringName or target_name.is_empty() or \
					not _unit(local_rest) or not _unit(axis_basis) or not _numeric_array(source.get("neutralQuaternion"), 4) or \
					not _numeric_array(source.get("rotations"), 4 * times.size()):
				return ERR_INVALID_DATA
			owner = skeleton
			target_index = skeleton.find_bone(target_name)
			if target_index < 0 or absf(skeleton.get_bone_pose_rotation(target_index).dot(local_rest)) < 0.99999:
				return ERR_INVALID_DATA
			var source_rest := _read_quaternion(source.neutralQuaternion, 0)
			if not _unit(source_rest):
				return ERR_INVALID_DATA
			var rotations: Array[Quaternion] = []
			for sample in range(times.size()):
				var rotation := _read_quaternion(source.rotations, sample * 4)
				if not _unit(rotation):
					return ERR_INVALID_DATA
				var delta := source_rest.normalized().inverse() * rotation.normalized()
				rotations.append((local_rest * axis_basis * delta * axis_basis.inverse()).normalized())
			entry.merge({"neutral": local_rest, "rotations": rotations, "bone_name": target_name})
		var slot := "%d/%d" % [owner.get_instance_id(), target_index]
		if targets.has(slot):
			var existing: Dictionary = targets[slot]
			if not entry.has("mesh") or not existing.has("mesh") or existing.source.node != source.node or \
					existing.source.id != source.id or existing.source.targetIndex != source.targetIndex or \
					existing.times != times or existing.weights != entry.weights or existing.neutral != entry.neutral:
				return ERR_INVALID_DATA
			continue
		entry.merge({"owner": owner, "index": target_index})
		targets[slot] = entry
		next_tracks.append(entry)
	_tracks = next_tracks
	_actor = actor
	_rate = rate
	_length = length
	return OK


func apply_at_sample(sample: int) -> Error:
	if _tracks.is_empty() or sample < 0 or sample > _length or not is_instance_valid(_actor):
		return ERR_INVALID_PARAMETER
	for entry in _tracks:
		if not _owned(_actor, entry.owner) or not _same_imported_target(entry):
			return ERR_INVALID_DATA
	for entry in _tracks:
		var times: Array = entry.times
		var time: float = clampf(float(sample) / _rate, times.front(), times.back())
		var right: int = mini(times.bsearch(time), times.size() - 1)
		var left: int = right if time == times[right] else right - 1
		var fraction: float = 0.0 if left == right else (time - times[left]) / (times[right] - times[left])
		if entry.has("mesh"):
			entry.owner.set_blend_shape_value(entry.index, lerpf(entry.weights[left], entry.weights[right], fraction))
		else:
			entry.owner.set_bone_pose_rotation(entry.index, entry.rotations[left].slerp(entry.rotations[right], fraction))
	return OK


func reset_face() -> void:
	for entry in _tracks:
		if not _owned(_actor, entry.owner) or not _same_imported_target(entry):
			continue
		if entry.has("mesh"):
			entry.owner.set_blend_shape_value(entry.index, entry.neutral)
		else:
			entry.owner.set_bone_pose_rotation(entry.index, entry.neutral)


func unbind() -> void:
	reset_face()
	_tracks.clear()
	_actor = null


func _exit_tree() -> void:
	unbind()


static func _owned(actor: Node, owner: Node) -> bool:
	return is_instance_valid(actor) and is_instance_valid(owner) and (owner == actor or actor.is_ancestor_of(owner))


static func _same_imported_target(entry: Dictionary) -> bool:
	if entry.has("mesh"):
		return entry.owner.mesh == entry.mesh
	return entry.owner.find_bone(entry.bone_name) == entry.index


static func _number(value: Variant) -> bool:
	return (value is int or value is float) and is_finite(float(value))


static func _integer_in(value: Variant, lo: int, hi: int) -> bool:
	return _number(value) and lo <= value and value <= hi and value == int(value)


static func _numeric_array(values: Variant, width: int) -> bool:
	if not values is Array or values.size() != width:
		return false
	for value in values:
		if not _number(value):
			return false
	return true


static func _valid_times(times: Array, duration: float, tolerance: float) -> bool:
	var last := -1.0
	for time in times:
		if not _number(time) or time < 0 or time <= last:
			return false
		last = time
	return times.front() <= tolerance and absf(last - duration) <= tolerance


static func _unit(value: Variant) -> bool:
	return value is Quaternion and absf(value.length_squared() - 1) < 0.002


static func _read_quaternion(values: Array, offset: int) -> Quaternion:
	return Quaternion(values[offset], values[offset + 1], values[offset + 2], values[offset + 3])
