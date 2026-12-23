class_name BuboGodotPerformanceQualification extends SceneTree

const FaceDriver = preload("res://performance_face_driver.gd")
const RATE := 24000
const TRIM := 1200
const LENGTH := 48000
const SEEK_TOLERANCE := 480
const IDLE := &"ForgeIdle"
const JAW_REST := Quaternion(0.899394690990448, 0, 0, 0.43713751435279846)
const FACE_PATH := NodePath("SmithRig/Skeleton3D/SmithFace")
const SKELETON_PATH := NodePath("SmithRig/Skeleton3D")
const TARGETS := [&"BlinkLeft", &"BlinkRight"]

var _curves: PackedByteArray
var _fixture: Dictionary
var _scene: PackedScene
var _tone: AudioStreamWAV
var _latency := 0.0
var _failed := false


func _initialize() -> void:
	call_deferred("_qualify")


func _expect(condition: bool, detail: String) -> bool:
	if condition:
		return true
	# GDScript assertions are disabled in release exports.
	if not _failed:
		_failed = true
		push_error(detail)
		quit(1)
	return false


func _qualify() -> void:
	var fixture: Variant = JSON.parse_string(FileAccess.get_file_as_string("res://fixture-inputs.json"))
	if not _expect(fixture is Dictionary and fixture.has_all(["engine_sha256", "expected_architecture",
		"glb_sha256", "package_sha256", "bindings_sha256", "audio_sha256", "curves_sha256", "rig_fingerprint"]),
		"The Godot fixture input inventory is missing or unreadable."):
		return
	_fixture = fixture
	var args := OS.get_cmdline_user_args()
	var capture_index := args.find("--capture")
	if capture_index >= 0 and not _expect(capture_index + 1 < args.size() and not args[capture_index + 1].is_empty(),
		"The capture option needs a frame output directory."):
		return
	var runtime_path := OS.get_executable_path()
	var runtime_digest := FileAccess.get_sha256(runtime_path)
	var runtime_arch := Engine.get_architecture_name()
	if not _expect(not runtime_digest.is_empty() and runtime_digest == _fixture.engine_sha256
		and (str(_fixture.expected_architecture).is_empty() or runtime_arch == _fixture.expected_architecture),
		"The actual Godot runtime binary or architecture changed."):
		return
	_curves = FileAccess.get_file_as_bytes("res://curves.json")
	if not _expect(not _curves.is_empty(), "The admitted facial curves are missing."):
		return
	var glb_source := "res://performance.glb" if FileAccess.file_exists("res://performance.glb") else "res://fixture-glb.bin"
	for entry in [[glb_source, "glb_sha256"], ["res://package.json", "package_sha256"],
			["res://bindings.json", "bindings_sha256"]]:
		var actual := FileAccess.get_sha256(entry[0])
		if not _expect(not actual.is_empty() and actual == _fixture[entry[1]],
			"The staged %s differs from the admitted bytes." % entry[0]):
			return
	var expected_audio := str(_fixture.audio_sha256)
	if "--negative-audio-identity" in args:
		expected_audio = ("1" if expected_audio.begins_with("0") else "0") + expected_audio.substr(1)
	var actual_audio := FileAccess.get_sha256("res://diagnostic-wav.bin")
	if not _expect(not actual_audio.is_empty() and actual_audio == expected_audio,
		"The diagnostic WAV differs from the admitted bytes."):
		return
	_scene = load("res://performance.glb") as PackedScene
	if not _expect(_scene != null, "The actual Godot GLB import did not load."):
		return
	_tone = AudioStreamWAV.load_from_buffer(FileAccess.get_file_as_bytes("res://diagnostic-wav.bin"))
	if not _expect(_tone != null and _tone.mix_rate == RATE and not _tone.stereo
		and roundi(_tone.get_length() * RATE) == 50500, "The approved 24 kHz diagnostic WAV did not decode as mono."):
		return
	_latency = AudioServer.get_output_latency()
	if "--require-hardware-audio" in args and not _expect(AudioServer.get_driver_name() != "Dummy",
		"The actual workstation audio device is required."):
		return

	_prepare_camera()
	var first := _actor(-0.72)
	if _failed:
		return
	var other := _actor(0.72)
	if _failed or not _expect(first.face != other.face and first.skeleton != other.skeleton,
		"The imported actor nodes must be independent."):
		return
	var surfaces := _inspect_surfaces(first.face)
	if _failed:
		return
	_pose(first, 0)
	_pose(other, 0)
	var hand_start := _equipment(first)
	var peak := _apply(first, 24000)
	var other_active := _apply(other, 12480)
	var hand_during_face := _equipment(first)
	if _failed or not _expect(_same_equipment(hand_start, hand_during_face),
		"Isolated facial motion changed the body or equipment."):
		return
	await _capture("two-actors.png")
	if _failed:
		return

	var body: AnimationPlayer = first.body
	body.play(IDLE)
	body.advance(0.0)
	await process_frame
	var body_start := _equipment(first)
	body.seek(body.get_animation(IDLE).length * 0.5, true)
	await process_frame
	var body_mid := _equipment(first)
	if not _expect(not body_start.hand.is_equal_approx(body_mid.hand)
		and not body_start.hammer.is_equal_approx(body_mid.hammer), "ForgeIdle must actually move the hand and attached hammer."):
		return
	if not _expect(body_start.attachment.is_equal_approx(body_mid.attachment), "The body clipped the hammer out of its attachment."):
		return
	var jaw_from_body := _joint(first)
	if not _expect(absf(jaw_from_body.dot(_expected_jaw(24000))) < 0.99999,
		"The shared body jaw track must exercise pose ownership."):
		return
	_apply(first, 24000)
	if _failed or not _expect(_same_equipment(body_mid, _equipment(first)),
		"Reapplying the face after body evaluation changed body ownership."):
		return
	_pose(other, 12480)
	if _failed:
		return

	var player: AudioStreamPlayer = first.audio
	player.play(float(TRIM) / RATE)
	var initial: Array[Dictionary] = await _observe_audio(first, 0, 5)
	if _failed:
		return
	var before_pause := _raw_audio_sample(player)
	player.stream_paused = true
	await create_timer(0.12).timeout
	var at_pause := _raw_audio_sample(player)
	if not _expect(player.stream_paused and player.has_stream_playback() and before_pause >= TRIM
		and at_pause >= before_pause and at_pause - before_pause <= 2400, "Pausing lost the decoded source position."):
		return
	var held_sample := at_pause - TRIM
	var paused := _apply(first, held_sample)
	if _failed:
		return
	await _capture("paused.png")
	if _failed:
		return
	await create_timer(0.12).timeout
	if not _expect(_raw_audio_sample(player) == at_pause and player.stream_paused, "Paused audio advanced."):
		return
	if not _expect(paused == _pose(first, held_sample), "A held pose changed while its audio was paused."):
		return
	await _capture("held.png")
	if _failed:
		return
	var rendered_hold := {}
	if capture_index >= 0:
		rendered_hold = _compare_held_frames()
		if _failed:
			return

	# A paused seek holds the requested pose and queues a fresh exact WAV offset for resume.
	player.stop()
	var paused_seek := 8000
	var seek_pose := _apply(first, paused_seek)
	if _failed or not _expect(not player.has_stream_playback(), "Paused seek started audio prematurely."):
		return
	await process_frame
	_pose(first, paused_seek)
	if _failed:
		return
	player.stream_paused = false
	var resume_offset := await _seek_start(player, paused_seek, false)
	if resume_offset.is_empty():
		return
	var resumed: Array[Dictionary] = await _observe_audio(first, paused_seek, 3)
	if _failed:
		return

	var seek := 24000
	var playing_offset := await _seek_start(player, seek, true)
	if playing_offset.is_empty():
		return
	var sought: Array[Dictionary] = await _observe_audio(first, seek, 3)
	if _failed:
		return
	var before_interrupt: Dictionary = sought.back()
	if not _expect(before_interrupt.pose.weights[0] > 0.70 and absf(before_interrupt.pose.jaw_x) > 0.25,
		"Interruption must start with actually animated lids and jaw."):
		return
	player.stop()
	first.driver.reset_face()
	var neutral := _pose(first, 0)
	if _failed or not _expect(not player.has_stream_playback() and _raw_audio_sample(player) == 0,
		"Interruption left the old stream playing."):
		return
	if not _expect(other_active == _pose(other, 12480), "Interrupting the first actor changed the other actor."):
		return

	# Remove a live generation and bind a fresh instance of the same imported scene.
	player.play(float(TRIM) / RATE)
	await _observe_audio(first, 0, 2)
	if _failed:
		return
	var prior: Node3D = first.actor
	root.remove_child(prior)
	var removed: Error = first.driver.apply_at_sample(24000)
	if not _expect(removed == ERR_INVALID_PARAMETER, "A removed actor retained an active driver binding."):
		return
	if not _expect(not player.has_stream_playback(), "Removing the actor retained its playback stream."):
		return
	_pose(first, 0)
	prior.free()
	if _failed or not _expect(not is_instance_valid(prior), "The first actor was not retired."):
		return
	var replacement := _actor(-0.72)
	if _failed:
		return
	_pose(replacement, 0)
	var recreated := _apply(replacement, 24000)
	if _failed or not _expect(peak == recreated and other_active == _pose(other, 12480),
		"Reinstantiation changed the verified pose or the other actor."):
		return
	var report := {
		"engine": Engine.get_version_info(), "display": DisplayServer.get_name(),
		"runtime_executable": runtime_path, "runtime_sha256": runtime_digest, "runtime_architecture": runtime_arch,
		"export_template": OS.has_feature("template"), "debug_build": OS.is_debug_build(),
		"video_adapter": RenderingServer.get_video_adapter_name(), "audio_driver": AudioServer.get_driver_name(),
		"audio_device": AudioServer.output_device, "output_latency_seconds": _latency,
		"package_sha256": _fixture.package_sha256, "curves_sha256": _fixture.curves_sha256,
		"audio_sha256": _fixture.audio_sha256, "rate": RATE, "trim_sample": TRIM, "playable_samples": LENGTH,
		"surfaces": surfaces, "first_peak": peak, "other_active": other_active,
		"hammer_parent": "HandR", "hand_before": _v(body_start.hand.origin),
		"hand_after_body": _v(body_mid.hand.origin), "hammer_before": _v(body_start.hammer.origin),
		"hammer_after_face": _v(hand_during_face.hammer.origin), "hammer_after_body": _v(body_mid.hammer.origin),
		"raw_body_jaw": _q(jaw_from_body), "initial": initial, "pause": {
			"raw_before": before_pause, "raw_held": at_pause, "sample": held_sample, "pose": paused, "rendered": rendered_hold,
		}, "paused_seek": {"sample": paused_seek, "pose": seek_pose}, "resume_offset": resume_offset, "resumed": resumed,
		"playing_offset": playing_offset, "playing_seek": sought,
		"interrupt": {"before": before_interrupt, "after": neutral}, "reinstantiated": recreated,
	}
	print("BUBO_GODOT_PERFORMANCE " + JSON.stringify(report))
	quit()


