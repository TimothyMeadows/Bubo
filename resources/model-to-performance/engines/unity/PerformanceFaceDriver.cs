using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using UnityEngine;

namespace Bubo.Performance.Unity
{
    // The game samples this mask after its body Animator and owns the audio lifecycle.
    public sealed class PerformanceFaceDriver : MonoBehaviour
    {
        [Serializable]
        public sealed class Route
        {
            public string id, sourceNodeName, sourceTargetName, morphName;
            public int node, primitive, sourceTargetIndex;
            public SkinnedMeshRenderer renderer;
            public Mesh importedMesh;
            public Transform bone;
            public Quaternion importedBoneRest = Quaternion.identity;
            // Maps the source bone's axial rotation coordinates into the imported bone.
            public Quaternion axialBasis = Quaternion.identity;
            // Unity skin weights often use 0..100. Use the actual importer scale.
            public float morphScale = 100;
            internal Route Snapshot() => (Route)MemberwiseClone();
        }

        [Serializable] private sealed class Clock { public int rate; public string length; }
        [Serializable] private sealed class Packet
        {
            public string schemaVersion, packageSha256, rigFingerprint, clip;
            public Clock clock;
            public Channel[] channels;
        }

        [Serializable] private sealed class Channel
        {
            public string id, kind, nodeName, name;
            public int node, primitive, targetIndex;
            public double[] times;
            public float[] weights, rotations, neutralQuaternion;
            public float neutral;
        }

        private sealed class BoundChannel
        {
            public Route route;
            public Channel source;
            public int morphIndex = -1;
            public Quaternion rest;
            public Quaternion[] rotations;
        }

        private readonly List<BoundChannel> channels = new List<BoundChannel>();
        private Transform actorRoot;
        private long length;
        private int rate;

        public void Bind(byte[] converted, string convertedSha256, string packageSha256, string rigFingerprint,
                         string clip, Transform actor, Route[] routes)
        {
            Check(channels.Count == 0 && actor && routes != null && converted != null &&
                  converted.Length > 0 && converted.Length <= 64 * 1024 * 1024, "Invalid binding inputs.");
            using (var sha = SHA256.Create())
            {
                var actual = BitConverter.ToString(sha.ComputeHash(converted)).Replace("-", "").ToLowerInvariant();
                Check(actual == convertedSha256, "Converted file differs from the host's evidence.");
            }
            var packet = JsonUtility.FromJson<Packet>(new UTF8Encoding(false, true).GetString(converted));
            Check(packet != null && packet.schemaVersion == "hephaera-performance-native-curves/v1" &&
                  packageSha256?.Length == 64 && rigFingerprint?.Length == 64 && !string.IsNullOrWhiteSpace(clip) &&
                  packet.packageSha256 == packageSha256 && packet.rigFingerprint == rigFingerprint && packet.clip == clip &&
                  packet.clock != null && packet.clock.rate > 0 && packet.clock.rate <= 1000000000 &&
                  packet.channels != null && packet.channels.Length > 0 && packet.channels.Length <= 512 &&
                  packet.channels.Length == routes.Length, "Native performance differs from the reviewed receipt.");
            Check(long.TryParse(packet.clock.length, NumberStyles.None, CultureInfo.InvariantCulture, out var count) &&
                  count > 0 && count <= (long)packet.clock.rate * 3600 &&
                  count.ToString(CultureInfo.InvariantCulture) == packet.clock.length, "Invalid performance clock.");

            var newChannels = new List<BoundChannel>();
            var meshSlots = new Dictionary<(SkinnedMeshRenderer, int), BoundChannel>();
            var boneSlots = new HashSet<Transform>();
            var sampleCount = 0L;
            for (var index = 0; index < routes.Length; index++)
            {
                var route = routes[index];
                var source = packet.channels[index];
                Check(route != null && source != null && !string.IsNullOrWhiteSpace(source.id) && source.id == route.id &&
                      source.node >= 0 && source.node == route.node && source.nodeName == route.sourceNodeName &&
                      source.name == route.sourceTargetName && source.times != null && source.times.Length > 1,
                      "A route changed its exported face binding.");
                sampleCount += source.times.Length;
                Check(sampleCount <= 1200000, "Face key budget exceeded.");
                var previous = -1.0;
                foreach (var time in source.times)
                {
                    Check(!double.IsNaN(time) && !double.IsInfinity(time) && time >= 0 && time > previous,
                          "Expected strictly ordered finite key times.");
                    previous = time;
                }
                var tolerance = Math.Max(1.0 / packet.clock.rate, 1e-6);
                Check(source.times[0] <= tolerance && Math.Abs(previous - count / (double)packet.clock.rate) <= tolerance,
                      "Face track does not span the reviewed clip.");

                var entry = new BoundChannel { route = route.Snapshot(), source = source };
                if (source.kind == "shapeKeyWeight")
                {
                    Check(route.renderer && Owned(actor, route.renderer.transform) && route.importedMesh &&
                          route.renderer.sharedMesh == route.importedMesh && !string.IsNullOrWhiteSpace(route.morphName) &&
                          source.primitive >= 0 && source.primitive == route.primitive && source.targetIndex >= 0 &&
                          source.targetIndex == route.sourceTargetIndex && source.weights != null &&
                          source.weights.Length == source.times.Length && Finite(source.neutral) && Finite(route.morphScale) &&
                          route.morphScale > 0 && source.weights.All(value => Finite(value * route.morphScale)) &&
                          Finite(source.neutral * route.morphScale), "Invalid morph route or weight range.");
                    entry.morphIndex = route.importedMesh.GetBlendShapeIndex(route.morphName);
                    Check(entry.morphIndex >= 0 && route.importedMesh.GetBlendShapeName(entry.morphIndex) == route.morphName,
                          "The imported mesh lacks the selected morph.");
                    var frameCount = route.importedMesh.GetBlendShapeFrameCount(entry.morphIndex);
                    Check(frameCount > 0, "The imported morph lacks blend shape frames.");
                    var minimum = 0.0f;
                    var maximum = 0.0f;
                    for (var frame = 0; frame < frameCount; frame++)
                    {
                        var weight = route.importedMesh.GetBlendShapeFrameWeight(entry.morphIndex, frame);
                        Check(Finite(weight), "The imported morph has an invalid frame range.");
                        minimum = Math.Min(minimum, weight);
                        maximum = Math.Max(maximum, weight);
                    }
                    Check(WithinFrameRange(source.neutral * route.morphScale, minimum, maximum) &&
                          source.weights.All(weight => WithinFrameRange(weight * route.morphScale, minimum, maximum)),
                          "The face curve exceeds the imported morph frame range.");
                    var slot = (route.renderer, entry.morphIndex);
                    if (meshSlots.TryGetValue(slot, out var existing))
                    {
                        Check(existing.source.node == source.node && existing.source.id == source.id &&
                              existing.source.targetIndex == source.targetIndex && existing.source.neutral == source.neutral &&
                              existing.route.morphScale == route.morphScale && existing.source.times.SequenceEqual(source.times) &&
                              existing.source.weights.SequenceEqual(source.weights), "Conflicting routes target one imported morph.");
                        continue;
                    }
                    meshSlots.Add(slot, entry);
                }
                else
                {
                    Check(source.kind == "boneRotation" && route.bone && Owned(actor, route.bone) && route.bone != actor &&
                          boneSlots.Add(route.bone) && source.neutralQuaternion?.Length == 4 &&
                          source.rotations?.Length == 4 * source.times.Length && Unit(route.axialBasis) &&
                          Unit(route.importedBoneRest) && SameRotation(route.bone.localRotation, route.importedBoneRest),
                          "Invalid or conflicting imported bone route or changed local rest.");
                    entry.rest = route.importedBoneRest;
                    var sourceRest = ReadQuaternion(source.neutralQuaternion, 0);
                    var toTarget = route.axialBasis;
                    entry.rotations = new Quaternion[source.times.Length];
                    for (var key = 0; key < entry.rotations.Length; key++)
                    {
                        var delta = Quaternion.Inverse(sourceRest) * ReadQuaternion(source.rotations, 4 * key);
                        entry.rotations[key] = (entry.rest * toTarget * delta * Quaternion.Inverse(toTarget)).normalized;
                    }
                }
                newChannels.Add(entry);
            }
            channels.AddRange(newChannels);
            actorRoot = actor;
            rate = packet.clock.rate;
            length = count;
        }

