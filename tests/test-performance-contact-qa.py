"""Bounded probe parser and Blender-evaluated portable contact fixtures."""

import argparse
from base64 import b64encode
import copy
import hashlib
import json
import math
from pathlib import Path
import subprocess
import struct
import sys
import tempfile
from types import SimpleNamespace
import unittest


ROOT = Path(__file__).resolve().parents[1]
RESOURCES = ROOT / "resources/model-to-performance"
BLENDER_SCRIPTS = RESOURCES / "blender"
sys.dont_write_bytecode = True
sys.path.insert(0, str(BLENDER_SCRIPTS))

from contact_qa import nearest_world_point, parse, proximity_triangles, source_rows, validate_lip_points
from performance_glb import accessor, body_signature, read_glb, write_glb


CLOCK = {"rate": 24000, "length": "48000"}
CANDIDATE = {"path": "reference.glb", "sha256": "5" * 64}


def probe_spec(candidate, nodes):
    def mesh(name):
        return {"node": nodes[name], "name": name}

    def point(name):
        return {"mesh": mesh(name), "triangle": 0, "vertices": [0, 1, 2], "weights": [1 / 3, 1 / 3, 1 / 3]}

    upper, lower = point("UpperLip"), point("LowerLip")
    return {"schemaVersion": "bubo-performance-contact-probes/v1", "glb": candidate, "clip": "PerformanceFace",
            "clock": CLOCK, "units": "meters", "probes": [
                {"id": "seal", "kind": "lip-contact", "first": upper, "second": lower, "maximumGap": .001},
                {"id": "teeth", "kind": "tooth-clearance", "first": lower, "teeth": mesh("UpperTooth"), "minimumClearance": -.0001},
                {"id": "open-at-rest", "kind": "deformation", "first": upper, "second": lower,
                 "minimumDistance": .024, "maximumDistance": .026},
            ], "windows": [
                {"id": "rest", "startTick": "0", "endTick": "0", "stepTicks": "1", "probes": ["open-at-rest"]},
                {"id": "closure", "startTick": "23800", "endTick": "24200", "stepTicks": "150", "probes": ["seal", "teeth"]},
            ]}


def lip_tooth_spec(candidate, nodes, *, search=False, compare_seal=False):
    specification = probe_spec(candidate, nodes)
    seal, clearance, _ = specification["probes"]
    touch = dict(clearance, id="labiodental", kind="lip-tooth-contact", maximumGap=.001)
    selected = ["labiodental", "seal"] if compare_seal else ["labiodental"]
    specification["probes"] = [touch, seal] if compare_seal else [touch]
    if search:
        specification["windows"] = [
            {"id": "approach", "startTick": "23700", "endTick": "23800", "stepTicks": "40", "probes": selected},
            {"id": "release", "startTick": "24200", "endTick": "24300", "stepTicks": "30", "probes": selected},
        ]
    else:
        specification["windows"] = [
            {"id": "contact", "startTick": "23800", "endTick": "24200", "stepTicks": "150", "probes": selected},
        ]
    return specification