func _actor(offset: float) -> Dictionary:
	var actor := _scene.instantiate() as Node3D
	if not _expect(actor != null, "The imported Godot actor has no Node3D root."):
		return {}
	root.add_child(actor)
	actor.position.x = offset
	var face := actor.get_node_or_null(FACE_PATH) as MeshInstance3D
	var skel := actor.get_node_or_null(SKELETON_PATH) as Skeleton3D
	var body := actor.get_node_or_null("AnimationPlayer") as AnimationPlayer
	if not _expect(face != null and face.mesh != null and skel != null and body != null,
		"The imported Godot actor is missing its facial mesh, skeleton or animation player."):
		return {}
	var attachment := skel.get_node_or_null("HandR") as BoneAttachment3D
	if not _expect(attachment != null, "The imported Godot skeleton is missing its HandR attachment."):
		return {}
	var hammer := attachment.get_node_or_null("Hammer") as MeshInstance3D
	var hand := skel.find_bone(&"HandR")
	var jaw := skel.find_bone(&"Jaw")
	var body_root := skel.find_bone(&"Root")
	if not _expect(hand >= 0 and jaw >= 0 and body_root >= 0 and hammer != null
		and attachment.bone_name == &"HandR" and hammer.get_parent() == attachment,
		"The imported Godot actor lost a required bone or its HandR hammer binding."):
		return {}
	if not _expect(absf(skel.get_bone_pose_rotation(jaw).dot(JAW_REST)) > 0.99999,
		"The imported jaw rest pose differs from the calibrated local rest pose."):
		return {}
	if not _expect(body.has_animation(IDLE) and body.has_animation(&"PerformanceFace"),
		"The imported actor needs both ForgeIdle and PerformanceFace clips."):
		return {}
	body.callback_mode_process = AnimationMixer.ANIMATION_CALLBACK_MODE_PROCESS_MANUAL
	var driver := FaceDriver.new()
	actor.add_child(driver)
	var routes: Array[Dictionary] = []
	for index in TARGETS.size():
		for primitive in 2:
			routes.append({"id": ["blink.left", "blink.right"][index], "node": 10, "source_node_name": "SmithFace",
				"source_target_name": String(TARGETS[index]), "primitive": primitive, "source_target_index": index,
				"mesh": face, "imported_mesh": face.mesh, "morph_name": TARGETS[index]})
	routes.append({"id": "jaw.open", "node": 2, "source_node_name": "Jaw", "source_target_name": "Jaw",
		"skeleton": skel, "bone_name": &"Jaw", "imported_bone_rest": skel.get_bone_pose_rotation(jaw),
		"axial_basis": Quaternion.IDENTITY})
	var damaged := _curves.duplicate()
	damaged[0] = damaged[0] ^ 1
	var bad := driver.bind_curves(damaged, _fixture.curves_sha256, _fixture.package_sha256,
		_fixture.rig_fingerprint, "PerformanceFace", actor, routes)
	if not _expect(bad == ERR_INVALID_DATA, "The real Godot face driver accepted changed facial curve bytes."):
		return {}
	var bound := driver.bind_curves(_curves, _fixture.curves_sha256, _fixture.package_sha256,
		_fixture.rig_fingerprint, "PerformanceFace", actor, routes)
	if not _expect(bound == OK, "The real driver rejected the exact merged Godot routes."):
		return {}
	driver.reset_face()
	var audio := AudioStreamPlayer.new()
	audio.stream = _tone
	audio.volume_db = -32
	actor.add_child(audio)
	actor.tree_exiting.connect(audio.stop)
	return {"actor": actor, "face": face, "skeleton": skel, "hammer": hammer, "body": body,
		"driver": driver, "jaw": jaw, "hand": hand, "body_root": body_root, "audio": audio}


