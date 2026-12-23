"""Independent scene, skin and imported-coordinate checks for shape bakes."""

from array import array
from base64 import b64decode, b64encode
from bisect import bisect_right
from collections import Counter
from contextlib import contextmanager
from functools import lru_cache
import math
import struct
from types import SimpleNamespace


def require(condition, message):
    if not condition:
        raise ValueError(message)


def vertex_weights(obj, bones):
    groups = {group.index: group.name for group in obj.vertex_groups if group.name in bones}
    result = []
    for vertex in obj.data.vertices:
        weights = {groups[item.group]: item.weight for item in vertex.groups
                   if item.group in groups and item.weight != 0}
        total = math.fsum(weights.values())
        require(len(weights) <= 4 and math.isfinite(total) and total > 0,
                "A skinned source vertex needs one to four nonzero joint weights")
        result.append({name: value / total for name, value in weights.items()})
    return result


def constant_alpha(socket):
    """Admit constant Principled alpha and the stock exporter's direct clip nodes."""
    if not socket.is_linked:
        return socket.default_value, None
    link, = socket.links
    node = link.from_node
    message = "Graph-dependent actor opacity is unsupported. Use constant Principled alpha or a constant clip."
    require(not link.is_muted and not node.mute, message)
    if node.type == "VALUE":
        return link.from_socket.default_value, None
    require(node.type == "MATH" and node.operation in ("ROUND", "GREATER_THAN", "LESS_THAN")
            and not node.inputs[0].is_linked, message)
    alpha = node.inputs[0].default_value
    if node.operation == "ROUND":
        require(alpha >= .5, "A fully masked actor surface cannot establish rendered motion")
        return alpha, .5
    require(not node.inputs[1].is_linked, message)
    cutoff = node.inputs[1].default_value
    if node.operation == "LESS_THAN":
        alpha, cutoff = cutoff, alpha
    require(0 <= cutoff < alpha, "A fully masked actor surface cannot establish rendered motion")
    return alpha, cutoff


def source_material(material):
    """Admit static slots and direct Principled surfaces with constant, visible opacity."""
    require(not material.animation_data, "Animated actor material opacity is unsupported")
    if not material.use_nodes:
        color, alpha = tuple(material.diffuse_color[:3]), material.diffuse_color[3]
        require(alpha == 1, "Non-node Blender slots only export opaque alpha")
        cutoff = None
        metallic, roughness = material.metallic, material.roughness
    else:
        tree = material.node_tree
        output = tree.get_output_node("ALL")
        links = output.inputs["Surface"].links if output else ()
        require(not tree.animation_data and len(links) == 1 and not links[0].is_muted
                and not output.inputs["Volume"].is_linked
                and all(node == output or not node.is_active_output for node in tree.nodes if node.type == "OUTPUT_MATERIAL")
                and not links[0].from_node.mute and links[0].from_node.type == "BSDF_PRINCIPLED",
                "Actor opacity requires a single direct static Principled surface without a volume shader")
        inputs = links[0].from_node.inputs
        require(not inputs["Transmission Weight"].is_linked and inputs["Transmission Weight"].default_value == 0,
                "Transmission is unsupported for a verified actor surface")
        alpha, cutoff = constant_alpha(inputs["Alpha"])
        color = None if inputs["Base Color"].is_linked else tuple(inputs["Base Color"].default_value[:3])
        metallic = None if inputs["Metallic"].is_linked else inputs["Metallic"].default_value
        roughness = None if inputs["Roughness"].is_linked else inputs["Roughness"].default_value
    require(0 < alpha <= 1, "A fully transparent or invalid actor surface cannot establish rendered motion")
    mode = "MASK" if cutoff is not None else "OPAQUE" if alpha == 1 else "BLEND"
    return {"doubleSided": not material.use_backface_culling, "color": color,
            "metallic": metallic, "roughness": roughness, "mode": mode, "alpha": alpha, "cutoff": cutoff}


def check_material(material, expected, attributes):
    pbr = material.get("pbrMetallicRoughness", {})
    color = pbr.get("baseColorFactor", [1, 1, 1, 1])
    extensions = material.get("extensions", {})
    cutoff = material.get("alphaCutoff", .5 if expected["mode"] == "MASK" else None)
    require(material.get("alphaMode", "OPAQUE") == expected["mode"]
            and ("alphaCutoff" not in material or type(cutoff) in (float, int)) and cutoff == expected["cutoff"]
            and isinstance(color, list) and len(color) == 4 and color[3] == expected["alpha"]
            and not set(extensions).intersection(("KHR_materials_transmission", "KHR_materials_diffuse_transmission",
                                                  "KHR_materials_volume", "KHR_materials_pbrSpecularGlossiness")),
            "Exported actor material opacity changed")
    require(expected["mode"] == "OPAQUE" or ("baseColorTexture" not in pbr and "COLOR_0" not in attributes),
            "Texture or vertex-dependent actor opacity is unsupported for blended or masked surfaces")
    require(material.get("doubleSided", False) is expected["doubleSided"], "Exported actor material sidedness changed")
    metallic, roughness = pbr.get("metallicFactor", 1), pbr.get("roughnessFactor", 1)
    require(all(type(x) in (float, int) and 0 <= x <= 1 for x in (*color, metallic, roughness)),
            "Invalid exported material factors")
    # Compare independent constants. Linked colour and roughness inputs do
    # not constitute a proof of texture content or shader equivalence.
    if expected["color"] is not None:
        require("COLOR_0" not in attributes, "A vertex colour stream would modulate the constant source colour")
        require("baseColorTexture" not in pbr and math.dist(color[:3], expected["color"]) <= 1e-6,
                "Exported actor material base colour changed")
    if expected["metallic"] is not None and expected["roughness"] is not None:
        require("metallicRoughnessTexture" not in pbr and abs(expected["metallic"] - metallic) <= 1e-6
                and abs(expected["roughness"] - roughness) <= 1e-6, "Exported actor material factors changed")


