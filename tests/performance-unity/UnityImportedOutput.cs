using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
#if UNITY_EDITOR
using UnityEditor;
#endif
using UnityEngine;

namespace Bubo.Performance.UnityQualification
{
    internal static class UnityImportedOutput
    {
        internal const string Schema = "bubo-unity-imported-output/v1";

        [Serializable] internal sealed class Snapshot
        {
            public string schemaVersion = Schema, hierarchySha256, forgeIdleSha256;
            public bool forgeIdlePresent;
            public int forgeIdleBindings, forgeIdleKeys;
            public RendererObservation[] renderers;
        }

        [Serializable] internal sealed class RendererObservation
        {
            public string path, kind, geometrySha256, bindingSha256;
            public int node, ordinal, vertices, submeshes;
        }

#if UNITY_EDITOR
        internal static Snapshot Observe(GameObject prefab, AnimationClip body)
        {
            var result = ObserveGeometry(prefab);
            result.forgeIdlePresent = body;
            result.forgeIdleSha256 = BodyHash(body, result);
            return result;
        }
#endif

        private static Snapshot ObserveGeometry(GameObject prefab)
        {
            var root = prefab.transform;
            var nodes = root.GetComponentsInChildren<Transform>(true);
            Check(nodes.Length > 0 && nodes.Length <= 256, "Imported hierarchy exceeds the qualification bound.");
            var ids = nodes.Select((node, index) => (node, index)).ToDictionary(row => row.node, row => row.index);
            var result = new Snapshot { hierarchySha256 = Hash(writer =>
            {
                writer.Write(nodes.Length);
                foreach (var node in nodes)
                {
                    Text(writer, node.name);
                    writer.Write(node == root ? -1 : ids[node.parent]);
                    writer.Write(node == root ? 0 : node.GetSiblingIndex());
                    writer.Write(node.gameObject.activeSelf);
                    Vec(writer, node.localPosition);
                    Vec(writer, node.localRotation);
                    Vec(writer, node.localScale);
                }
            }) };
            var knownMeshes = new Dictionary<Mesh, string>();
            var renderers = new List<RendererObservation>();
            foreach (var node in nodes)
            {
                var local = node.GetComponents<Renderer>();
                for (var ordinal = 0; ordinal < local.Length; ordinal++)
                {
                    Check(renderers.Count < 256, "Imported renderer inventory exceeds the qualification bound.");
                    var renderer = local[ordinal];
                    var skinned = renderer as SkinnedMeshRenderer;
                    var mesh = skinned ? skinned.sharedMesh : node.GetComponent<MeshFilter>()?.sharedMesh;
                    Check((skinned || renderer is MeshRenderer) && mesh && mesh.isReadable,
                          "The imported fixture needs readable static or skinned geometry for every renderer.");
                    if (!knownMeshes.TryGetValue(mesh, out var geometry))
                    {
                        Check(knownMeshes.Count < 128, "Imported mesh inventory exceeds the qualification bound.");
                        geometry = MeshHash(mesh);
                        knownMeshes.Add(mesh, geometry);
                    }
                    var observation = new RendererObservation {
                        path = TransformPath(node, root), kind = renderer.GetType().FullName,
                        node = ids[node], ordinal = ordinal, vertices = mesh.vertexCount, submeshes = mesh.subMeshCount,
                        geometrySha256 = geometry
                    };
                    observation.bindingSha256 = RendererHash(renderer, skinned, mesh, observation, ids);
                    renderers.Add(observation);
                }
            }
            Check(renderers.Count > 0, "Imported hierarchy has no actual renderers.");
            result.renderers = renderers.ToArray();
            return result;
        }

        internal static void VerifyPackedGeometry(GameObject prefab, Snapshot reviewed)
        {
            Check(reviewed != null && reviewed.schemaVersion == Schema && reviewed.renderers != null,
                  "The packed fixture lacks its reviewed Editor geometry fingerprint.");
            var actual = ObserveGeometry(prefab);
            Check(actual.hierarchySha256 == reviewed.hierarchySha256 && actual.renderers.Length == reviewed.renderers.Length
                  && actual.renderers.Zip(reviewed.renderers, (left, right) => right != null
                      && left.geometrySha256 == right.geometrySha256 && left.bindingSha256 == right.bindingSha256).All(equal => equal),
                  "The packed actor hierarchy, renderer bindings or mesh data differ from the reviewed import.");
        }