func _inspect_surfaces(face: MeshInstance3D) -> Array:
	if not _expect(face.mesh.get_surface_count() == 2, "The glTF two-primitive face must import as two Godot surfaces."):
		return []
	if not _expect(face.find_blend_shape_by_name(TARGETS[0]) == 0 and face.find_blend_shape_by_name(TARGETS[1]) == 1,
		"The imported left and right blink targets changed their expected names or order."):
		return []
	var result: Array = []
	for surface in 2:
		var base: PackedVector3Array = face.mesh.surface_get_arrays(surface)[Mesh.ARRAY_VERTEX]
		var shapes: Array = face.mesh.surface_get_blend_shape_arrays(surface)
		if not _expect(not base.is_empty() and shapes.size() == face.get_blend_shape_count(),
			"Godot surface %d is missing its vertices or facial blend shapes." % surface):
			return []
		var measured: Array[float] = []
		for target in TARGETS.size():
			var vertices: PackedVector3Array = shapes[target][Mesh.ARRAY_VERTEX]
			if not _expect(vertices.size() == base.size(),
				"Godot surface %d blink target %d changed its vertex count." % [surface, target]):
				return []
			var largest := 0.0
			for i in base.size():
				largest = maxf(largest, vertices[i].distance_to(base[i]))
			measured.append(largest)
		if not _expect(absf(measured[0] - (0.0 if surface == 0 else 0.065)) < 0.0001
			and absf(measured[1] - 0.04) < 0.0001, "Godot dropped or swapped asymmetric surface deformation."):
			return []
		result.append({"surface": surface, "vertices": base.size(), "max_blink_displacement": measured})
	return result