def capture(objects, tracked_meshes, geometry):
    """Read all actor surfaces and rest transforms before authoring or import."""
    from mathutils import Matrix
    from io_scene_gltf2.blender.com.data_path import get_sk_exported

    axis = Matrix(((1, 0, 0, 0), (0, 0, 1, 0), (0, -1, 0, 0), (0, 0, 0, 1)))
    original = {}
    mapped = set(tracked_meshes)
    tagged = set(mapped)
    for obj in objects:
        parent = obj.parent.name if obj.parent else None
        world = obj.matrix_world.copy()
        # Keep the authored parent-relative transform. Recovering it from
        # parentWorld^-1 @ world loses small attachments at large translations.
        local = obj.matrix_parent_inverse @ obj.matrix_basis if obj.parent else obj.matrix_basis.copy()
        if obj.parent_type == "BONE" and obj.parent:
            parent = obj.parent_bone
            bone = obj.parent.pose.bones[parent]
            pose = obj.parent.matrix_world @ bone.matrix
            rest = obj.parent.matrix_world @ bone.bone.matrix_local
            world = rest @ (pose.inverted() @ world)
            # Blender attaches objects at the tail, glTF joints at the head.
            # Relative parenting instead uses the bone's deformation from rest.
            offset = (bone.bone.matrix_local.inverted() if bone.bone.use_relative_parent
                      else Matrix.Translation((0, bone.bone.length, 0)))
            local = offset @ local @ axis.transposed()
        else:
            require(not obj.parent or obj.parent_type == "OBJECT", "Unsupported actor attachment type")
            local = axis @ local @ axis.transposed()
        item = {"parent": parent, "world": axis @ world @ axis.transposed(), "local": local}
        original[obj.name] = item
        if obj.type == "ARMATURE":
            for bone in obj.data.bones:
                transform = axis @ (world @ bone.matrix_local)
                relative = bone.matrix.to_4x4()
                relative.translation = bone.head
                frame = Matrix.Translation((0, bone.parent.length, 0)) if bone.parent else axis
                original[bone.name] = {"parent": bone.parent.name if bone.parent else obj.name,
                                       "world": transform, "local": frame @ relative,
                                       "inverse": transform.inverted(), "rig": obj.name}
        if obj.type != "MESH":
            continue
        mesh = obj.data
        if mesh not in tagged:
            tracked_meshes.append(mesh)
            tagged.add(mesh)
        mesh.calc_loop_triangles()
        materials = [slot.material.name if slot.material else None for slot in obj.material_slots]
        triangles = Counter((materials[t.material_index] if materials else None, geometry.triangle(tuple(t.vertices)))
                            for t in mesh.loop_triangles)
        require(triangles, "The admitted mesh has no renderable triangles: " + obj.name)
        used = {name for name, _ in triangles}
        item.update(triangles=triangles, count=len(mesh.vertices),
                    materials={slot.material.name: source_material(slot.material) for slot in obj.material_slots
                               if slot.material and slot.material.name in used})
        armatures = [m for m in obj.modifiers if m.type == "ARMATURE" and m.object and m.show_viewport]
        require(len(armatures) <= 1, "An actor mesh has multiple armatures")
        if armatures:
            modifier = armatures[0]
            require(not modifier.use_deform_preserve_volume,
                    "Preserve Volume skinning is unsupported by linear glTF joint blending")
            require(modifier.use_vertex_groups and not modifier.vertex_group and not modifier.use_bone_envelopes,
                    "A skinned actor mesh needs unmasked joint vertex groups")
            rig = modifier.object
            # Control bones still own transforms and can parent deforming joints.
            # Only deforming bones participate in Blender's weight normalization.
            deform = {bone.name for bone in rig.data.bones if bone.use_deform}
            item.update(skin=rig.name, weights=vertex_weights(obj, deform))
        if mesh not in mapped:
            if mesh.shape_keys and list(get_sk_exported(mesh.shape_keys.key_blocks)):
                item["shapes"] = geometry.capture_mesh(obj, {})
            else:
                item["base"] = geometry.export_positions((tuple(v.co) for v in mesh.vertices),
                                                         world if armatures else None)
    return original


def transform(node):
    from mathutils import Matrix, Quaternion, Vector

    def vector(field, default):
        row = node.get(field, default)
        require(isinstance(row, list) and len(row) == len(default)
                and all(type(x) in (float, int) and math.isfinite(x) for x in row),
                "Invalid exported rest transform")
        return row

    if "matrix" in node:
        require(not set(node).intersection(("scale", "translation", "rotation")), "Conflicting node transforms")
        values = vector("matrix", [0] * 16)
        return Matrix([values[i:i + 4] for i in range(0, 16, 4)]).transposed()
    x, y, z, w = vector("rotation", [0, 0, 0, 1])
    require(abs(math.hypot(x, y, z, w) - 1.) <= 1e-6, "An exported rest rotation is not unit length")
    return Matrix.LocRotScale(Vector(vector("translation", [0, 0, 0])), Quaternion((w, x, y, z)),
                              Vector(vector("scale", [1, 1, 1])))


def match_matrix(actual, expected, label):
    # A large translation must not buy an actor more placement error. Bound
    # each basis axis against its own length after binary32 TRS reconstruction.
    require(actual.determinant() * expected.determinant() > 0 and tuple(actual[3]) == (0, 0, 0, 1)
            and all(abs(actual[i][3] - expected[i][3]) <= 2e-6 for i in range(3)), label)
    for j in range(3):
        axis = tuple(expected[i][j] for i in range(3))
        require(math.dist(tuple(actual[i][j] for i in range(3)), axis) <= 2e-6 * math.hypot(*axis), label)