        internal static string TransformPath(Transform node, Transform root)
        {
            var names = new Stack<string>();
            while (node && node != root)
            {
                names.Push(node.name);
                node = node.parent;
            }
            Check(node == root, "An imported transform has no path within the verified actor.");
            return string.Join("/", names);
        }

        internal static string Digest(Snapshot snapshot)
        {
            var text = Schema + "\n" + snapshot.hierarchySha256 + "\n" + snapshot.forgeIdleSha256 + "\n"
                + (snapshot.forgeIdlePresent ? "1" : "0") + " "
                + snapshot.forgeIdleBindings.ToString(CultureInfo.InvariantCulture) + " "
                + snapshot.forgeIdleKeys.ToString(CultureInfo.InvariantCulture) + "\n"
                + string.Concat(snapshot.renderers.Select(renderer => renderer.geometrySha256 + " " + renderer.bindingSha256 + "\n"));
            using (var hash = SHA256.Create())
                return Hex(hash.ComputeHash(Encoding.UTF8.GetBytes(text)));
        }

        private static string RendererHash(Renderer renderer, SkinnedMeshRenderer skin, Mesh mesh,
                                           RendererObservation observation, Dictionary<Transform, int> nodes)
        {
            return Hash(writer =>
            {
                Text(writer, observation.path);
                Text(writer, observation.kind);
                writer.Write(observation.node);
                writer.Write(observation.ordinal);
                writer.Write(observation.vertices);
                writer.Write(observation.submeshes);
                writer.Write(renderer.enabled);
                var materials = renderer.sharedMaterials;
                Check(materials.Length <= 128, "Imported material slots exceed the qualification bound.");
                writer.Write(materials.Length);
                foreach (var material in materials)
                {
                    Text(writer, material ? material.name : "");
                    Text(writer, material && material.shader ? material.shader.name : "");
                }
                if (!skin) return;
                writer.Write(NodeId(skin.rootBone, nodes));
                var bones = skin.bones;
                Check(bones.Length <= 256, "Imported skin bone inventory exceeds the qualification bound.");
                writer.Write(bones.Length);
                foreach (var bone in bones) writer.Write(NodeId(bone, nodes));
                writer.Write((int)skin.quality);
                Vec(writer, skin.localBounds.center);
                Vec(writer, skin.localBounds.extents);
                for (var index = 0; index < mesh.blendShapeCount; index++)
                    writer.Write(skin.GetBlendShapeWeight(index));
            });
        }

        private static int NodeId(Transform node, Dictionary<Transform, int> nodes)
        {
            if (!node) return -1;
            Check(nodes.TryGetValue(node, out var identity), "An imported skin refers outside its own hierarchy.");
            return identity;
        }

        private static string MeshHash(Mesh mesh)
        {
            Check(mesh.vertexCount > 0 && mesh.vertexCount <= 65000 && mesh.subMeshCount > 0 && mesh.subMeshCount <= 128,
                  "Imported mesh exceeds the qualification geometry bounds.");
            return Hash(writer =>
            {
                Text(writer, mesh.name);
                writer.Write(mesh.vertexCount);
                writer.Write((int)mesh.indexFormat);
                var attributes = mesh.GetVertexAttributes();
                writer.Write(attributes.Length);
                foreach (var attribute in attributes)
                {
                    writer.Write((int)attribute.attribute);
                    writer.Write((int)attribute.format);
                    writer.Write(attribute.dimension);
                    writer.Write(attribute.stream);
                }
                VectorRows(writer, mesh.vertices);
                VectorRows(writer, mesh.normals);
                var tangents = mesh.tangents;
                writer.Write(tangents.Length);
                foreach (var tangent in tangents) Vec(writer, tangent);
                var colors = mesh.colors;
                writer.Write(colors.Length);
                foreach (var color in colors) Vec(writer, new Vector4(color.r, color.g, color.b, color.a));
                var uvs = new List<Vector4>();
                for (var channel = 0; channel < 8; channel++)
                {
                    mesh.GetUVs(channel, uvs);
                    writer.Write(uvs.Count);
                    foreach (var uv in uvs) Vec(writer, uv);
                }
                Vec(writer, mesh.bounds.center);
                Vec(writer, mesh.bounds.extents);
                writer.Write(mesh.subMeshCount);
                for (var index = 0; index < mesh.subMeshCount; index++)
                {
                    Check(mesh.GetIndexCount(index) <= 200000, "Imported submesh index inventory exceeds its bound.");
                    var submesh = mesh.GetSubMesh(index);
                    writer.Write((int)submesh.topology);
                    writer.Write(submesh.baseVertex);
                    writer.Write(submesh.firstVertex);
                    writer.Write(submesh.vertexCount);
                    Vec(writer, submesh.bounds.center);
                    Vec(writer, submesh.bounds.extents);
                    var indices = mesh.GetIndices(index, true);
                    writer.Write(indices.Length);
                    foreach (var vertex in indices) writer.Write(vertex);
                }
                WriteSkin(writer, mesh);
                WriteMorphs(writer, mesh);
            });
        }