func _apply(actor: Dictionary, tick: int) -> Dictionary:
	var applied: Error = actor.driver.apply_at_sample(tick)
	if not _expect(applied == OK, "The Godot face driver failed to apply playable sample %d." % tick):
		return {}
	actor.skeleton.force_update_all_bone_transforms()
	return _pose(actor, tick)


func _pose(actor: Dictionary, tick: int) -> Dictionary:
	var amount := 1.0 - absf(tick - 24000) / 24000.0
	var actual := _joint(actor)
	var relative := (JAW_REST.inverse() * actual).normalized()
	if relative.w < 0:
		relative = -relative
	var signed := 2.0 * atan2(relative.x, relative.w)
	var weights: Array[float] = [actor.face.get_blend_shape_value(0), actor.face.get_blend_shape_value(1)]
	if not _expect(absf(weights[0] - (0.075 + 0.75 * amount)) < 0.0002
		and absf(weights[1] - 0.16 * amount) < 0.0002, "Applied left and right morph weights disagree with the authored tick."):
		return {}
	if not _expect(absf(actual.dot(_expected_jaw(tick))) > 0.99999 and absf(signed - 0.3 * amount) < 0.0002,
		"The actual jaw rotation disagrees with the signed calibrated local X motion."):
		return {}
	return {"weights": weights, "jaw": _q(actual), "jaw_x": signed}