        public void ApplyAtSample(long sample)
        {
            Check(actorRoot && channels.Count > 0 && sample >= 0 && sample <= length, "No bound face or sample outside the clip.");
            foreach (var entry in channels)
                Check(entry.morphIndex >= 0
                      ? entry.route.renderer && Owned(actorRoot, entry.route.renderer.transform) &&
                        entry.route.renderer.sharedMesh == entry.route.importedMesh
                      : entry.route.bone && Owned(actorRoot, entry.route.bone), "The imported face binding changed.");
            foreach (var entry in channels)
            {
                var curve = entry.source;
                var seconds = Math.Max(curve.times[0], Math.Min(curve.times[curve.times.Length - 1], sample / (double)rate));
                var found = Array.BinarySearch(curve.times, seconds);
                var right = found >= 0 ? found : ~found;
                var left = found >= 0 ? right : right - 1;
                var amount = left == right ? 0 : (float)((seconds - curve.times[left]) / (curve.times[right] - curve.times[left]));
                if (entry.morphIndex >= 0)
                    entry.route.renderer.SetBlendShapeWeight(entry.morphIndex,
                        Mathf.LerpUnclamped(curve.weights[left], curve.weights[right], amount) * entry.route.morphScale);
                else
                    entry.route.bone.localRotation = Quaternion.SlerpUnclamped(entry.rotations[left], entry.rotations[right], amount);
            }
        }

        public void ResetFace()
        {
            foreach (var entry in channels)
            {
                if (entry.morphIndex >= 0 && actorRoot && entry.route.renderer && Owned(actorRoot, entry.route.renderer.transform) &&
                    entry.route.renderer.sharedMesh == entry.route.importedMesh)
                    entry.route.renderer.SetBlendShapeWeight(entry.morphIndex, entry.source.neutral * entry.route.morphScale);
                else if (entry.morphIndex < 0 && actorRoot && entry.route.bone && Owned(actorRoot, entry.route.bone))
                    entry.route.bone.localRotation = entry.rest;
            }
        }

        public void Unbind() { ResetFace(); channels.Clear(); actorRoot = null; }
        private void OnDisable() { Unbind(); }
        private static bool Owned(Transform actor, Transform owner) => owner == actor || owner.IsChildOf(actor);
        private static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
        private static bool WithinFrameRange(float value, float min, float max) => value >= min - 0.0001f && value <= max + 0.0001f;
        private static bool Unit(Quaternion value) => Mathf.Abs(Quaternion.Dot(value, value) - 1) < 0.002f;
        private static bool SameRotation(Quaternion a, Quaternion b) => Mathf.Abs(Quaternion.Dot(a, b)) > 0.99999f;
        private static Quaternion ReadQuaternion(float[] data, int offset)
        {
            var value = new Quaternion(data[offset], data[offset + 1], data[offset + 2], data[offset + 3]);
            Check(Unit(value), "Invalid curve quaternion.");
            return value.normalized;
        }
        private static void Check(bool condition, string error)
        {
            if (!condition) throw new InvalidOperationException(error);
        }
    }
}