def hierarchy(document, source, geometry):
    from mathutils import Matrix

    nodes = document["nodes"]
    require(len(nodes) == len(source) and {node["name"] for node in nodes} == source.keys(),
            "Exported scene lost or renamed an admitted object or joint")
    pending = [(idx, None, Matrix.Identity(4)) for idx in document["scenes"][0]["nodes"]]
    seen = set()
    while pending:
        idx, parent, outer = pending.pop()
        node = geometry.entry(nodes, idx, "actor node")
        item = source[node["name"]]
        require(idx not in seen and item["parent"] == parent, "Exported actor hierarchy changed")
        seen.add(idx)
        require(("mesh" in node) == ("triangles" in item) and ("skin" in node) == ("skin" in item),
                "Exported actor mesh or skin ownership changed")
        local = transform(node)
        world = outer @ local
        if "skin" in item:
            # Blender bakes the mesh world transform into the skinned positions.
            match_matrix(local, Matrix.Identity(4), "Skinned mesh gained an extra node transform")
        else:
            match_matrix(world, item["world"], "Exported actor rest placement changed: " + node["name"])
            expected = item["local"]
            # A skinned parent bakes its own transform into mesh coordinates.
            # Its unskinned children retain the omitted transforms in their TRS.
            ancestor = parent
            while ancestor is not None and "skin" in source[ancestor]:
                expected = source[ancestor]["local"] @ expected
                ancestor = source[ancestor]["parent"]
            match_matrix(local, expected, "Exported actor attachment changed: " + node["name"])
        pending.extend((child, node["name"], world) for child in node.get("children", ()))
    require(len(seen) == len(nodes), "An admitted actor node is unreachable")


def data_rows(document, binary, index, count, kind, formats, geometry):
    item = geometry.entry(document["accessors"], index, "skin accessor")
    component = item.get("componentType")
    require(item.get("type") == kind and type(component) is int and component in formats
            and type(item.get("count")) is int and item["count"] == count and not item.get("normalized")
            and "sparse" not in item, "Unsupported skin storage or vertex count")
    return geometry.rows(document, binary, item, count, formats[component], 16 if kind == "MAT4" else 4)


def skin_joints(document, binary, node, source, geometry):
    from mathutils import Matrix

    skin = geometry.entry(document.get("skins", []), node["skin"], "actor skin")
    rig = source[node["name"]]["skin"]
    joints = [geometry.entry(document["nodes"], idx, "skin joint")["name"] for idx in skin["joints"]]
    expected = {name for name, item in source.items() if item.get("rig") == rig}
    require(skin.get("name") == rig and len(joints) == len(expected) and set(joints) == expected and joints,
            "Exported joint ownership differs from the admitted armature")
    matrices = data_rows(document, binary, skin.get("inverseBindMatrices"), len(joints), "MAT4", {5126: "f"}, geometry)
    for name, row in zip(joints, matrices, strict=True):
        match_matrix(Matrix([row[i:i + 4] for i in range(0, 16, 4)]).transposed(), source[name]["inverse"],
                     "Exported joint inverse bind differs from the admitted armature: " + name)
    return joints


def influences(document, binary, attributes, count, geometry):
    ids = data_rows(document, binary, attributes.get("JOINTS_0"), count, "VEC4", {5121: "B", 5123: "H"}, geometry)
    weights = data_rows(document, binary, attributes.get("WEIGHTS_0"), count, "VEC4", {5126: "f"}, geometry)
    return ids, weights


def check_weights(document, binary, attributes, ids, joints, item, geometry):
    skin_keys = {name for name in attributes if name.startswith(("WEIGHTS_", "JOINTS_"))}
    require(skin_keys == ({"JOINTS_0", "WEIGHTS_0"} if joints else set()), "Exported mesh joint sets changed")
    if not joints:
        return
    raw, weights = influences(document, binary, attributes, len(ids), geometry)
    for identifier, indices, values in zip(ids, raw, weights, strict=True):
        expected = item["weights"][identifier]
        actual = {}
        for index, value in zip(indices, values, strict=True):
            require(0 <= value <= 1 and index < len(joints), "Invalid exported joint or skin weight")
            if value:
                name = joints[index]
                require(name not in actual, "Repeated nonzero joint influence")
                actual[name] = value
        require(actual.keys() == expected.keys() and all(math.isclose(actual[key], expected[key], rel_tol=3e-7)
                for key in actual), "Exported skin weights or joint assignments changed")