class ContactPlan(unittest.TestCase):
    def setUp(self):
        self.spec = probe_spec(CANDIDATE, {"UpperLip": 0, "LowerLip": 1, "UpperTooth": 2})

    def test_samples_are_absolute_and_include_the_fractional_window_end(self):
        probes, windows = parse(self.spec, CANDIDATE, CLOCK)
        self.assertEqual(set(probes), {"seal", "teeth", "open-at-rest"})
        self.assertEqual(list(windows), [0, 23800, 23950, 24100, 24200])

    def test_lip_contact_rejects_the_same_barycentric_point_on_both_sides(self):
        seal = self.spec["probes"][0]
        seal["second"] = {**seal["first"],
                          "weights": [value * (1 + 2 ** -27) for value in seal["first"]["weights"]]}
        with self.assertRaisesRegex(ValueError, "two distinct calibrated lip points"):
            parse(self.spec, CANDIDATE, CLOCK)

        seal["first"]["weights"] = [.5, .5, 0]
        seal["second"]["weights"] = [.5 + 2 ** -30, .5 - 2 ** -30, 0]
        with self.assertRaisesRegex(ValueError, "two distinct calibrated lip points"):
            parse(self.spec, CANDIDATE, CLOCK)

    def test_lip_contact_refuses_the_same_motion_on_two_split_mesh_rows(self):
        seal = self.spec["probes"][0]
        seal["first"]["weights"] = [1, 0, 0]
        seal["second"] = {**seal["first"], "triangle": 1, "vertices": [3, 4, 5]}
        positions = [(0, 0, 0), (1, 0, 0), (0, 1, 0), (0, 0, 0), (1, 1, 0), (0, 2, 0)]
        vertices = [SimpleNamespace(co=value, groups=[]) for value in positions]
        shape = SimpleNamespace(data=[SimpleNamespace(co=value) for value in positions])
        mesh = SimpleNamespace(vertices=vertices, shape_keys=SimpleNamespace(key_blocks=[shape]))
        meshes = {(seal["first"]["mesh"]["node"], seal["first"]["mesh"]["name"]): SimpleNamespace(data=mesh)}
        with self.assertRaisesRegex(ValueError, "separate motion across split mesh rows"):
            validate_lip_points({"seal": seal}, meshes)
        shape.data[3].co = (0, 0, .01)
        validate_lip_points({"seal": seal}, meshes)
        gltf = {"nodes": [{"mesh": 0}], "meshes": [{"primitives": [
            {"attributes": {"POSITION": 0}}, {"attributes": {"POSITION": 0}}]}], "accessors": [{"count": 3}]}
        correspondence = b64encode(struct.pack("<6I", 0, 1, 2, 0, 3, 4)).decode()
        with self.assertRaisesRegex(ValueError, "distinct editable points across export seams"):
            validate_lip_points({"seal": seal}, meshes, source_rows(gltf, correspondence, 6))

    def test_timing_motion_points_merge_imported_seams_and_distinguish_skin_and_morph(self):
        seal = self.spec["probes"][0]
        upper, lower = copy.deepcopy(seal["first"]), copy.deepcopy(seal["second"])
        upper["weights"] = lower["weights"] = [1, 0, 0]
        lower["vertices"] = [60, 61, 62]
        positions = [(0, 0, 0), (1, 0, 0), (0, 1, 0)] * 20 + [(0, 0, 1), (1, 0, 1), (0, 1, 1)]
        skin = [SimpleNamespace(group=0, weight=1.0)]
        verts = [SimpleNamespace(co=pos, groups=skin) for pos in positions]
        mesh = SimpleNamespace(vertices=verts, shape_keys=None)
        ref = (upper["mesh"]["node"], upper["mesh"]["name"])
        meshes = {ref: SimpleNamespace(data=mesh)}
        probes = {str(i): {"kind": "lip-contact", "first": {**upper, "vertices": [i*3, i*3+1, i*3+2]},
                           "second": {**lower, "mesh": upper["mesh"]}} for i in range(20)}
        points = validate_lip_points(probes, meshes)
        self.assertEqual(len({p["first"] for p in points.values()}), 1)
        self.assertNotEqual(points["0"]["first"], points["0"]["second"])
        verts[3].groups = [SimpleNamespace(group=1, weight=1.0)]
        points = validate_lip_points(probes, meshes)
        self.assertNotEqual(points["1"]["first"], points["0"]["first"])
        target = SimpleNamespace(data=[SimpleNamespace(co=pos) for pos in positions])
        mesh.shape_keys = SimpleNamespace(key_blocks=[target])
        points = validate_lip_points(probes, meshes, lambda node, row, count: row)
        self.assertEqual(points["2"]["first"], points["0"]["first"])
        target.data[6].co = (0, 0, .001)
        points = validate_lip_points(probes, meshes)
        self.assertNotEqual(points["2"]["first"], points["0"]["first"])

    def test_surface_endpoint_ignores_tessellation_and_orders_equidistant_points_spatially(self):
        vertices = [(-1, -1, 0), (1, -1, 0), (1, 1, 0), (-1, 1, 0)]
        for triangles in [[(0, 1, 2), (0, 2, 3)], [(3, 2, 1), (3, 1, 0)]]:
            faces = list(proximity_triangles((vertices, triangles)))
            self.assertEqual(nearest_world_point((.25, .375, .5), faces), (.25, .375, 0))
            other = [(x, y, 1) for x, y, z in vertices]
            top = list(proximity_triangles((other, triangles)))
            self.assertEqual(nearest_world_point((.25, .375, .5), top + faces), (.25, .375, 0))
            self.assertEqual(nearest_world_point((.25, .375, .5), top), (.25, .375, 1))

    def test_lip_tooth_band_admits_both_edges_and_exact_approach_and_release_samples(self):
        specification = lip_tooth_spec(CANDIDATE, {"UpperLip": 0, "LowerLip": 1, "UpperTooth": 2}, search=True)
        probe = specification["probes"][0]
        for low, high in [(-.01, 10), (0, 0)]:
            with self.subTest(low=low, high=high):
                probe.update(minimumClearance=low, maximumGap=high)
                probes, windows = parse(specification, CANDIDATE, CLOCK)
                self.assertEqual(probes, {"labiodental": probe})
                self.assertEqual(list(windows), [23700, 23740, 23780, 23800, 24200, 24230, 24260, 24290, 24300])
                self.assertEqual(windows[23800], [("approach", "labiodental")])
                self.assertEqual(windows[24200], [("release", "labiodental")])

    def test_lip_tooth_band_rejects_wrong_field_types_ranges_and_tooth_node(self):
        specification = lip_tooth_spec(CANDIDATE, {"UpperLip": 0, "LowerLip": 1, "UpperTooth": 2})
        for key, value, reason in [
            ("minimumClearance", .0001, "minimum"), ("minimumClearance", -.01001, "minimum"),
            ("minimumClearance", True, "minimum"), ("minimumClearance", float("nan"), "minimum"),
            ("maximumGap", -.0001, "maximum"), ("maximumGap", 10.001, "maximum"),
            ("maximumGap", False, "maximum"), ("maximumGap", float("inf"), "maximum"),
            ("teeth", {"node": 1, "name": "another-name"}, "separate"),
            ("second", specification["probes"][0]["first"], "fields"),
        ]:
            with self.subTest(field=key, value=value):
                changed = copy.deepcopy(specification)
                changed["probes"][0][key] = value
                with self.assertRaisesRegex(ValueError, reason):
                    parse(changed, CANDIDATE, CLOCK)
        del specification["probes"][0]["maximumGap"]
        with self.assertRaisesRegex(ValueError, "fields"):
            parse(specification, CANDIDATE, CLOCK)

    def test_stale_portable_bytes_and_noncalibrated_geometry_stop(self):
        with self.assertRaisesRegex(ValueError, "exact GLB"):
            parse(self.spec, {**CANDIDATE, "sha256": "7" * 64}, CLOCK)
        changed = copy.deepcopy(self.spec)
        changed["probes"][0]["first"]["weights"] = [1, 1, 1]
        with self.assertRaisesRegex(ValueError, "barycentric"):
            parse(changed, CANDIDATE, CLOCK)

    def test_dense_or_unbound_windows_stop_before_a_worker_runs(self):
        changed = copy.deepcopy(self.spec)
        changed["windows"][1]["stepTicks"] = "1"
        with self.assertRaisesRegex(ValueError, "ordered sample budget"):
            parse(changed, CANDIDATE, CLOCK)
        changed["windows"][1] = {**self.spec["windows"][1], "probes": ["seal", "unbound"]}
        with self.assertRaisesRegex(ValueError, "probe selection"):
            parse(changed, CANDIDATE, CLOCK)


