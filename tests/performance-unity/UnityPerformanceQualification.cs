#if UNITY_EDITOR
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using UnityEditor;
using UnityEditor.AssetImporters;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace Bubo.Performance.UnityQualification
{
    using Bubo.Performance.Unity;

    public sealed class UnityPerformanceQualification : MonoBehaviour
    {
        private const string Assets = "Assets/BuboPerformanceQualification/";
        private const int Rate = 24000, Length = 48000, Trim = 1200;
        private const string FixtureId = "bubo-unity-performance-editor/v1";

        [Serializable] private sealed class Inputs
        {
            public string mode, editorVersion, seedSha256, packageSha256, glbSha256, rigFingerprint, clip;
            public string curvesSha256, driverSha256, fixtureSha256, routesSha256, audioSha256;
        }

        [Serializable] private sealed class Bindings
        {
            public string schemaVersion, importer, bodyRoot, hand, hammer;
            public float[] jawAxis;
            public Binding[] channels;
        }

        [Serializable] private sealed class Binding
        {
            public string id, sourceNodeName, sourceTargetName, path, morphName;
            public int node, primitive, sourceTargetIndex, submesh;
            public float morphScale;
            public float[] importedBoneRest, axialBasis;
        }

        [Serializable] private sealed class Node
        {
            public string path, mesh;
            public int submeshes;
            public Quaternion localRest;
            public string[] morphs;
        }

        [Serializable] private sealed class Report
        {
            public string schemaVersion = FixtureId, status = "passed", editorVersion, importer, importedAssetDigest;
            public Inputs inputs;
            public string[] clips, checks;
            public Node[] nodes;
            public int audioSampleRate, trim, playStart, pauseSample, resumedSample, seekStart, seekPlaybackSample, outputSampleRate;
            public int[] advancingSamples;
            public float[] peakWeights;
            public float signedJawDegrees;
        }

        [SerializeField] private GameObject imported;
        [SerializeField] private AnimationClip body;
        [SerializeField] private AudioClip dialogue;
        [SerializeField] private TextAsset converted;
        [SerializeField] private Inputs inputs;
        [SerializeField] private Bindings bindings;
        [SerializeField] private Report report;

        private sealed class Actor
        {
            public GameObject root;
            public Transform bodyRoot, hand, hammer, jaw;
            public PerformanceFaceDriver driver;
            public AudioSource audio;
            public Quaternion rest;
            public PerformanceFaceDriver.Route[] routes;
        }

        public static void Execute()
        {
            try
            {
                var input = Read<Inputs>("inputs.json");
                Require(Application.unityVersion == input.editorVersion, "Use the exact Editor pinned by the seed project.");
                VerifyFile("performance.glb", input.glbSha256);
                VerifyFile("curves.json", input.curvesSha256);
                VerifyFile("diagnostic.wav", input.audioSha256);
                VerifyFile("PerformanceFaceDriver.cs", input.driverSha256);
                VerifyFile("UnityPerformanceQualification.cs", input.fixtureSha256);
                AssetDatabase.ImportAsset(Assets + "performance.glb", ImportAssetOptions.ForceSynchronousImport);
                var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(Assets + "performance.glb");
                var importer = AssetImporter.GetAtPath(Assets + "performance.glb");
                Require(prefab && importer && importer is ScriptedImporter,
                        "The seed needs an offline GLB ScriptedImporter that creates a GameObject asset.");
                var modelClips = AssetDatabase.LoadAllAssetsAtPath(Assets + "performance.glb").OfType<AnimationClip>().ToArray();
                var metadata = new Report
                {
                    inputs = input, editorVersion = Application.unityVersion, importer = importer.GetType().FullName,
                    importedAssetDigest = AssetDatabase.GetAssetDependencyHash(Assets + "performance.glb").ToString(),
                    clips = modelClips.Select(clip => clip.name).ToArray(), nodes = Describe(prefab.transform)
                };
                if (input.mode == "inspect")
                {
                    metadata.checks = new[] { "actual-glb-import" };
                    Finish(metadata);
                    return;
                }
                Require(input.mode == "playback", "Unknown Unity qualification mode.");
                VerifyFile("routes.json", input.routesSha256);
                var routes = Read<Bindings>("routes.json");
                Require(routes.schemaVersion == "bubo-unity-performance-routes/v1" && routes.importer == metadata.importer
                        && routes.channels?.Length == 5 && routes.jawAxis?.Length == 3, "Supply five reviewed exact importer bindings.");
                var idle = modelClips.SingleOrDefault(clip => clip.name == "ForgeIdle");
                Require(idle && idle.length >= 1, "The imported GLB must retain its ForgeIdle AnimationClip.");
                var wav = AssetImporter.GetAtPath(Assets + "diagnostic.wav") as AudioImporter;
                Require(wav, "The diagnostic WAV did not import.");
                var settings = wav.defaultSampleSettings;
                settings.loadType = AudioClipLoadType.DecompressOnLoad;
                settings.compressionFormat = AudioCompressionFormat.PCM;
                settings.sampleRateSetting = AudioSampleRateSetting.PreserveSampleRate;
                wav.defaultSampleSettings = settings;
                wav.SaveAndReimport();
                var audio = AssetDatabase.LoadAssetAtPath<AudioClip>(Assets + "diagnostic.wav");
                var curves = AssetDatabase.LoadAssetAtPath<TextAsset>(Assets + "curves.json");
                Require(audio && audio.channels == 1 && audio.frequency == Rate && audio.samples == 50500 && curves,
                        "The native importer changed the verified PCM clock or omitted the curves.");
                var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                var host = new GameObject("Synthetic performance qualification");
                host.AddComponent<AudioListener>();
                var runner = host.AddComponent<UnityPerformanceQualification>();
                runner.imported = prefab;
                runner.body = idle;
                runner.dialogue = audio;
                runner.converted = curves;
                runner.inputs = input;
                runner.bindings = routes;
                runner.report = metadata;
                Require(EditorSceneManager.SaveScene(scene, Assets + "Qualification.unity"), "Could not save the disposable scene.");
                EditorApplication.EnterPlaymode();
            }
            catch (Exception error) { Fail(error); }
        }

        private IEnumerator Start()
        {
            var steps = Exercise();
            while (true)
            {
                bool more;
                try { more = steps.MoveNext(); }
                catch (Exception error) { Fail(error); more = false; }
                if (!more) yield break;
                yield return steps.Current;
            }
        }

        private IEnumerator Exercise()
        {
            var first = CreateActor(-2);
            var second = CreateActor(2);
            var wrongOwner = second.root.AddComponent<PerformanceFaceDriver>();
            Reject(() => wrongOwner.Bind(converted.bytes, inputs.curvesSha256, inputs.packageSha256, inputs.rigFingerprint,
                                         inputs.clip, second.root.transform, first.routes));
            Destroy(wrongOwner);

            body.SampleAnimation(first.root, 0);
            var initial = Equipment(first);
            body.SampleAnimation(first.root, 1);
            var animated = Equipment(first);
            Require(!SameMatrix(animated[2], initial[2]) && !SameMatrix(animated[3], initial[3]),
                    "The imported body action must actually move the hand and attached hammer.");
            Require(Quaternion.Angle(first.jaw.localRotation, ExpectedJaw(first, 24000)) > 0.5f,
                    "The native body clip did not exercise competing jaw ownership.");
            const int secondTick = 6000;
            Present(second, secondTick);
            first.driver.ApplyAtSample(24000);
            AssertEquipment(first, animated);
            report.peakWeights = VerifyPose(first, 24000);
            var relative = (Quaternion.Inverse(first.rest) * first.jaw.localRotation).normalized;
            var halfSine = Vector3.Dot(new Vector3(relative.x, relative.y, relative.z), JawAxis());
            report.signedJawDegrees = 2 * Mathf.Atan2(relative.w < 0 ? -halfSine : halfSine, Mathf.Abs(relative.w)) * Mathf.Rad2Deg;
            Require(Mathf.Abs(report.signedJawDegrees - 0.3f * Mathf.Rad2Deg) < 0.055f, "Unexpected signed jaw peak.");
            VerifyPose(second, secondTick);

            Require(first.audio.clip && AudioSettings.outputSampleRate > 0, "Unity has no active audio clock for this run.");
            first.audio.timeSamples = Trim;
            first.audio.Play();
            var until = Time.realtimeSinceStartupAsDouble + 4;
            var observed = new List<int>();
            var previous = Trim + 1200;
            while (observed.Count < 3 && Time.realtimeSinceStartupAsDouble < until)
            {
                var raw = first.audio.timeSamples;
                if (first.audio.isPlaying && raw > previous && raw < Trim + Length)
                {
                    observed.Add(raw);
                    Present(first, raw - Trim);
                    VerifyPose(second, secondTick);
                    previous = raw;
                }
                yield return null;
            }
            Require(observed.Count == 3, "The native AudioSource did not supply distinct advancing sample positions.");
            report.advancingSamples = observed.ToArray();
            report.playStart = observed[0];

            first.audio.Pause();
            yield return null;
            report.pauseSample = first.audio.timeSamples;
            var paused = report.pauseSample - Trim;
            Require(paused > 0 && paused < Length, "Pause did not retain an interior native audio position.");
            Present(first, paused);
            yield return new WaitForSecondsRealtime(0.15f);
            Require(first.audio.timeSamples == report.pauseSample && !first.audio.isPlaying, "Paused audio advanced.");
            VerifyPose(first, paused);
            first.audio.UnPause();
            until = Time.realtimeSinceStartupAsDouble + 4;
            while (first.audio.timeSamples <= report.pauseSample && Time.realtimeSinceStartupAsDouble < until) yield return null;
            report.resumedSample = first.audio.timeSamples;
            Require(first.audio.isPlaying && report.resumedSample > report.pauseSample
                    && report.resumedSample <= report.pauseSample + 4800 && report.resumedSample < Trim + Length,
                    "Resuming did not continue from the paused sample.");
            Present(first, report.resumedSample - Trim);

            const int sought = 24000;
            first.audio.Stop();
            first.audio.timeSamples = Trim + sought;
            report.seekStart = first.audio.timeSamples;
            Require(report.seekStart == Trim + sought, "Decoded PCM seek did not land on the requested offset.");
            Present(first, sought);
            first.audio.Play();
            until = Time.realtimeSinceStartupAsDouble + 4;
            while (first.audio.timeSamples <= Trim + sought && Time.realtimeSinceStartupAsDouble < until) yield return null;
            report.seekPlaybackSample = first.audio.timeSamples;
            Require(first.audio.isPlaying && report.seekPlaybackSample > Trim + sought && report.seekPlaybackSample <= Trim + sought + 4800,
                    "Playback did not continue from the decoded seek offset.");
            Present(first, report.seekPlaybackSample - Trim);
            VerifyPose(second, secondTick);

            first.audio.Stop();
            first.driver.enabled = false;
            Require(!first.audio.isPlaying && first.audio.timeSamples == 0, "Interrupt left stale audio playback state.");
            VerifyPose(first, 0);
            Reject(() => first.driver.ApplyAtSample(24000));
            Destroy(first.root);
            yield return null;
            Require(!first.root && !first.audio && !first.driver, "Retired actor retained state or audio ownership.");
            VerifyPose(second, secondTick);
            var replacement = CreateActor(-2);
            replacement.driver.ApplyAtSample(0);
            VerifyPose(replacement, 0);
            Require(!replacement.audio.isPlaying, "The replacement inherited the retired playback state.");
            second.driver.Unbind();
            replacement.driver.Unbind();
            VerifyPose(second, 0);
            VerifyPose(replacement, 0);
            Destroy(second.root);
            Destroy(replacement.root);
            yield return null;

            report.audioSampleRate = Rate;
            report.outputSampleRate = AudioSettings.outputSampleRate;
            report.trim = Trim;
            report.checks = new[] { "actual-glb-import", "split-primitive-deltas", "two-independent-actors", "body-root-hand-prop",
                "signed-jaw", "decoded-audio-clock", "pause", "resume", "seek", "interrupt", "actor-retirement-and-rebind" };
            Finish(report);
        }

        private Actor CreateActor(float x)
        {
            var model = Instantiate(imported);
            model.transform.position = new Vector3(x, 0, 0);
            foreach (var animator in model.GetComponentsInChildren<Animator>(true)) animator.enabled = false;
            foreach (var animation in model.GetComponentsInChildren<Animation>(true)) animation.enabled = false;
            var actor = new Actor
            {
                root = model, bodyRoot = Resolve(model.transform, bindings.bodyRoot), hand = Resolve(model.transform, bindings.hand),
                hammer = Resolve(model.transform, bindings.hammer), audio = model.AddComponent<AudioSource>(),
                driver = model.AddComponent<PerformanceFaceDriver>()
            };
            Require(actor.hammer.parent == actor.hand && actor.bodyRoot != actor.hand, "Imported hammer lost its original hand attachment.");
            actor.audio.playOnAwake = false;
            actor.audio.spatialBlend = 0;
            actor.audio.clip = dialogue;
            var seen = new HashSet<(string, int)>();
            actor.routes = bindings.channels.Select(item =>
            {
                var owner = Resolve(model.transform, item.path);
                var route = new PerformanceFaceDriver.Route {
                    id = item.id, node = item.node, sourceNodeName = item.sourceNodeName, sourceTargetName = item.sourceTargetName,
                    primitive = item.primitive, sourceTargetIndex = item.sourceTargetIndex, morphName = item.morphName,
                    morphScale = item.morphScale
                };
                if (item.id == "jaw.open")
                {
                    Require(!actor.jaw && owner != actor.bodyRoot && owner != actor.hand && owner != actor.hammer,
                            "Jaw binding conflicts with body ownership.");
                    actor.jaw = route.bone = owner;
                    actor.rest = route.importedBoneRest = Quat(item.importedBoneRest);
                    route.axialBasis = Quat(item.axialBasis);
                }
                else
                {
                    Require((item.id == "blink.left" || item.id == "blink.right") && item.primitive >= 0 && item.primitive <= 1
                            && seen.Add((item.id, item.primitive)), "Expected both anatomical lid channels on both primitives.");
                    route.renderer = owner.GetComponent<SkinnedMeshRenderer>();
                    Require(route.renderer && route.renderer.sharedMesh, "The exact mapped actor has no skinned face mesh.");
                    route.importedMesh = route.renderer.sharedMesh;
                    CheckMorphGeometry(item, route.importedMesh);
                }
                return route;
            }).ToArray();
            Require(actor.jaw && seen.Count == 4, "Missing signed jaw or split lid bindings.");
            actor.driver.Bind(converted.bytes, inputs.curvesSha256, inputs.packageSha256, inputs.rigFingerprint,
                              inputs.clip, model.transform, actor.routes);
            return actor;
        }

        private static void CheckMorphGeometry(Binding item, Mesh mesh)
        {
            var index = mesh.GetBlendShapeIndex(item.morphName);
            Require(index >= 0 && mesh.GetBlendShapeFrameCount(index) == 1 && mesh.vertexCount <= 65000
                    && item.submesh >= 0 && item.submesh < mesh.subMeshCount && mesh.GetIndexCount(item.submesh) <= 200000,
                    "Missing bounded imported morph geometry or primitive mapping.");
            var deltas = new Vector3[mesh.vertexCount];
            mesh.GetBlendShapeFrameVertices(index, 0, deltas, null, null);
            var vertices = mesh.GetIndices(item.submesh);
            Require(vertices.Length > 0, "Imported primitive contains no vertices.");
            var peak = vertices.Max(vertex => deltas[vertex].magnitude);
            var expected = item.id == "blink.right" ? 0.04f : item.primitive == 0 ? 0f : 0.065f;
            Require(Mathf.Abs(peak - expected) <= 0.0002f, "The importer dropped or swapped asymmetric primitive deformation.");
        }

        private void Present(Actor actor, int tick)
        {
            Require(tick >= 0 && tick <= Length, "Audio position lies outside the approved playable interval.");
            body.SampleAnimation(actor.root, tick / (float)Rate);
            var equipment = Equipment(actor);
            actor.driver.ApplyAtSample(tick);
            AssertEquipment(actor, equipment);
            VerifyPose(actor, tick);
        }

        private float[] VerifyPose(Actor actor, int tick)
        {
            var amount = 1f - Mathf.Abs(tick - 24000) / 24000f;
            var observed = actor.routes.Where(route => route.renderer).Select(route =>
            {
                var index = route.importedMesh.GetBlendShapeIndex(route.morphName);
                var weight = route.renderer.GetBlendShapeWeight(index) / route.morphScale;
                var expected = route.id == "blink.left" ? 0.075f + 0.75f * amount : 0.16f * amount;
                Require(Mathf.Abs(weight - expected) < 0.0002f, "The imported left/right morph did not reach its authored value.");
                return weight;
            }).ToArray();
            Require(Quaternion.Angle(actor.jaw.localRotation, ExpectedJaw(actor, tick)) < 0.055f,
                    "The actual jaw rotation differs from the authored signed local axis.");
            return observed;
        }

        private Quaternion ExpectedJaw(Actor actor, int tick) =>
            actor.rest * Quaternion.AngleAxis((1f - Mathf.Abs(tick - 24000) / 24000f) * 0.3f * Mathf.Rad2Deg, JawAxis());

        private Vector3 JawAxis()
        {
            var axis = new Vector3(bindings.jawAxis[0], bindings.jawAxis[1], bindings.jawAxis[2]);
            Require(Mathf.Abs(axis.sqrMagnitude - 1f) < 0.0001f, "The imported signed jaw axis must be a unit vector.");
            return axis;
        }

        private static Matrix4x4[] Equipment(Actor actor) => new[] { actor.root.transform.localToWorldMatrix,
            actor.bodyRoot.localToWorldMatrix, actor.hand.localToWorldMatrix, actor.hammer.localToWorldMatrix };

        private static void AssertEquipment(Actor actor, Matrix4x4[] expected)
        {
            var actual = Equipment(actor);
            for (var i = 0; i < actual.Length; i++)
                Require(SameMatrix(actual[i], expected[i]), "Facial overlay changed the root, hand or hammer.");
        }

        private static bool SameMatrix(Matrix4x4 first, Matrix4x4 second)
        {
            for (var index = 0; index < 16; index++)
                if (!(Mathf.Abs(first[index] - second[index]) < 0.0001f)) return false;
            return true;
        }

        private static Node[] Describe(Transform root)
        {
            var nodes = root.GetComponentsInChildren<Transform>(true);
            Require(nodes.Length <= 256, "Unexpectedly large imported fixture hierarchy.");
            return nodes.Select(node =>
            {
                var mesh = node.GetComponent<SkinnedMeshRenderer>()?.sharedMesh;
                return new Node { path = AnimationUtility.CalculateTransformPath(node, root), mesh = mesh ? mesh.name : "",
                    localRest = node.localRotation, submeshes = mesh ? mesh.subMeshCount : 0,
                    morphs = mesh ? Enumerable.Range(0, mesh.blendShapeCount).Select(mesh.GetBlendShapeName).ToArray() : Array.Empty<string>() };
            }).ToArray();
        }

        private static Transform Resolve(Transform root, string relative)
        {
            Require(!string.IsNullOrWhiteSpace(relative), "Provide a unique imported hierarchy path.");
            var current = root;
            foreach (var name in relative.Split('/'))
            {
                Require(name.Length > 0 && name != "." && name != "..", "Mapped paths must be canonical actor descendants.");
                current = current.Cast<Transform>().SingleOrDefault(child => child.name == name);
                Require(current, "Missing exact imported hierarchy path: " + relative);
            }
            return current;
        }

        private static Quaternion Quat(float[] xyzw)
        {
            Require(xyzw?.Length == 4, "Supply XYZW rest and basis quaternions.");
            return new Quaternion(xyzw[0], xyzw[1], xyzw[2], xyzw[3]);
        }

        private static T Read<T>(string name) where T : class
        {
            var decoded = JsonUtility.FromJson<T>(File.ReadAllText(StagedPath(name)));
            Require(decoded != null, "Missing staged fixture document: " + name);
            return decoded;
        }

        private static void VerifyFile(string name, string expected)
        {
            using (var hash = SHA256.Create())
            using (var input = File.OpenRead(StagedPath(name)))
                Require(BitConverter.ToString(hash.ComputeHash(input)).Replace("-", "").ToLowerInvariant() == expected,
                        "The staged file changed before Editor use: " + name);
        }

        private static string StagedPath(string name) => Path.Combine(Application.dataPath, "BuboPerformanceQualification", name);

        private static void Reject(Action action)
        {
            try { action(); }
            catch (InvalidOperationException) { return; }
            throw new InvalidOperationException("Expected the stale or foreign actor binding to fail.");
        }

        private static void Require(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
        }

        private static void Finish(Report value)
        {
            var result = Path.Combine(Path.GetDirectoryName(Application.dataPath), "qualification-result.json");
            using (var output = new FileStream(result, FileMode.CreateNew, FileAccess.Write))
            using (var writer = new StreamWriter(output))
                writer.WriteLine(JsonUtility.ToJson(value, true));
            EditorApplication.Exit(0);
        }

        private static void Fail(Exception error)
        {
            Debug.LogException(error);
            EditorApplication.Exit(1);
        }
    }
}
#endif