func _seek_start(player: AudioStreamPlayer, sample: int, active: bool) -> Dictionary:
	var operation := "Playing seek" if active else "Resume"
	var raw_before := _raw_audio_sample(player)
	var wanted := TRIM + sample
	var scheduled := wanted
	var flags := OS.get_cmdline_user_args()
	if active and "--negative-playing-trim" in flags:
		scheduled -= TRIM
	if not active and "--negative-resume-trim" in flags:
		scheduled += TRIM
	var issued := Time.get_ticks_usec()
	if active:
		player.seek(float(scheduled) / RATE)
	else:
		player.play(float(scheduled) / RATE)
	while Time.get_ticks_usec() - issued < 200000:
		await process_frame
		var elapsed := Time.get_ticks_usec() - issued
		var elapsed_samples := roundi(float(elapsed) * RATE / 1000000)
		var raw := _raw_audio_sample(player)
		# Distinguish the forward seek from ordinary progress without requiring a sample near the target.
		if raw <= 0 or (active and raw <= raw_before + elapsed_samples + TRIM):
			continue
		var mix := AudioServer.get_time_since_last_mix()
		var origin := raw + roundi((mix - _latency) * RATE) - elapsed_samples
		var error := origin - wanted
		if not _expect(absi(error) <= SEEK_TOLERANCE,
			"%s started at the wrong decoded offset (%d samples)." % [operation, error]):
			return {}
		return {"expected": wanted, "raw": raw, "raw_before": raw_before, "mix_seconds": mix,
			"elapsed_us": elapsed, "measured_origin": origin, "offset_error_samples": error}
	_expect(false, operation + " never produced a fresh decoded offset.")
	return {}


func _observe_audio(actor: Dictionary, from_sample: int, count: int) -> Array[Dictionary]:
	var rows: Array[Dictionary] = []
	var previous := from_sample
	var previous_raw := TRIM + from_sample - 1
	var started := Time.get_ticks_msec()
	var deadline := started + 1900
	while rows.size() < count and Time.get_ticks_msec() < deadline:
		await process_frame
		var player: AudioStreamPlayer = actor.audio
		if not player.playing or player.stream_paused:
			continue
		var raw := _raw_audio_sample(player)
		var mix := AudioServer.get_time_since_last_mix()
		var tick := clampi(raw + roundi((mix - _latency) * RATE) - TRIM, 0, LENGTH)
		if raw <= previous_raw or tick <= previous:
			continue
		var elapsed := Time.get_ticks_msec() - started
		var pose := _apply(actor, tick)
		if _failed:
			return []
		rows.append({"raw": raw, "mix_seconds": mix, "tick": tick, "elapsed_ms": elapsed,
			"pose": pose})
		previous = tick
		previous_raw = raw
	if not _expect(rows.size() == count, "The actual AudioStreamPlayer did not supply distinct advancing face samples."):
		return []
	return rows