def check_scene(document, binary, source, geometry, correspondence=None):
    """Check the tagged bake or replay its private split mapping against the original actor."""
    hierarchy(document, source, geometry)
    instantiated = {node["mesh"] for node in document["nodes"] if "mesh" in node}
    require(instantiated == set(range(len(document["meshes"]))), "Exported actor has an uninstanced mesh")
    materials = [item.get("name") for item in document.get("materials", [])]
    require(all(isinstance(name, str) and name for name in materials) and len(materials) == len(set(materials)),
            "Exported actor has ambiguous named materials")
    if correspondence is not None:
        require(isinstance(correspondence, str) and len(correspondence) <= 4 * ((4 * geometry.MAX_ROWS + 2) // 3),
                "Invalid split-vertex correspondence budget")
        encoded = b64decode(correspondence, validate=True)
    else:
        encoded = bytearray()
    offset = 0
    mapping = {}
    rows_left = indices_left = geometry.MAX_ROWS
    accessories = {}
    channels = []
    for node_index, node in enumerate(document["nodes"]):
        if "mesh" not in node:
            continue
        item = source[node["name"]]
        mesh = geometry.entry(document["meshes"], node["mesh"], "actor mesh")
        joints = skin_joints(document, binary, node, source, geometry) if "skin" in node else []
        triangles = item["triangles"].copy()
        if "shapes" in item:
            accessories[node["name"]] = item["shapes"]
            channels.append({"node": node_index, "kind": "shapeKeyWeight"})
        for primitive_index, primitive in enumerate(mesh["primitives"]):
            attrs = primitive["attributes"]
            positions = geometry.vectors(document, binary, attrs["POSITION"], rows_left)
            count = len(positions)
            rows_left -= count * (1 + len(primitive.get("targets", ())))
            require(rows_left >= 0, "Actor surface row budget exceeded")
            indices = geometry.topology(document, binary, primitive, count, indices_left)
            indices_left -= len(indices)
            if correspondence is None:
                raw = geometry.accessor(document, binary, attrs.get(geometry.MARKER), "SCALAR", {5126: "f"}, count)
                require(len(raw) == count and all(value.is_integer() and 0 <= value < item["count"]
                        for value, in raw), "Invalid tagged source row")
                ids = [int(value) for value, in raw]
                encoded.extend(struct.pack("<%dI" % count, *ids))
            else:
                require(geometry.MARKER not in attrs and offset + count * 4 <= len(encoded),
                        "Missing or leaked split-vertex correspondence")
                ids = list(struct.unpack_from("<%dI" % count, encoded, offset))
                require(max(ids) < item["count"], "Split-vertex correspondence exceeds the original mesh")
            mapping[node_index, primitive_index] = ids
            offset += count * 4
            material = None
            if "material" in primitive:
                slot = geometry.entry(document["materials"], primitive["material"], "actor material")
                material = slot["name"]
                require(material in item["materials"], "Actor triangle or assigned material differs from the source")
                check_material(slot, item["materials"][material], attrs)
            else:
                require("COLOR_0" not in attrs, "A vertex colour stream would modulate the default surface colour")
            require("KHR_materials_variants" not in primitive.get("extensions", {}),
                    "Actor material variants need independent opacity verification")
            for start in range(0, len(indices), 3):
                key = material, geometry.triangle(tuple(ids[idx] for idx in indices[start:start + 3]))
                require(triangles[key] > 0, "Actor triangle or assigned material differs from the source")
                triangles[key] -= 1
            check_weights(document, binary, attrs, ids, joints, item, geometry)
            if "base" in item:
                require(not primitive.get("targets"), "Static accessory acquired a morph target")
                require(geometry.compare_component_rows(positions, (item["base"][identifier] for identifier in ids)),
                        "Exported accessory positions differ from the source: " + node["name"])
        require(not any(triangles.values()), "Actor mesh lost assigned triangles: " + node["name"])
    require(offset == len(encoded), "Unexpected trailing split-vertex correspondence")
    if accessories:
        inactive = {row["node"]: {"lanes": {}, "moving": set(), "weights": (), "rest": ()} for row in channels}
        geometry.check_surface(document, binary, {"channels": channels}, accessories,
                               activity=inactive, correspondence=mapping if correspondence is not None else None)
    return b64encode(encoded).decode("ascii"), mapping


def affine_rows(values):
    """Convert a glTF column-major affine matrix to three rows."""
    require(len(values) == 16 and all(math.isfinite(value) for value in values)
            and tuple(values[3::4]) == (0, 0, 0, 1), "Invalid skin pose matrix")
    return tuple(tuple(values[row::4]) for row in range(3))


def compose(left, right):
    return tuple(tuple(math.fsum((row[0] * right[0][j], row[1] * right[1][j], row[2] * right[2][j],
                                  row[3] if j == 3 else 0.)) for j in range(4)) for row in left)


def posed_node(node, rotation):
    if "matrix" in node:
        require(rotation is None, "A face rotation cannot target a matrix node")
        return affine_rows(node["matrix"])
    x, y, z, w = rotation if rotation is not None else node.get("rotation", (0, 0, 0, 1))
    scale = node.get("scale", (1, 1, 1))
    origin = node.get("translation", (0, 0, 0))
    # Keep quaternion products in binary64 until the final posed coordinates.
    # In particular (.5,.5,.5,.5) permutes the axes without rotation noise.
    k = 2 / math.fsum((x * x, y * y, z * z, w * w))
    rows = ((1 - k * (y * y + z * z), k * (x * y - z * w), k * (x * z + y * w)),
            (k * (x * y + z * w), 1 - k * (x * x + z * z), k * (y * z - x * w)),
            (k * (x * z - y * w), k * (y * z + x * w), 1 - k * (x * x + y * y)))
    return tuple(tuple(value * scale[i] for i, value in enumerate(row)) + (origin[j],)
                 for j, row in enumerate(rows))


def face_rotation(track, time):
    """glTF LINEAR rotations follow the shortest quaternion arc."""
    times, rotations = track
    right = bisect_right(times, time)
    if not right:
        return rotations[0]
    if right == len(times) or times[right - 1] == time:
        return rotations[right - 1]
    start, end = rotations[right - 1], rotations[right]
    fraction = (time - times[right - 1]) / (times[right] - times[right - 1])
    cosine = math.fsum(a * b for a, b in zip(start, end, strict=True))
    if cosine < 0:
        end = tuple(-value for value in end)
        cosine = -cosine
    first, last = 1 - fraction, fraction
    if cosine < 1 - 1e-12:
        angle = math.acos(cosine)
        first, last = math.sin(first * angle) / math.sin(angle), math.sin(last * angle) / math.sin(angle)
    return tuple(first * a + last * b for a, b in zip(start, end, strict=True))


def world_motion(document, binary, glb, read_rows):
    """Pose rigid and skinned surfaces under PerformanceFace with the independent body at rest."""
    storage = SimpleNamespace(entry=glb.indexed, rows=read_rows)
    nodes = document["nodes"]
    require(len(nodes) <= 4096, "Actor exceeds the world pose node budget")
    parents = {}
    for index, node in enumerate(nodes):
        for child in node.get("children", ()):
            glb.indexed(nodes, child, "skin hierarchy child")
            require(child not in parents, "Repeated skin hierarchy child")
            parents[child] = index
    rotations = {}
    clip = glb.animation(document, glb.CLIP)
    remaining = 2_000_000
    for channel in clip["channels"]:
        target = channel["target"]
        if target["path"] == "weights":
            continue
        index = target["node"]
        glb.indexed(nodes, index, "skin pose node")
        require(target["path"] == "rotation" and index not in rotations, "Unsupported or repeated face transform")
        times, values, interpolation = glb.track(document, binary, clip, channel)
        remaining -= len(times)
        require(remaining >= 0 and interpolation == "LINEAR", "Invalid or oversized facial joint animation")
        rotations[index] = times, tuple(glb.normalize_quaternion(row) for row in values)

    bind_budget = 16384
    factories = {}

    def for_node(node_index):
        nonlocal bind_budget
        node = glb.indexed(nodes, node_index, "animated facial node")
        joints = ()
        if "skin" in node:
            skin_index = node["skin"]
            skin = glb.indexed(document["skins"], skin_index, "animated actor skin")
            if skin_index in factories:
                return factories[skin_index]
            joints = skin["joints"]
            bind_budget -= len(joints)
            require(0 < len(joints) <= len(nodes) and bind_budget >= 0, "Invalid or oversized skin pose joint inventory")
            inverse = data_rows(document, binary, skin["inverseBindMatrices"], len(joints), "MAT4", {5126: "f"}, storage)
            binds = [affine_rows(row) for row in inverse]
        for joint in joints or (node_index,):
            glb.indexed(nodes, joint, "animated hierarchy node")
            depth = 0
            while joint in parents:
                depth += 1
                require(depth <= 128, "Invalid or oversized animated hierarchy depth")
                joint = parents[joint]

        def for_primitive(primitive, count):
            if joints:
                ids, weights = influences(document, binary, primitive["attributes"], count, storage)

            @lru_cache(maxsize=4096)
            def world(time, index, charge):
                charge(32)
                rotation = face_rotation(rotations[index], time) if index in rotations else None
                local = posed_node(nodes[index], rotation)
                return compose(world(time, parents[index], charge), local) if index in parents else local

            @lru_cache(maxsize=4096)
            def joint_pose(time, slot, charge):
                charge(16)
                return compose(world(time, joints[slot], charge), binds[slot])

            def project(time, index, point, charge, *, direction=False):
                charge(16)
                if joints:
                    active = [(weight, joint_pose(time, slot, charge))
                              for slot, weight in zip(ids[index], weights[index], strict=True) if weight]
                    require(active, "Animated skin vertex has no active joint influence")
                else:
                    active = [(1., world(time, node_index, charge))]
                x, y, z = point

                def component(row):
                    return math.fsum((row[0] * x, row[1] * y, row[2] * z, 0. if direction else row[3]))

                parts = [tuple(weight * component(row) for row in matrix) for weight, matrix in active]
                result = tuple(math.fsum(axis) for axis in zip(*parts, strict=True))
                require(all(math.isfinite(value) and abs(value) <= 1e7 for value in result),
                        "Animated world projection exceeds the supported coordinate range")
                if direction and math.hypot(*result) <= 2 ** -20 * math.fsum(math.hypot(*part) for part in parts):
                    # Opposing joints leave no resolved displacement if their
                    # residual is within a few binary32 rounding steps.
                    return (0., 0., 0.)
                return result

            return project

        if joints:
            factories[skin_index] = for_primitive
        return for_primitive

    return for_node


def body_rest_channels(document, clip):
    controls = {}
    for animation in document.get("animations", ()):
        if animation["name"] == clip:
            continue
        for channel in animation["channels"]:
            target = channel["target"]
            if target["path"] in ("translation", "rotation", "scale", "weights"):
                node = target["node"]
                controls.setdefault(document["nodes"][node]["name"], (node, set()))[1].add(target["path"])
    return controls


def body_rest_transform(target, index, node, importer, bone):
    from mathutils import Matrix, Quaternion, Vector

    if importer:
        # Use the stock importer's axis-adjusted rest data. Clearing the
        # action alone leaves the last evaluated pose on the Blender object.
        vnode = importer.vnodes[index]
        location, rotation, scale = vnode.trs()
        if bone:
            inverse = vnode.editbone_rot.conjugated()
            location = inverse @ (location - vnode.editbone_trans)
            rotation = inverse @ rotation
        elif target.parent_type == "BONE" and target.parent:
            location = location - Vector((0, importer.vnodes[vnode.parent].bone_length, 0))
        return location, rotation, scale
    if bone:
        # The source pose is relative to the armature rest matrices which
        # have already been matched against the delivered joint hierarchy.
        return Vector((0, 0, 0)), Quaternion(), Vector((1, 1, 1))
    axis = Matrix(((1, 0, 0, 0), (0, 0, 1, 0), (0, -1, 0, 0), (0, 0, 0, 1)))
    if target.parent and target.parent_type == "BONE":
        parent = target.parent.data.bones[target.parent_bone]
        offset = parent.matrix_local if parent.use_relative_parent else Matrix.Translation((0, -parent.length, 0))
        local = offset @ transform(node) @ axis
    else:
        local = axis.transposed() @ transform(node) @ axis
    if target.parent:
        local = target.matrix_parent_inverse.inverted() @ local
    return local.decompose()


@contextmanager
def face_playback(document, clip, objects, importer=None):
    """Select the face action at body rest on the evaluated mesh attachment paths."""
    import bpy
    from io_scene_gltf2.blender.imp.animation_utils import restore_animation_on_object

    scene = bpy.context.scene
    action = bpy.data.actions.get(clip)
    require(action is not None, "Facial motion lost the native performance action")
    saved_frame = scene.frame_current, scene.frame_subframe
    saved_actions = {}
    saved_controls = []
    selected_owners = set()
    body = body_rest_channels(document, clip)
    facial = {document["nodes"][channel["target"]["node"]]["name"]
              for animation in document.get("animations", ()) if animation["name"] == clip
              for channel in animation["channels"] if channel["target"]["path"] == "rotation"}

    def select_face(owner):
        if owner in selected_owners:
            return
        selected_owners.add(owner)
        if owner.animation_data:
            state = owner.animation_data
            saved_actions[owner] = state.action, state.action_slot, state.use_nla
            if importer:
                restore_animation_on_object(owner, clip)
            elif state.action != action:
                state.action = None
            state.use_nla = False
        if not isinstance(owner, bpy.types.Object):
            return
        controls = [owner, *owner.pose.bones] if owner.type == "ARMATURE" else [owner]
        for target in controls:
            if target.name not in body:
                continue
            index, paths = body[target.name]
            if "weights" in paths:
                node = document["nodes"][index]
                mesh = document["meshes"][node["mesh"]]
                names = mesh.get("extras", {}).get("targetNames", [])
                weights = node.get("weights", mesh.get("weights", [0.] * len(names)))
                require(target == owner and target.type == "MESH" and target.data.shape_keys
                        and names and len(names) == len(weights), "Cannot restore the retained body shape rest pose")
                select_face(target.data.shape_keys)
                for name, weight in zip(names, weights, strict=True):
                    key = target.data.shape_keys.key_blocks[name]
                    saved_controls.append((key, "value", key.value))
                    key.value = weight
                if len(paths) == 1:
                    continue
            translation, rotation, scale = body_rest_transform(
                target, index, document["nodes"][index], importer, target != owner)
            if target == owner and target.name not in facial:
                # A reflected transform can move a sign from one axis to
                # another with a compensating rotation. Restore the complete
                # equivalent TRS together, keeping facial joint slots intact.
                paths = {"translation", "rotation", "scale"}
                if target.rotation_mode != "QUATERNION":
                    prior = "rotation_axis_angle" if target.rotation_mode == "AXIS_ANGLE" else "rotation_euler"
                    saved_controls.append((target, prior, tuple(getattr(target, prior))))
                    saved_controls.append((target, "rotation_mode", target.rotation_mode))
                    target.rotation_mode = "QUATERNION"
            components = {"translation": ("location", translation), "scale": ("scale", scale)}
            if target.rotation_mode == "QUATERNION":
                components["rotation"] = "rotation_quaternion", rotation
            elif target.rotation_mode == "AXIS_ANGLE":
                axis, angle = rotation.to_axis_angle()
                components["rotation"] = "rotation_axis_angle", (angle, *axis)
            else:
                components["rotation"] = "rotation_euler", rotation.to_euler(target.rotation_mode)
            # glTF TRS already includes Blender's object delta transforms.
            # Neutralize only the replaced channels on this temporary replay.
            if target == owner:
                for path, field, neutral in (("translation", "delta_location", (0., 0., 0.)),
                                             ("scale", "delta_scale", (1., 1., 1.)),
                                             ("rotation", "delta_rotation_euler", (0., 0., 0.)),
                                             ("rotation", "delta_rotation_quaternion", (1., 0., 0., 0.))):
                    if path in paths:
                        saved_controls.append((target, field, tuple(getattr(target, field))))
                        setattr(target, field, neutral)
            for path in paths - {"weights"}:
                field, value = components[path]
                saved_controls.append((target, field, tuple(getattr(target, field))))
                setattr(target, field, value)

    try:
        for obj in objects:
            rigs = [m.object for m in obj.modifiers if m.type == "ARMATURE" and m.object and m.show_viewport]
            for ancestor in [obj, *rigs]:
                while ancestor:
                    select_face(ancestor)
                    ancestor = ancestor.parent
            if obj.data.shape_keys:
                select_face(obj.data.shape_keys)
        bpy.context.view_layer.update()
        yield action
    finally:
        for target, field, value in reversed(saved_controls):
            setattr(target, field, value)
        for owner, (previous, slot, use_nla) in saved_actions.items():
            owner.animation_data.action = previous
            owner.animation_data.use_nla = use_nla
            if slot:
                owner.animation_data.action_slot = slot
        scene.frame_set(saved_frame[0], subframe=saved_frame[1])


def check_native_motion(document, activity, clip, geometry, importer=None, expected=None):
    """Measure combined movement on the selected rigid and skinned triangles."""
    import bpy

    scene = bpy.context.scene
    objects = {}
    for index, tracks in activity.items():
        if not tracks["lanes"]:
            continue
        if importer:
            matches = [v.blender_object for v in importer.vnodes.values()
                       if v.mesh_node_idx == index and v.blender_object is not None]
            require(len(matches) == 1, "Facial sampling lost the imported attachment")
            obj = matches[0]
        else:
            obj = scene.objects.get(document["nodes"][index]["name"])
        require(obj and obj.type == "MESH" and obj.data.shape_keys, "Facial sampling lost the shape owner")
        objects[index] = obj
    if not objects:
        return []
    observations = []
    remaining = 20_000_000
    index_budget = 20_000_000
    sample_budget = 8192
    fps = scene.render.fps / scene.render.fps_base
    if expected is not None:
        require(isinstance(expected, list) and 0 < len(expected) <= sum(len(activity[i]["lanes"]) for i in objects),
                "Fresh import changed the number of sampled facial poses")

    def set_time(time):
        frame = offset + geometry.float32(time * fps)
        whole = math.floor(frame)
        scene.frame_set(whole, subframe=frame - whole)

    def world_points(obj):
        nonlocal remaining
        count = len(obj.data.vertices)
        remaining -= count
        require(remaining >= 0, "Facial sampling exceeds its native vertex budget")
        evaluated = obj.evaluated_get(bpy.context.evaluated_depsgraph_get())
        mesh = evaluated.to_mesh()
        try:
            require(len(mesh.vertices) == count, "Facial sampling changed its admitted vertex rows")
            # Keep Blender's own float32 transformation and bound storage to
            # three floats per admitted vertex, independently of seam splits.
            matrix = evaluated.matrix_world
            result = array("f")
            for vertex in mesh.vertices:
                result.extend(matrix @ vertex.co)
            require(all(math.isfinite(v) and abs(v) <= 1e7 for v in result),
                    "Facial sampling produced invalid world coordinates")
            return result
        finally:
            evaluated.to_mesh_clear()

    def select_point(tracks, start, end, held):
        nonlocal index_budget
        ids, triangles = tracks["sourceRows"], tracks["triangleRows"]
        index_budget -= len(triangles)
        require(index_budget >= 0, "Facial sampling exceeds its native triangle index budget")
        requested = None
        if expected is not None:
            source = expected[len(observations)]
            require(isinstance(source, dict) and type(source.get("importedVertex")) is int
                    and 0 <= source["importedVertex"] < len(ids) and type(source.get("sourceVertex")) is int
                    and ids[source["importedVertex"]] == source["sourceVertex"],
                    "Fresh import changed the selected split vertex")
            requested = source["importedVertex"]

        def position(points, index):
            row = index if importer else ids[index]
            require(0 <= row < len(points) // 3, "Facial sampling changed its admitted vertex rows")
            return tuple(points[3 * row:3 * row + 3])

        # Select by observed motion on a nondegenerate triangle, independent
        # of triangle traversal. The fresh import replays that exact split row.
        best = None
        for offset in range(0, len(triangles), 3):
            triangle = triangles[offset:offset + 3]
            if requested is not None and requested not in triangle:
                continue
            points = [position(end, index) for index in triangle]
            if not geometry.triangle_contributes(points):
                continue
            for index, last in zip(triangle, points, strict=True):
                if requested is not None and index != requested:
                    continue
                first, frozen = position(start, index), position(held, index)
                if first == last or frozen == last:
                    continue
                candidate = (math.dist(last, frozen), math.dist(last, first), last, first, frozen, ids[index], index)
                if best is None or candidate > best:
                    best = candidate
        return best

    with face_playback(document, clip, objects.values(), importer) as action:
        offset = action.frame_range[0] if importer else 0.
        for index, obj in objects.items():
            node, tracks = document["nodes"][index], activity[index]
            owner = obj.data.shape_keys
            state = owner.animation_data
            require(state and state.action == action and state.action_slot,
                    "Facial sampling needs the bound native face action")
            names = document["meshes"][node["mesh"]]["extras"]["targetNames"]
            keys = [owner.key_blocks[name] for name in names]
            require(not any(owner.key_blocks[name].mute for name in tracks["lanes"]),
                    "Facial sampling found a muted animated shape")
            covered = set()
            for witness in geometry.motion_candidates(tracks, covered):
                samples = witness["halfKeyIndices"]
                if expected is not None:
                    require(len(observations) < len(expected) and isinstance(expected[len(observations)], dict),
                            "Fresh import lost the selected facial sample")
                    source = expected[len(observations)]
                    # Use the exact editable ordinal even on the diagnostic
                    # stretched clock. Do not substitute a neighbouring pose.
                    if source.get("node") != index or source.get("halfKeyIndices") != samples:
                        continue
                sample_budget -= 1
                require(sample_budget >= 0, "Facial sampling exceeds its native pose budget")
                first = witness["first"]
                changing = witness["start"] != witness["end"]
                if changing:
                    set_time(witness["start"])
                    before = world_points(obj)
                    first = tuple(key.value for key in keys)
                set_time(witness["end"])
                after = world_points(obj)
                last = tuple(key.value for key in keys)
                require(all(abs(a - b) <= .001 for actual, expected in ((first, witness["first"]), (last, witness["last"]))
                            for a, b in zip(actual, expected, strict=True)),
                        "Facial sample differs from its delivered weights")
                # At this joint pose replay the previous complete weight vector.
                slot = state.action_slot
                try:
                    state.action = None
                    for key, value in zip(keys, first, strict=True):
                        key.value = value
                    held = world_points(obj)
                finally:
                    for key, value in zip(keys, last, strict=True):
                        key.value = value
                    state.action = action
                    state.action_slot = slot
                point = select_point(tracks, before if changing else held, after, held)
                if point is None and expected is None:
                    continue
                require(point is not None,
                        "Combined facial motion is unresolved in Blender world coordinates: " + node["name"])
                distance, _, last_point, first_point, frozen_point, source_row, imported_row = point
                covered.update(witness["lanes"])
                observations.append({"node": index, "comparison": "transition" if changing else "rest",
                                     "halfKeyIndices": samples, "sourceVertex": source_row,
                                     "importedVertex": imported_row, "start": list(first_point),
                                     "held": list(frozen_point), "end": list(last_point),
                                     "combinedDistanceMeters": distance})
            require(covered == tracks["lanes"].keys(),
                    "Combined facial motion is unresolved in Blender world coordinates: " + node["name"])
    require(expected is None or len(expected) == len(observations),
            "Fresh import changed the number of sampled facial poses")
    return observations


def compare_native_motion(expected, observed):
    """Compare the privately recorded combined samples on the exact selected split vertices."""
    require(isinstance(expected, list) and len(expected) == len(observed),
            "Fresh import changed the number of sampled facial poses")
    maximum = 0.
    for source, sample in zip(expected, observed, strict=True):
        require(isinstance(source, dict) and source.keys() == sample.keys() and
                all(source[key] == sample[key] for key in ("node", "comparison", "halfKeyIndices",
                                                            "sourceVertex", "importedVertex")),
                "Fresh import changed the selected facial sample")
        for pose in ("start", "held", "end"):
            point = source[pose]
            require(isinstance(point, list) and len(point) == 3
                    and all(type(value) in (int, float) and math.isfinite(value) for value in point),
                    "Invalid editable facial sample")
            maximum = max(maximum, math.dist(point, sample[pose]))
        require(source["combinedDistanceMeters"] == math.dist(source["held"], source["end"]) > 0,
                "Invalid editable combined motion distance")
    # Absolute metres. Large world translations must not enlarge this budget.
    require(maximum <= 2e-6, "Fresh facial world sample differs from the editable actor")
    return {"sampledMotion": observed, "maxWorldSampleErrorMeters": maximum,
            "peakCombinedDistanceMeters": max((s["combinedDistanceMeters"] for s in observed), default=0.)}


def bind_transforms(document, binary, node, importer, geometry):
    """Express the source-checked inverse binds in the fresh import's armature space."""
    import numpy as np

    skin = document["skins"][node["skin"]]
    matrices = data_rows(document, binary, skin["inverseBindMatrices"], len(skin["joints"]), "MAT4",
                         {5126: "f"}, geometry)
    return np.asarray([importer.vnodes[joint].bind_arma_mat @ importer.matrix_gltf_to_blender(row)
                       for joint, row in zip(skin["joints"], matrices, strict=True)], dtype=np.float32)


def imported_coordinates(points, count):
    import numpy as np

    require(len(points) == count, "Fresh import changed the split mesh vertex count")
    values = np.empty(count * 3, dtype=np.float32)
    points.foreach_get("co", values)
    return values.reshape(count, 3)


def check_imported(document, binary, bindings, curves, importer, evidence, geometry, glb):
    """Reconstruct Blender's split rows from the independently source-verified raw data."""
    import numpy as np

    activity = geometry.delivered_activity(document, binary, bindings, curves, glb)
    active = {(node, name) for node, tracks in activity.items() for name in tracks["lanes"]}
    reported = evidence["animatedTargets"]
    require(isinstance(reported, list) and len(reported) == len(active)
            and all(isinstance(row, dict) and set(row) == {"node", "name"} and type(row["node"]) is int
                    and isinstance(row["name"], str) for row in reported)
            and {(row["node"], row["name"]) for row in reported} == active,
            "Baked morph activity differs from the delivered weights")
    moved = set()
    checked = 0
    for index, node in enumerate(document["nodes"]):
        if "mesh" not in node:
            continue
        mesh = document["meshes"][node["mesh"]]
        names = mesh.get("extras", {}).get("targetNames", [])
        matches = [v.blender_object for v in importer.vnodes.values()
                   if v.mesh_node_idx == index and v.blender_object is not None]
        require(len(matches) == 1 and matches[0].type == "MESH" and importer.data.nodes[index].mesh == node["mesh"],
                "Fresh import lost an admitted mesh instance")
        data = matches[0].data
        keys = data.shape_keys
        require((not names and not keys) or (keys and keys.use_relative and
                [key.name for key in keys.key_blocks if key != keys.reference_key] == names),
                "Fresh import changed the actor's morph registry")
        count = len(data.vertices)
        require(0 < count * (1 + len(names)) <= geometry.MAX_ROWS, "Fresh mesh exceeds the shape row budget")
        basis = imported_coordinates(keys.reference_key.points if keys else data.vertices, count)
        shapes = []
        for name in names:
            key = keys.key_blocks[name]
            require(key.relative_key == keys.reference_key and not key.vertex_group and not key.mute,
                    "Fresh morph target changed its relative basis or mask")
            shapes.append(imported_coordinates(key.points, count))
        joints = bind_transforms(document, binary, node, importer, geometry) if "skin" in node else None
        start = 0
        for primitive in mesh["primitives"]:
            attrs = primitive["attributes"]
            positions = geometry.vectors(document, binary, attrs["POSITION"], geometry.MAX_ROWS)
            # Topology rejects unused rows. Blender 4.5 concatenates every
            # primitive's rows in order, retaining distinct seam vertices.
            geometry.topology(document, binary, primitive, len(positions), geometry.MAX_ROWS)
            end = start + len(positions)
            require(end <= count, "Fresh import merged mesh rows")
            base = np.asarray(positions, dtype=np.float32)
            if joints is not None:
                ids, weights = influences(document, binary, attrs, len(positions), geometry)
                blend = np.zeros((len(positions), 4, 4), dtype=np.float32)
                total = np.zeros(len(positions), dtype=np.float32)
                for slot, values in zip(np.asarray(ids).T, np.asarray(weights, dtype=np.float32).T, strict=True):
                    blend += values[:, None, None] * joints[slot]
                    total += values
                blend /= total[:, None, None]
            for target, actual in enumerate([basis, *shapes]):
                expected = base
                if target:
                    delta = geometry.vectors(document, binary, primitive["targets"][target - 1].get("POSITION"),
                                             len(positions), zero=True)
                    expected = base + np.asarray(delta, dtype=np.float32)
                expected = expected[:, [0, 2, 1]].copy()
                expected[:, 1] *= -1
                if joints is not None:
                    expected = (blend[:, :3, :3] @ expected[:, :, None])[:, :, 0] + blend[:, :3, 3]
                require(np.isfinite(expected).all() and np.array_equal(actual[start:end], expected),
                        "Fresh imported coordinates differ from the admitted source: " + node["name"] +
                        " / " + (names[target - 1] if target else "basis"))
                if target and np.any(actual[start:end] != basis[start:end]):
                    moved.add((index, names[target - 1]))
                checked += len(positions)
            start = end
        require(start == count, "Fresh import added unrelated mesh rows")
    require(active <= moved, "Fresh import lost an active target's deformation")
    return {"animatedTargets": len(active), "importedPositionRows": checked}