        private static void WriteSkin(BinaryWriter writer, Mesh mesh)
        {
            var bindposes = mesh.bindposes;
            Check(bindposes.Length <= 256, "Imported skin bind poses exceed their bound.");
            writer.Write(bindposes.Length);
            foreach (var pose in bindposes)
                for (var field = 0; field < 16; field++) writer.Write(pose[field]);
            var influences = mesh.GetBonesPerVertex();
            writer.Write(influences.Length);
            foreach (var count in influences) writer.Write(count);
            var weights = mesh.GetAllBoneWeights();
            Check(weights.Length <= 1024 * 1024, "Imported per-vertex skin influence inventory exceeds its bound.");
            writer.Write(weights.Length);
            foreach (var weight in weights)
            {
                writer.Write(weight.boneIndex);
                writer.Write(weight.weight);
            }
        }

        private static void WriteMorphs(BinaryWriter writer, Mesh mesh)
        {
            Check(mesh.blendShapeCount <= 512, "Imported blend-shape inventory exceeds its bound.");
            writer.Write(mesh.blendShapeCount);
            if (mesh.blendShapeCount == 0) return;
            var deltas = new Vector3[mesh.vertexCount];
            var normals = new Vector3[mesh.vertexCount];
            var tangents = new Vector3[mesh.vertexCount];
            var budget = 2_000_000L;
            for (var shape = 0; shape < mesh.blendShapeCount; shape++)
            {
                Text(writer, mesh.GetBlendShapeName(shape));
                var frames = mesh.GetBlendShapeFrameCount(shape);
                budget -= (long)frames * mesh.vertexCount;
                Check(frames > 0 && budget >= 0, "Imported blend-shape frame inventory exceeds its bound.");
                writer.Write(frames);
                for (var frame = 0; frame < frames; frame++)
                {
                    writer.Write(mesh.GetBlendShapeFrameWeight(shape, frame));
                    Array.Clear(deltas, 0, deltas.Length);
                    Array.Clear(normals, 0, normals.Length);
                    Array.Clear(tangents, 0, tangents.Length);
                    mesh.GetBlendShapeFrameVertices(shape, frame, deltas, normals, tangents);
                    VectorRows(writer, deltas);
                    VectorRows(writer, normals);
                    VectorRows(writer, tangents);
                }
            }
        }

#if UNITY_EDITOR
        private static string BodyHash(AnimationClip clip, Snapshot result)
        {
            return Hash(writer =>
            {
                writer.Write(clip != null);
                if (!clip) return;
                Text(writer, clip.name);
                writer.Write(clip.frameRate);
                writer.Write(clip.length);
                writer.Write((int)clip.wrapMode);
                writer.Write(clip.legacy);
                writer.Write(clip.isLooping);
                var curves = Ordered(AnimationUtility.GetCurveBindings(clip));
                var objects = Ordered(AnimationUtility.GetObjectReferenceCurveBindings(clip));
                result.forgeIdleBindings = curves.Length + objects.Length;
                Check(result.forgeIdleBindings <= 2048, "Imported body curve binding inventory exceeds its bound.");
                writer.Write(curves.Length);
                foreach (var binding in curves)
                {
                    WriteBinding(writer, binding);
                    var curve = AnimationUtility.GetEditorCurve(clip, binding);
                    Check(curve != null && result.forgeIdleKeys + curve.length <= 100000,
                          "Missing or oversized imported body key curve.");
                    result.forgeIdleKeys += curve.length;
                    writer.Write((int)curve.preWrapMode);
                    writer.Write((int)curve.postWrapMode);
                    writer.Write(curve.length);
                    foreach (var key in curve.keys)
                    {
                        writer.Write(key.time);
                        writer.Write(key.value);
                        writer.Write(key.inTangent);
                        writer.Write(key.outTangent);
                        writer.Write(key.inWeight);
                        writer.Write(key.outWeight);
                        writer.Write((int)key.weightedMode);
                    }
                }
                writer.Write(objects.Length);
                foreach (var binding in objects)
                {
                    WriteBinding(writer, binding);
                    var keys = AnimationUtility.GetObjectReferenceCurve(clip, binding);
                    Check(result.forgeIdleKeys + keys.Length <= 100000, "Imported body reference key inventory exceeds its bound.");
                    result.forgeIdleKeys += keys.Length;
                    writer.Write(keys.Length);
                    foreach (var key in keys)
                    {
                        writer.Write(key.time);
                        WriteAsset(writer, key.value);
                    }
                }
                var events = AnimationUtility.GetAnimationEvents(clip);
                Check(events.Length <= 1024, "Imported body event inventory exceeds its bound.");
                writer.Write(events.Length);
                foreach (var item in events)
                {
                    writer.Write(item.time);
                    Text(writer, item.functionName);
                    Text(writer, item.stringParameter);
                    writer.Write(item.intParameter);
                    writer.Write(item.floatParameter);
                    writer.Write((int)item.messageOptions);
                    WriteAsset(writer, item.objectReferenceParameter);
                }
            });
        }