func _raw_audio_sample(player: AudioStreamPlayer) -> int:
	return roundi(player.get_playback_position() * RATE)


func _expected_jaw(tick: int) -> Quaternion:
	var amount := 1.0 - absf(tick - 24000) / 24000.0
	return (JAW_REST * Quaternion(Vector3.RIGHT, 0.3 * amount)).normalized()


func _joint(actor: Dictionary) -> Quaternion:
	return actor.skeleton.get_bone_pose_rotation(actor.jaw)


func _equipment(actor: Dictionary) -> Dictionary:
	return {"root": actor.skeleton.get_bone_global_pose(actor.body_root), "body": actor.actor.global_transform,
		"hand": actor.skeleton.get_bone_global_pose(actor.hand), "hammer": actor.hammer.global_transform,
		"attachment": actor.hammer.transform}


func _same_equipment(before: Dictionary, after: Dictionary) -> bool:
	return before.root.is_equal_approx(after.root) and before.body.is_equal_approx(after.body) \
		and before.hand.is_equal_approx(after.hand) and before.hammer.is_equal_approx(after.hammer) \
		and before.attachment.is_equal_approx(after.attachment)


func _v(value: Vector3) -> Array[float]:
	return [value.x, value.y, value.z]


func _q(value: Quaternion) -> Array[float]:
	return [value.x, value.y, value.z, value.w]


func _prepare_camera() -> void:
	var camera := Camera3D.new()
	root.add_child(camera)
	camera.fov = 45
	camera.position = Vector3(0, 1.15, 3.0)
	camera.look_at(Vector3(0, 1.12, 0))
	camera.current = true
	var light := DirectionalLight3D.new()
	root.add_child(light)
	light.rotation_degrees = Vector3(-25, 20, 0)
	var environment := WorldEnvironment.new()
	environment.environment = Environment.new()
	environment.environment.background_mode = Environment.BG_COLOR
	environment.environment.background_color = Color("#172536")
	environment.environment.ambient_light_source = Environment.AMBIENT_SOURCE_COLOR
	environment.environment.ambient_light_color = Color.WHITE
	root.add_child(environment)


func _capture(name: String) -> void:
	if "--capture" not in OS.get_cmdline_user_args():
		return
	await RenderingServer.frame_post_draw
	var image := root.get_texture().get_image()
	if not _expect(image != null and not image.is_empty(), "The actual rendered frame was unavailable."):
		return
	var saved := image.save_png(_capture_path(name))
	_expect(saved == OK, "The actual rendered frame could not be saved at %s." % _capture_path(name))


func _capture_path(name: String) -> String:
	var args := OS.get_cmdline_user_args()
	return args[args.find("--capture") + 1].path_join(name)


func _compare_held_frames() -> Dictionary:
	var paused := Image.load_from_file(_capture_path("paused.png"))
	var held := Image.load_from_file(_capture_path("held.png"))
	if not _expect(paused != null and held != null and not paused.is_empty() and not held.is_empty()
		and paused.get_size() == held.get_size(), "The captured pause and hold frames are absent or changed dimensions."):
		return {}
	paused.convert(Image.FORMAT_RGBA8)
	held.convert(Image.FORMAT_RGBA8)
	var a := paused.get_data()
	var b := held.get_data()
	var changed := 0
	var summed := 0
	for index in a.size():
		var difference := absi(a[index] - b[index])
		changed += int(difference > 2)
		summed += difference
	var fraction := float(changed) / a.size()
	var mean := float(summed) / a.size()
	if not _expect(fraction < 0.0005 and mean < 0.02, "The rendered held pause changed beyond the GPU readback tolerance."):
		return {}
	return {"significant_component_fraction": fraction, "mean_component_error": mean}