def digest(path):
    with path.open("rb") as file:
        return hashlib.file_digest(file, "sha256").hexdigest()


def contact_variant(template, folder, body=False, separate_nodes=False, tooth_nodes=False, centroid_seams=False, far_teeth=False):
    """Author an owned synthetic variant of the measured portable lip triangles."""
    folder.mkdir()
    document, original = read_glb(template)
    binary = bytearray(original)
    binding = json.loads(template.with_name("bindings.json").read_bytes())
    lower = next(i for i, node in enumerate(document["nodes"]) if node["name"] == "LowerLip")

    def vectors(rows):
        offset = len(binary)
        for row in rows:
            binary.extend(struct.pack("<3f", *row))
        views = document["bufferViews"]
        views.append({"buffer": 0, "byteOffset": offset, "byteLength": len(binary) - offset})
        document["accessors"].append({"bufferView": len(views)-1, "componentType": 5126, "count": len(rows), "type": "VEC3",
                                      "min": list(map(min, zip(*rows))), "max": list(map(max, zip(*rows)))})
        return len(document["accessors"])-1

    if body:
        parent = len(document["nodes"])
        document["nodes"].append({"name": "BodyParent", "translation": [0, -.0625, 0], "children": [lower]})
        document["scenes"][0]["nodes"].remove(lower)
        document["scenes"][0]["nodes"].append(parent)
        times = document["animations"][0]["samplers"][0]["input"]
        count = document["accessors"][times]["count"]
        document["animations"].insert(0, {"name": "Body", "channels": [{"sampler": 0, "target": {"node": parent, "path": "translation"}}],
            "samplers": [{"input": times, "output": vectors([(0, 0, 0)] * count), "interpolation": "LINEAR"}]})
        binding["scene"]["nodes"].append("BodyParent")
        binding["bodyClip"] = "Body"
        binding["bodyClipSha256"] = body_signature(document, binary, "Body")
    elif centroid_seams:
        mesh = document["meshes"][document["nodes"][lower]["mesh"]]
        primitive = mesh["primitives"][0]
        mesh["primitives"] = []
        for index in range(20):
            dx = math.ldexp(1.0, -9-index)
            face = copy.deepcopy(primitive)
            face["attributes"]["POSITION"] = vectors([(7*dx, 0, .015625), (-5*dx, 0, -.015625), (-2*dx, 0, 0)])
            mesh["primitives"].append(face)
        binding["channels"] = [dict(channel, primitive=index) for channel in binding["channels"] for index in range(20)]
    elif far_teeth:
        center, unit = 16385, 2**-9
        lower_mesh = document["meshes"][document["nodes"][lower]["mesh"]]
        lower_mesh["primitives"][0]["attributes"]["POSITION"] = vectors([
            (center, center, 0), (center + 4*unit, center, 0), (center, center, 4*unit)])
        tooth = next(node for node in document["nodes"] if node["name"] == "UpperTooth")
        original_mesh = document["meshes"][tooth["mesh"]]
        original_rows = accessor(document, binary, original_mesh["primitives"][0]["attributes"]["POSITION"], "VEC3")
        for side in [1, -1]:
            mesh = copy.deepcopy(original_mesh)
            rows = []
            for x, y, z in original_rows:
                tangent = 8 if x > 0 else -8
                depth = 3 if y > .04 else 0
                rows.append((center + (side*(1 + depth) + 2*tangent)*unit,
                             center + (side*2*depth - tangent)*unit, z))
            mesh["primitives"][0]["attributes"]["POSITION"] = vectors(rows)
            if side == 1:
                document["meshes"][tooth["mesh"]] = mesh
            else:
                document["scenes"][0]["nodes"].append(len(document["nodes"]))
                document["nodes"].append(dict(tooth, name="OtherTooth", mesh=len(document["meshes"])))
                document["meshes"].append(mesh)
                binding["scene"]["nodes"].append("OtherTooth")
    elif tooth_nodes:
        tooth = next(node for node in document["nodes"] if node["name"] == "UpperTooth")
        for index in range(1, 22):
            node = dict(tooth, name="ToothCopy" + str(index))
            if index >= 20:
                node["translation"] = [(.05 if index == 20 else -.05), 0, 0]
            document["scenes"][0]["nodes"].append(len(document["nodes"]))
            document["nodes"].append(node)
            binding["scene"]["nodes"].append(node["name"])
    elif separate_nodes:
        upper = next(node for node in document["nodes"] if node["name"] == "UpperLip")
        for index in range(1, 21):
            name = "LipCorner" + str(index)
            node = dict(upper, name=name)
            if index == 20:
                node["translation"] = [.005, 0, 0]
            document["scenes"][0]["nodes"].append(len(document["nodes"]))
            document["nodes"].append(node)
            binding["scene"]["nodes"].append(name)
    else:
        mesh = document["meshes"][document["nodes"][lower]["mesh"]]
        template_primitive = mesh["primitives"][0]
        basis = accessor(document, binary, template_primitive["attributes"]["POSITION"], "VEC3")
        mesh["primitives"] = []
        for index in range(21):
            face = copy.deepcopy(template_primitive)
            face["attributes"]["POSITION"] = vectors([(x + (.005 if index == 20 else 0), y, z) for x, y, z in basis])
            # Intrude is unbound and stays at zero throughout the selected closure clip.
            face["targets"][1]["POSITION"] = vectors([(index * .001, .015, 0)] * len(basis))
            mesh["primitives"].append(face)
        binding["channels"] = [dict(channel, primitive=i) for channel in binding["channels"] if channel["name"] == "Seal"
                               for i in range(21)]
    document["buffers"][0]["byteLength"] = len(binary)
    result = folder / "performance.glb"
    write_glb(result, document, binary)
    result.with_name("bindings.json").write_text(json.dumps(binding), encoding="utf-8")
    return result