        private static EditorCurveBinding[] Ordered(EditorCurveBinding[] bindings) =>
            bindings.OrderBy(binding => binding.path, StringComparer.Ordinal)
                .ThenBy(binding => binding.type.FullName, StringComparer.Ordinal)
                .ThenBy(binding => binding.propertyName, StringComparer.Ordinal).ToArray();

        private static void WriteBinding(BinaryWriter writer, EditorCurveBinding binding)
        {
            Text(writer, binding.path);
            Text(writer, binding.type.FullName);
            Text(writer, binding.propertyName);
            writer.Write(binding.isDiscreteCurve);
            writer.Write(binding.isPPtrCurve);
            writer.Write(binding.isSerializeReferenceCurve);
        }

        private static void WriteAsset(BinaryWriter writer, UnityEngine.Object value)
        {
            writer.Write(value != null);
            if (!value) return;
            Check(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(value, out var guid, out long identity),
                  "Imported body clip references an unidentified asset.");
            Text(writer, guid);
            writer.Write(identity);
        }

#endif

        private static string Hash(Action<BinaryWriter> write)
        {
            using (var hash = SHA256.Create())
            using (var stream = new CryptoStream(Stream.Null, hash, CryptoStreamMode.Write))
            using (var writer = new BinaryWriter(stream, Encoding.UTF8))
            {
                write(writer);
                writer.Flush();
                stream.FlushFinalBlock();
                return Hex(hash.Hash);
            }
        }

        private static string Hex(byte[] value) => BitConverter.ToString(value).Replace("-", "").ToLowerInvariant();
        private static void Text(BinaryWriter writer, string value) => writer.Write(value ?? "");

        private static void VectorRows(BinaryWriter writer, Vector3[] rows)
        {
            writer.Write(rows.Length);
            foreach (var row in rows) Vec(writer, row);
        }

        private static void Vec(BinaryWriter writer, Vector3 value)
        {
            writer.Write(value.x);
            writer.Write(value.y);
            writer.Write(value.z);
        }

        private static void Vec(BinaryWriter writer, Vector4 value)
        {
            writer.Write(value.x);
            writer.Write(value.y);
            writer.Write(value.z);
            writer.Write(value.w);
        }

        private static void Vec(BinaryWriter writer, Quaternion value) => Vec(writer, new Vector4(value.x, value.y, value.z, value.w));

        private static void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
        }
    }
}