def native(blender, evidence_parent):
    root = Path(tempfile.mkdtemp(prefix="contact-", dir=evidence_parent)).resolve()

    def run(script, label, *args, success=True):
        result = subprocess.run([str(blender), "--background", "--factory-startup", "--disable-autoexec", "--offline-mode",
                                 "--python-exit-code", "1", "--python", str(script), "--", *map(str, args)], cwd=root,
                                capture_output=True, text=True, encoding="utf-8", errors="replace", timeout=120)
        (root / (label + ".log")).write_text(result.stdout + result.stderr, encoding="utf-8")
        assert (result.returncode == 0) is success, (label, result.stdout[-4000:], result.stderr[-4000:])

    def ref(file):
        return {"path": file.relative_to(root).as_posix(), "sha256": digest(file)}

    def new_json(name, value):
        file = root / name
        file.write_text(json.dumps(value, allow_nan=False) + "\n", encoding="utf-8")
        return file

    def job(operation, directory, source, **options):
        return new_json(directory + "-job.json", {"schemaVersion": "bubo-performance-blender-job/v1", "operation": operation,
            "root": str(root), "input": source, "outputDir": directory, **options})

    candidate = root / "actor.blend"
    run(RESOURCES / "fixtures/rigs/create_contact_actor.py", "create", "--output", candidate)
    original = ref(candidate)
    script = BLENDER_SCRIPTS / "performance.py"
    run(script, "inspect", "--job", job("inspect", "inspect", original))
    rig = json.loads((root / "inspect/inspection.json").read_bytes())["rigFingerprint"]
    results = {}

    def curves(seal, intrude, fingerprint=rig, *, labiodental=None):
        channels = []
        selected = [("lip.seal", "Seal", seal), ("lip.intrude", "Intrude", intrude)]
        if labiodental is not None:
            selected.append(("lip.labiodental", "Labiodental", labiodental))
        for id_, name, peak in selected:
            channels.append({"id": id_, "target": {"kind": "shapeKeyWeight", "object": "LowerLip", "name": name}, "neutral": 0,
                             "keys": [{"tick": str(at), "value": value} for at, value in
                                      [(0, 0), (23700, 0), (23800, peak), (24200, peak), (24300, 0), (48000, 0)]]})
        return {"schemaVersion": "bubo-performance-curves/v1", "rigFingerprint": fingerprint, "clock": CLOCK, "channels": channels}

    def inspect_contact(name, portable, author, curve, specification_factory):
        binding = ref(portable.with_name("bindings.json"))
        exported = ref(portable)
        gltf, _ = read_glb(portable)
        nodes = {item["name"]: index for index, item in enumerate(gltf["nodes"])}
        spec = specification_factory(exported, nodes)
        specification = ref(new_json(name + "-probes.json", spec))
        run(script, name + "-contact", "--job", job("contact-qa", name + "-contact", exported, curves=curve,
                                                   authored=binding, probes=specification))
        report_file = root / (name + "-contact") / "contact-qa.json"
        report = json.loads(report_file.read_bytes())
        assert report["glb"] == exported and report["probes"] == specification and report["clock"] == spec["clock"]
        assert report["freshImport"] and report["bodyLayer"] == "independent-face"
        calibrated = {p["id"]: p["kind"] for p in json.loads((root / specification["path"]).read_bytes())["probes"]
                      if p["kind"] in ("lip-contact", "lip-tooth-contact")}
        assert report["metrics"]["sampledPointSpace"] == "world/v3"
        motion = report["metrics"]["motionPoints"]
        assert motion.keys() == calibrated.keys()
        for probe_id, kind in calibrated.items():
            expected = {"first", "second"} if kind == "lip-contact" else {"first"}
            assert motion[probe_id].keys() == expected
            ids = set(motion[probe_id].values())
            assert len(ids) == len(expected) and all(len(value) == 64 and len(bytes.fromhex(value)) == 32 for value in ids)
        assert ref(root / author["path"]) == author and ref(portable) == exported
        results[name] = {"report": ref(report_file), "glb": exported, "probes": specification, "metrics": report["metrics"],
                         "blenderVersion": report["blenderVersion"]}

    for name, seal, intrude in [("closure", 1, 0), ("lost-contact", .2, 0), ("penetration", 1, 1)]:
        curve = ref(new_json(name + "-curves.json", curves(seal, intrude)))
        run(script, name + "-bake", "--job", job("bake", name + "-bake", original, curves=curve))
        portable = root / (name + "-bake") / "performance.glb"
        inspect_contact(name, portable, original, curve, probe_spec)

    def seam_plan(candidate, nodes):
        spec = probe_spec(candidate, nodes)
        seal = spec["probes"][0]
        probes = []
        for index in range(21):
            name = "seal-" + str(index)
            probes.append(dict(seal, id=name, second=dict(seal["second"], triangle=index,
                               vertices=[index*3+j for j in range(3)])))
        spec["probes"] = probes
        spec["windows"] = [{"id": "closure", "startTick": "0", "endTick": "48000", "stepTicks": "24000",
                            "probes": [probe["id"] for probe in probes]}]
        return spec

    closure_glb = root / "closure-bake/performance.glb"
    closure_curve = ref(root / "closure-curves.json")
    split = contact_variant(closure_glb, root / "dormant-seams")
    active = json.loads((root / closure_curve["path"]).read_bytes())
    active["channels"] = [channel for channel in active["channels"] if channel["id"] == "lip.seal"]
    inspect_contact("dormant-seams", split, original, ref(new_json("bound-seal-only.json", active)), seam_plan)
    metrics = results["dormant-seams"]["metrics"]
    static = [metrics["motionPoints"]["seal-" + str(i)]["second"] for i in range(21)]
    sampled = [metrics["sampledPoints"]["seal-" + str(i)]["second"] for i in range(21)]
    assert len(set(static)) == 21 and len(set(sampled[:20])) == 1 and sampled[-1] != sampled[0]
    gaps = {i: [r["value"] for r in metrics["observations"] if r["probe"] == "seal-" + str(i)] for i in range(21)}
    assert len(gaps[0]) == 3 and all(gaps[i] == gaps[0] for i in range(20))
    assert gaps[0][0] > .02 and gaps[0][1] < .001 and gaps[0][2] > .02 and gaps[20][1] > .004
    def node_plan(candidate, nodes):
        spec = seam_plan(candidate, nodes)
        seal = probe_spec(candidate, nodes)["probes"][0]
        for index, probe in enumerate(spec["probes"]):
            name = "UpperLip" if index == 0 else "LipCorner" + str(index)
            probe["first"] = dict(seal["first"], mesh={"node": nodes[name], "name": name})
            probe["second"] = seal["second"]
        return spec

    separate = contact_variant(closure_glb, root / "node-seams", separate_nodes=True)
    inspect_contact("node-seams", separate, original, closure_curve, node_plan)
    across = results["node-seams"]["metrics"]
    traces = [across["sampledPoints"]["seal-" + str(i)]["first"] for i in range(21)]
    assert len(set(traces[:20])) == 1 and traces[-1] != traces[0]
    gaps = [[r["value"] for r in across["observations"] if r["probe"] == "seal-" + str(i)] for i in range(21)]
    assert all(values == gaps[0] for values in gaps[:20]) and gaps[0][0] > .02 and gaps[0][1] < .001 and gaps[20][1] > .004

    # Re-time the stock exported weights on a valid long master timeline. The final moving keys
    # are three ticks apart, requiring the stock importer to stretch the diagnostic frame clock.
    document, raw = read_glb(closure_glb)
    binary = bytearray(raw)
    ticks = [0, 23700, 23800, 24200, 9600000, 9600003]
    curve = curves(1, 0)
    curve["clock"] = {**CLOCK, "length": str(ticks[-1])}
    for channel in curve["channels"]:
        for key, sample in zip(channel["keys"], ticks, strict=True):
            key["tick"] = str(sample)
    curve["channels"][0]["keys"][-1]["value"] = 1
    sampler = document["animations"][0]["samplers"][0]
    times = document["accessors"][sampler["input"]]
    offset = document["bufferViews"][times["bufferView"]]["byteOffset"] + times.get("byteOffset", 0)
    struct.pack_into("<6f", binary, offset, *(tick / CLOCK["rate"] for tick in ticks))
    times["max"] = [struct.unpack_from("<f", binary, offset + 20)[0]]
    output = document["accessors"][sampler["output"]]
    offset = document["bufferViews"][output["bufferView"]]["byteOffset"] + output.get("byteOffset", 0)
    assert output["type"] == "SCALAR" and output["count"] == 12
    struct.pack_into("<f", binary, offset + 4 * 10, 1)
    folder = root / "adaptive-clock"
    folder.mkdir()
    portable = folder / "performance.glb"
    write_glb(portable, document, binary)
    binding = json.loads(closure_glb.with_name("bindings.json").read_bytes())
    binding.update(clock=curve["clock"], durationSeconds=ticks[-1] / CLOCK["rate"])
    portable.with_name("bindings.json").write_text(json.dumps(binding), encoding="utf-8")

    def adaptive_plan(candidate, nodes):
        spec = probe_spec(candidate, nodes)
        return dict(spec, clock=curve["clock"], probes=spec["probes"][:1], windows=[{
            "id": "late-closure", "startTick": str(ticks[-2]), "endTick": str(ticks[-1]), "stepTicks": "3", "probes": ["seal"]}])

    inspect_contact("adaptive-clock", portable, original, ref(new_json("adaptive-curves.json", curve)), adaptive_plan)
    metrics = results["adaptive-clock"]["metrics"]
    from performance import diagnostic_samplers, diagnostic_rate
    samplers = diagnostic_samplers(document, binary, document["animations"][0])
    assert diagnostic_rate(samplers, 24, 32767, 1_048_574) == 256 and metrics["frames"] == 2
    assert [r["passed"] for r in metrics["observations"]] == [False, True]
    rest = contact_variant(closure_glb, root / "body-rest", body=True)
    inspect_contact("body-rest", rest, original, closure_curve, probe_spec)
    peak = [row for row in results["body-rest"]["metrics"]["observations"] if row["probe"] == "seal"]
    assert peak and all(not row["passed"] and abs(row["value"] - .0625) < .001 for row in peak), peak

    success, lost, inside = (results[name]["metrics"] for name in ("closure", "lost-contact", "penetration"))
    assert success["passed"] and success["frames"] == 5 and success["failureCount"] == 0, success
    seal = next(row for row in success["observations"] if row["probe"] == "seal")
    assert abs(seal["value"]) < .0001, seal
    assert not lost["passed"] and lost["worst"]["probe"] == "seal" and lost["worst"]["value"] > .015, lost
    penetration = next(row for row in inside["observations"] if row["probe"] == "teeth" and not row["passed"])
    assert not inside["passed"] and penetration["value"] < -.005, inside
    lip_tooth_candidate = root / "labiodental.blend"
    run(RESOURCES / "fixtures/rigs/create_contact_actor.py", "create-labiodental", "--output", lip_tooth_candidate,
        "--labiodental")
    lip_tooth_original = ref(lip_tooth_candidate)
    run(script, "labiodental-inspect", "--job", job("inspect", "labiodental-inspect", lip_tooth_original))
    lip_tooth_rig = json.loads((root / "labiodental-inspect" / "inspection.json").read_bytes())["rigFingerprint"]
    assert lip_tooth_rig != rig
    lip_tooth_curve = ref(new_json("labiodental-curves.json", curves(0, 0, lip_tooth_rig, labiodental=1)))
    run(script, "labiodental-bake", "--job", job("bake", "labiodental-bake", lip_tooth_original, curves=lip_tooth_curve))
    lip_tooth_portable = root / "labiodental-bake" / "performance.glb"
    inspect_contact("labiodental-contact", lip_tooth_portable, lip_tooth_original, lip_tooth_curve, lip_tooth_spec)
    def centroid_plan(candidate, nodes):
        spec = lip_tooth_spec(candidate, nodes)
        source = spec["probes"][0]
        probes = [dict(source, id="centroid-" + str(i), first=dict(source["first"], triangle=i,
                       vertices=[3*i+j for j in range(3)], weights=[1/3]*3)) for i in range(20)]
        return dict(spec, probes=probes, windows=[{"id": "together", "startTick": "0", "endTick": "24000",
                          "stepTicks": "24000", "probes": [p["id"] for p in probes]}])

    centroids = contact_variant(lip_tooth_portable, root / "centroid-seams", centroid_seams=True)
    inspect_contact("centroid-seams", centroids, lip_tooth_original, lip_tooth_curve, centroid_plan)
    metrics = results["centroid-seams"]["metrics"]
    traces = metrics["sampledPoints"]
    assert len(traces) == 20 and len({(v["first"], v["second"]) for v in traces.values()}) == 1
    assert [r["passed"] for r in metrics["observations"]] == [False]*20 + [True]*20

    def far_plan(candidate, nodes):
        spec = lip_tooth_spec(candidate, nodes)
        source = spec["probes"][0]
        probes = [dict(source, id=name.lower() + suffix, first=dict(source["first"], weights=[1, 0, 0]),
                       teeth={"name": name, "node": nodes[name]}, maximumGap=band)
                  for name in ("UpperTooth", "OtherTooth") for suffix, band in [("-wide", .001), ("-narrow", .0005)]]
        return dict(spec, probes=probes, windows=[{"id": "gap", "startTick": "0", "endTick": "0",
                          "stepTicks": "1", "probes": [p["id"] for p in probes]}])

    distant = contact_variant(lip_tooth_portable, root / "far-teeth", far_teeth=True)
    inspect_contact("far-teeth", distant, lip_tooth_original, lip_tooth_curve, far_plan)
    metrics = results["far-teeth"]["metrics"]
    measured = metrics["observations"]
    assert len(measured) == 4 and all(abs(r["value"] - 2**-9 / math.sqrt(5)) < 1e-12 for r in measured), measured
    assert all(r["passed"] == r["probe"].endswith("-wide") for r in measured)
    endpoints = metrics["sampledPoints"]
    assert len({v["first"] for v in endpoints.values()}) == 1 and len({v["second"] for v in endpoints.values()}) == 2

    def tooth_plan(candidate, nodes):
        spec = lip_tooth_spec(candidate, nodes)
        base = spec["probes"][0]
        probes = []
        for index in range(22):
            name = "UpperTooth" if index == 0 else "ToothCopy" + str(index)
            probes.append(dict(base, id="touch-" + str(index), teeth={"node": nodes[name], "name": name}))
        return dict(spec, probes=probes, windows=[{"id": "touch", "startTick": "0", "endTick": "24000",
                         "stepTicks": "24000", "probes": [p["id"] for p in probes]}])

    copies = contact_variant(lip_tooth_portable, root / "tooth-nodes", tooth_nodes=True)
    inspect_contact("tooth-nodes", copies, lip_tooth_original, lip_tooth_curve, tooth_plan)
    measured = results["tooth-nodes"]["metrics"]
    contacts = [measured["sampledPoints"]["touch-" + str(i)] for i in range(22)]
    assert len({row["first"] for row in contacts}) == 1 and len({row["second"] for row in contacts[:20]}) == 1
    assert len({row["second"] for row in contacts}) == 3
    gaps = [[row["value"] for row in measured["observations"] if row["probe"] == "touch-" + str(i)] for i in range(22)]
    assert all(pair == gaps[0] for pair in gaps[:20]) and gaps[0][0] > .02 and abs(gaps[0][-1]) < .0001
    assert all(abs(a - b) < .00001 for a, b in zip(gaps[20], gaps[21])) and gaps[20][-1] > .02
    inspect_contact("labiodental-timing", lip_tooth_portable, lip_tooth_original, lip_tooth_curve,
                    lambda candidate, nodes: lip_tooth_spec(candidate, nodes, search=True, compare_seal=True))
    inspect_contact("labiodental-air-gap", root / "closure-bake" / "performance.glb", original,
                    ref(root / "closure-curves.json"),
                    lambda candidate, nodes: lip_tooth_spec(candidate, nodes, compare_seal=True))
    inspect_contact("labiodental-penetration", root / "penetration-bake" / "performance.glb", original,
                    ref(root / "penetration-curves.json"), lip_tooth_spec)

    def band_measurements(name):
        rows = [row for row in results[name]["metrics"]["observations"] if row["probe"] == "labiodental"]
        assert rows and all(row["kind"] == "lip-tooth-contact" and row["minimum"] == -.0001 and row["maximum"] == .001
                            for row in rows), rows
        return rows

    target = results["labiodental-contact"]["metrics"]
    assert target["passed"] and all(row["passed"] and row["error"] == 0 and abs(row["value"]) < .00001
                                    for row in band_measurements("labiodental-contact")), target
    air = results["labiodental-air-gap"]["metrics"]
    assert not air["passed"] and all(row["passed"] for row in air["observations"] if row["probe"] == "seal"), air
    for row in band_measurements("labiodental-air-gap"):
        assert not row["passed"] and .0049 < row["value"] < .0051 and math.isclose(row["error"], row["value"] - .001), row
    for row in band_measurements("labiodental-penetration"):
        assert not row["passed"] and row["value"] < -.005 and math.isclose(row["error"], -.0001 - row["value"]), row

    timed = band_measurements("labiodental-timing")
    assert [(row["window"], row["tick"], row["passed"]) for row in timed] == [
        ("approach", "23700", False), ("approach", "23740", False), ("approach", "23780", False),
        ("approach", "23800", True), ("release", "24200", True), ("release", "24230", False),
        ("release", "24260", False), ("release", "24290", False), ("release", "24300", False),
    ], timed
    assert math.isclose(timed[1]["value"], .018, abs_tol=.0001), timed[1]
    assert math.isclose(timed[5]["value"], .009, abs_tol=.0001), timed[5]
    timed_seal = [row for row in results["labiodental-timing"]["metrics"]["observations"]
                  if row["probe"] == "seal" and row["tick"] in ("23800", "24200")]
    assert len(timed_seal) == 2 and all(not row["passed"] and .0049 < row["value"] < .0051
                                       for row in timed_seal), timed_seal

    rejected = {}
    for case, message in [("flat", "Tooth surface must enclose a nonzero volume"),
                          ("crossing", "Tooth surface contains intersecting faces"),
                          ("coplanar", "Tooth surface contains overlapping coplanar faces")]:
        blend = root / (case + "-tooth.blend")
        run(RESOURCES / "fixtures/rigs/create_contact_actor.py", "create-" + case, "--output", blend, "--tooth-case", case)
        inspect = case + "-inspect"
        run(script, inspect, "--job", job("inspect", inspect, ref(blend)))
        fingerprint = json.loads((root / inspect / "inspection.json").read_bytes())["rigFingerprint"]
        curve = ref(new_json(case + "-curves.json", curves(1, 0, fingerprint)))
        bake = case + "-bake"
        run(script, bake, "--job", job("bake", bake, ref(blend), curves=curve))
        glb = root / bake / "performance.glb"
        document, _ = read_glb(glb)
        nodes = {node["name"]: index for index, node in enumerate(document["nodes"])}
        probes = ref(new_json(case + "-probes.json", lip_tooth_spec(ref(glb), nodes)))
        label = case + "-contact"
        run(script, label, "--job", job("contact-qa", label, ref(glb), curves=curve,
                                       authored=ref(glb.with_name("bindings.json")), probes=probes), success=False)
        log = root / (label + ".log")
        assert message in log.read_text(encoding="utf-8"), log.read_text(encoding="utf-8")
        assert not (root / label / "contact-qa.json").exists()
        rejected[case] = {"reason": message, "log": ref(log)}
    new_json("summary.json", {"fixture": "original synthetic contact actor", "blenderSha256": digest(blender),
                              "source": original, "labiodentalSource": lip_tooth_original,
                              "cases": results, "rejectedSurfaces": rejected})
    print(f"PASS: Blender lip seal, signed lip-to-tooth contact, air gap, penetration and search timing."
          f" Flat, crossing and coplanar surfaces rejected. Evidence {root / 'summary.json'}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--blender", type=Path)
    parser.add_argument("--require-blender", action="store_true")
    args = parser.parse_args()
    tests = unittest.TextTestRunner(verbosity=2).run(unittest.defaultTestLoader.loadTestsFromTestCase(ContactPlan))
    if not tests.wasSuccessful():
        raise SystemExit(1)
    if args.blender is None:
        if args.require_blender:
            parser.error("An exact --blender path is required for native contact evidence.")
        print("NOT RUN: native contact geometry needs Blender 4.5 LTS.")
    else:
        blender = args.blender.resolve(strict=True)
        evidence = ROOT / ".bubo/performance-contact-qa"
        evidence.mkdir(parents=True, exist_ok=True)
        native(blender, evidence)
