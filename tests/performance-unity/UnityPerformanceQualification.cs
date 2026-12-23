using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
#if UNITY_EDITOR
using UnityEditor;
using UnityEditor.AssetImporters;
using UnityEditor.Build.Reporting;
using UnityEditor.SceneManagement;
#endif
using UnityEngine;

namespace Bubo.Performance.UnityQualification
{
    using Bubo.Performance.Unity;

    public sealed class UnityPerformanceQualification : MonoBehaviour
    {
        private const string Assets = "Assets/BuboPerformanceQualification/";
        private const int Rate = 24000, Length = 48000, Trim = 1200, AudioSamples = 50500;
        private const string FixtureId = "bubo-unity-performance-editor/v3";
        private const string BuildFixtureId = "bubo-unity-performance-build/v1";
        private const string PlayerFixtureId = "bubo-unity-performance-player/v1";
        private const string PlayerExecutable = "BuboPerformanceQualification.exe";
        private const string PlayerRelativeExecutable = "Player/" + PlayerExecutable;
        private const string PlayerDataDirectory = "BuboPerformanceQualification_Data";

        [Serializable] private sealed class Inputs
        {
            public string mode, editorVersion, editorSha256, seedSha256, packageSha256, glbSha256, rigFingerprint, clip;
            public string curvesSha256, driverSha256, fixtureSha256, snapshotSha256, routesSha256, inspectionSha256, audioSha256;
        }

        [Serializable] private sealed class ImportBasis
        {
            public string editorVersion, editorSha256, seedSha256, packageSha256, glbSha256, rigFingerprint, clip, curvesSha256;
            public string importerType, importerAssembly, importerAsset, importerAssetGuid, importerSha256, importedAssetDigest, glbMetaSha256;
            public string importedOutputSha256;
        }

        [Serializable] private sealed class Bindings
        {
            public string schemaVersion, bodyRoot, hand, hammer;
            public ImportBasis bindingBasis;
            public float[] jawAxis;
            public Binding[] channels;
        }

#if UNITY_EDITOR
        [Serializable] private sealed class SeedInventory { public SeedFile[] files; }
        [Serializable] private sealed class SeedFile { public string path, sha256; }

        [Serializable] private sealed class PlayerBuildReport
        {
            public string schemaVersion = BuildFixtureId, status = "passed";
            public string nonce, buildGuid, relativeExecutable = PlayerRelativeExecutable, editorVersion;
            public Inputs inputs;
            public ImportBasis bindingBasis;
            public UnityImportedOutput.Snapshot importedOutput;
            public string[] checks = { "actual-glb-import", "standalone-build" };
        }
#endif

        [Serializable] private sealed class PlayerIdentity
        {
            public string nonce, buildGuid, executableSha256, platform, graphicsDevice, processorType;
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

        [Serializable] private sealed class MorphMovement
        {
            public string id, path;
            public int primitive, submesh;
            public float neutralDelta, peakDelta, changeDelta;
        }

        [Serializable] private sealed class Report
        {
            public string schemaVersion = FixtureId, status = "passed", editorVersion, importer, importedAssetDigest;
            public Inputs inputs;
            public ImportBasis bindingBasis;
            public UnityImportedOutput.Snapshot importedOutput;
            public string[] clips, checks;
            public Node[] nodes;
            public int audioSampleRate, trim, playStart, pauseSample, resumedSample, seekStart, seekPlaybackSample, outputSampleRate;
            public int[] advancingSamples;
            public float[] peakWeights;
            public float signedJawDegrees, bodyJawDegrees, publishedEquipmentDelta;
            public string bodyClip, bodyJawClip;
            public MorphMovement[] bakedMorphs;
            public PlayerIdentity player;
        }

        [SerializeField] private GameObject imported;
        [SerializeField] private AnimationClip body;
        [SerializeField] private AudioClip dialogue;
        [SerializeField] private TextAsset converted;
        [SerializeField] private Inputs inputs;
        [SerializeField] private Bindings bindings;
        [SerializeField] private Report report;
        [SerializeField] private string playerNonce;

        private sealed class Actor
        {
            public GameObject root;
            public Transform bodyRoot, hand, hammer, jaw;
            public PerformanceFaceDriver driver;
            public AudioSource audio;
            public AnimationClip bodyJaw;
            public Quaternion rest;
            public PerformanceFaceDriver.Route[] routes;
        }

#if UNITY_EDITOR
        public static void Execute()
        {
            try
            {
                var input = Read<Inputs>("inputs.json");
                var executable = System.Diagnostics.Process.GetCurrentProcess().MainModule.FileName;
                Require(Application.unityVersion == input.editorVersion && FileDigest(executable) == input.editorSha256,
                        "Use the exact executable and Editor build pinned by the inspected seed project.");
                VerifySeed(input.seedSha256);
                VerifyFile("performance.glb", input.glbSha256);
                VerifyFile("curves.json", input.curvesSha256);
                VerifyFile("diagnostic.wav", input.audioSha256);
                VerifyFile("PerformanceFaceDriver.cs", input.driverSha256);
                VerifyFile("UnityPerformanceQualification.cs", input.fixtureSha256);
                VerifyFile("UnityImportedOutput.cs", input.snapshotSha256);
                AssetDatabase.ImportAsset(Assets + "performance.glb", ImportAssetOptions.ForceSynchronousImport);
                var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(Assets + "performance.glb");
                var importer = AssetImporter.GetAtPath(Assets + "performance.glb");
                Require(prefab && importer && importer is ScriptedImporter,
                        "The seed needs an offline GLB ScriptedImporter that creates a GameObject asset.");
                var modelClips = AssetDatabase.LoadAllAssetsAtPath(Assets + "performance.glb").OfType<AnimationClip>().ToArray();
                var idle = modelClips.SingleOrDefault(clip => clip.name == "ForgeIdle");
                var basis = DescribeImport(input, importer, prefab, idle, out var observedOutput);
                var metadata = new Report
                {
                    inputs = input, editorVersion = Application.unityVersion, importer = basis.importerType,
                    importedAssetDigest = basis.importedAssetDigest, bindingBasis = basis, importedOutput = observedOutput,
                    clips = modelClips.Select(clip => clip.name).ToArray(), nodes = Describe(prefab.transform)
                };
                if (input.mode == "inspect")
                {
                    metadata.checks = new[] { "actual-glb-import" };
                    Finish(metadata);
                    return;
                }
                var standalone = input.mode == "standalone";
                Require(standalone || input.mode == "playback", "Unknown Unity qualification mode.");
                var nonce = standalone ? HexArgument("-buboQualificationNonce=", 32) : null;
                VerifyFile("routes.json", input.routesSha256);
                var routes = Read<Bindings>("routes.json");
                Require(routes.schemaVersion == "bubo-unity-performance-routes/v3" && routes.bindingBasis != null
                        && JsonUtility.ToJson(routes.bindingBasis) == JsonUtility.ToJson(basis)
                        && routes.channels?.Length == 5 && routes.jawAxis?.Length == 3,
                        "The actual imported output or the five explicit routes differ from the reviewed inspection.");
                Require(idle && idle.length >= 1 && observedOutput.forgeIdleBindings > 0 && observedOutput.forgeIdleKeys > 0,
                        "The imported GLB must retain the actual animated ForgeIdle body clip.");
                var wav = AssetImporter.GetAtPath(Assets + "diagnostic.wav") as AudioImporter;
                Require(wav, "The diagnostic WAV did not import.");
                var settings = wav.defaultSampleSettings;
                settings.loadType = AudioClipLoadType.DecompressOnLoad;
                settings.compressionFormat = AudioCompressionFormat.PCM;
                settings.sampleRateSetting = AudioSampleRateSetting.PreserveSampleRate;
                if (standalone) settings.preloadAudioData = true;
                wav.defaultSampleSettings = settings;
                wav.SaveAndReimport();
                var audio = AssetDatabase.LoadAssetAtPath<AudioClip>(Assets + "diagnostic.wav");
                var curves = AssetDatabase.LoadAssetAtPath<TextAsset>(Assets + "curves.json");
                Require(audio && audio.channels == 1 && audio.frequency == Rate && audio.samples == AudioSamples && curves,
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
                runner.playerNonce = nonce;
                const string scenePath = Assets + "Qualification.unity";
                Require(EditorSceneManager.SaveScene(scene, scenePath), "Could not save the disposable scene.");
                if (standalone)
                    BuildStandalone(scenePath, input, basis, observedOutput, nonce);
                else
                    EditorApplication.EnterPlaymode();
            }
            catch (Exception error) { Fail(error); }
        }

        private static void BuildStandalone(string scenePath, Inputs input, ImportBasis basis,
                                            UnityImportedOutput.Snapshot importedOutput, string nonce)
        {
            const BuildTarget target = BuildTarget.StandaloneWindows64;
            Require(Application.platform == RuntimePlatform.WindowsEditor
                    && EditorUserBuildSettings.activeBuildTarget == target
                    && BuildPipeline.IsBuildTargetSupported(BuildTargetGroup.Standalone, target),
                    "Select and install the Unity 6.0 Win64 standalone build target before running qualification.");
            var executable = ProjectPath(PlayerRelativeExecutable);
            var buildDirectory = Path.GetDirectoryName(executable);
            Require(!Directory.Exists(buildDirectory) && !File.Exists(buildDirectory),
                    "The standalone build output must be fresh.");
            Directory.CreateDirectory(buildDirectory);
            var built = BuildPipeline.BuildPlayer(new BuildPlayerOptions {
                scenes = new[] { scenePath },
                locationPathName = executable,
                target = target,
                subtarget = (int)StandaloneBuildSubtarget.Player,
                options = BuildOptions.StrictMode
            });
            var summary = built.summary;
            Require(summary.result == BuildResult.Succeeded && summary.totalErrors == 0
                    && summary.platform == target && File.Exists(executable),
                    "The selected Unity Editor did not build the standalone qualification Player.");
            WriteReport(ProjectPath("player-build-result.json"), new PlayerBuildReport {
                inputs = input, nonce = nonce, buildGuid = CanonicalGuid(summary.guid.ToString()),
                editorVersion = Application.unityVersion, bindingBasis = basis, importedOutput = importedOutput
            });
            EditorApplication.Exit(0);
        }

        private void VerifyEditorPlayback()
        {
            VerifySeed(inputs.seedSha256);
            var actualImporter = AssetImporter.GetAtPath(Assets + "performance.glb");
            var actualPrefab = AssetDatabase.LoadAssetAtPath<GameObject>(Assets + "performance.glb");
            var actualBody = AssetDatabase.LoadAllAssetsAtPath(Assets + "performance.glb").OfType<AnimationClip>()
                .SingleOrDefault(clip => clip.name == "ForgeIdle");
            Require(actualImporter && actualPrefab && actualBody && actualPrefab == imported && actualBody == body,
                    "The active Play Mode scene changed its imported prefab or body source.");
            var currentBasis = DescribeImport(inputs, actualImporter, actualPrefab, actualBody, out var currentOutput);
            Require(JsonUtility.ToJson(currentBasis) == JsonUtility.ToJson(bindings.bindingBasis)
                    && JsonUtility.ToJson(currentOutput) == JsonUtility.ToJson(report.importedOutput),
                    "The physical importer, hierarchy, mesh or body curves changed on entry to Play Mode.");
        }
#endif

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
#if UNITY_EDITOR
            VerifyEditorPlayback();
#else
            VerifyPlayerAdmission();
#endif
            var first = CreateActor(-2);
            var second = CreateActor(2);
            var wrongOwner = second.root.AddComponent<PerformanceFaceDriver>();
            Reject(() => wrongOwner.Bind(converted.bytes, inputs.curvesSha256, inputs.packageSha256, inputs.rigFingerprint,
                                         inputs.clip, second.root.transform, first.routes));
            Destroy(wrongOwner);

            report.bakedMorphs = MeasureDeformation(first);
            SampleBody(first, 0);
            var initial = Equipment(first);
            first.jaw.localRotation = first.rest;
            SampleBody(first, 1);
            var animated = Equipment(first);
            Require(!SameMatrix(animated[2], initial[2]) && !SameMatrix(animated[3], initial[3]),
                    "The imported body action must actually move the hand and attached hammer.");
            report.bodyClip = body.name;
            report.bodyJawClip = first.bodyJaw.name;
            report.bodyJawDegrees = SignedJaw(first);
            Require(Mathf.Abs(report.bodyJawDegrees + 11f) < 0.055f
                    && Quaternion.Angle(first.jaw.localRotation, ExpectedJaw(first, 24000)) > 20f,
                    "The explicit test body layer did not write its competing jaw pose before the face overlay.");
            const int secondTick = 6000;
            Present(second, secondTick);
            first.driver.ApplyAtSample(24000);
            AssertEquipment(first, animated);
            report.publishedEquipmentDelta = MaxEquipmentDelta(Equipment(first), animated);
            report.peakWeights = VerifyPose(first, 24000);
            report.signedJawDegrees = SignedJaw(first);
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
            Retire(first);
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
            Retire(second);
            Retire(replacement);
            yield return null;

            report.audioSampleRate = Rate;
            report.outputSampleRate = AudioSettings.outputSampleRate;
            report.trim = Trim;
            report.checks = new[] { Application.isEditor ? "actual-glb-import" : "packaged-scene",
                "split-primitive-deltas", "baked-neutral-and-peak-morphs", "two-independent-actors",
                "body-root-hand-prop", "competing-body-jaw", "signed-jaw", "decoded-audio-clock", "pause", "resume", "seek",
                "interrupt", "actor-retirement-and-rebind" };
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
            var primitives = new Dictionary<int, (SkinnedMeshRenderer renderer, int submesh)>();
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
                    var surface = (route.renderer, item.submesh);
                    if (primitives.TryGetValue(item.primitive, out var existing))
                        Require(existing == surface, "Both lids of one source primitive must use the same imported submesh.");
                    else
                    {
                        Require(!primitives.ContainsValue(surface), "Distinct source primitives cannot share one imported submesh.");
                        primitives.Add(item.primitive, surface);
                    }
                    CheckMorphGeometry(item, route.importedMesh);
                }
                return route;
            }).ToArray();
            Require(actor.jaw && seen.Count == 4, "Missing signed jaw or split lid bindings.");
            actor.driver.Bind(converted.bytes, inputs.curvesSha256, inputs.packageSha256, inputs.rigFingerprint,
                              inputs.clip, model.transform, actor.routes);
            actor.bodyJaw = CompetingJawClip(actor);
            return actor;
        }

        private AnimationClip CompetingJawClip(Actor actor)
        {
            // The sealed ForgeIdle writes HandR translation only. Add an
            // explicit local test clip after ForgeIdle to exercise jaw ownership.
            var clip = new AnimationClip { name = "SyntheticBodyJawCompetition", legacy = true };
            var path = UnityImportedOutput.TransformPath(actor.jaw, actor.root.transform);
            var opened = actor.rest * Quaternion.AngleAxis(-11f, JawAxis());
            for (var component = 0; component < 4; component++)
            {
                var name = "m_LocalRotation." + "xyzw"[component];
                var curve = new AnimationCurve(new Keyframe(0, actor.rest[component]),
                    new Keyframe(1, opened[component]), new Keyframe(2, opened[component]));
#if UNITY_EDITOR
                AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve(path, typeof(Transform), name), curve);
#else
                clip.SetCurve(path, typeof(Transform), name, curve);
#endif
            }
            clip.EnsureQuaternionContinuity();
            return clip;
        }

        private void SampleBody(Actor actor, float seconds)
        {
            body.SampleAnimation(actor.root, seconds);
            actor.bodyJaw.SampleAnimation(actor.root, seconds);
        }

        private static void Retire(Actor actor)
        {
            Destroy(actor.bodyJaw);
            Destroy(actor.root);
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
            Require(Mathf.Abs(peak - PrimitiveDelta(item)) <= 0.0002f, "The importer dropped or swapped asymmetric primitive deformation.");
            var frameWeight = mesh.GetBlendShapeFrameWeight(index, 0);
            Require(frameWeight > 0 && Mathf.Abs(item.morphScale - frameWeight) <= Mathf.Max(0.0001f, frameWeight * 0.00001f),
                    "The declared morph scale differs from the actual imported full-deformation frame.");
        }

        private static float PrimitiveDelta(Binding item) =>
            item.id == "blink.right" ? 0.04f : item.primitive == 0 ? 0f : 0.065f;

        private MorphMovement[] MeasureDeformation(Actor actor)
        {
            var neutral = ReadMorphWeights(actor, 0);
            var peak = ReadMorphWeights(actor, 24000);
            actor.jaw.localRotation = actor.rest;
            var results = new List<MorphMovement>();
            var baked = new Mesh();
            try
            {
                for (var index = 0; index < actor.routes.Length; index++)
                {
                    var route = actor.routes[index];
                    if (!route.renderer) continue;
                    var item = bindings.channels[index];
                    var renderer = route.renderer;
                    var source = route.importedMesh;
                    var target = source.GetBlendShapeIndex(route.morphName);
                    var vertices = source.GetIndices(item.submesh);
                    var saved = Enumerable.Range(0, source.blendShapeCount).Select(renderer.GetBlendShapeWeight).ToArray();
                    try
                    {
                        for (var layer = 0; layer < saved.Length; layer++) renderer.SetBlendShapeWeight(layer, 0);
                        var zero = Bake(renderer, baked);
                        renderer.SetBlendShapeWeight(target, neutral[index]);
                        var resting = Bake(renderer, baked);
                        renderer.SetBlendShapeWeight(target, peak[index]);
                        var closing = Bake(renderer, baked);
                        var measured = new MorphMovement { id = item.id, path = item.path, primitive = item.primitive, submesh = item.submesh,
                            neutralDelta = MaxVertexDelta(vertices, zero, resting), peakDelta = MaxVertexDelta(vertices, zero, closing),
                            changeDelta = MaxVertexDelta(vertices, resting, closing) };
                        var full = PrimitiveDelta(item);
                        var left = item.id == "blink.left";
                        var atRest = left ? 0.075f : 0f;
                        var atPeak = left ? 0.825f : 0.16f;
                        Require(Mathf.Abs(measured.neutralDelta - full * atRest) < 0.0002f
                                && Mathf.Abs(measured.peakDelta - full * atPeak) < 0.0002f
                                && Mathf.Abs(measured.changeDelta - full * (atPeak - atRest)) < 0.0002f,
                                "The driver did not produce the actual baked neutral-to-peak vertex movement.");
                        results.Add(measured);
                    }
                    finally
                    {
                        for (var layer = 0; layer < saved.Length; layer++) renderer.SetBlendShapeWeight(layer, saved[layer]);
                    }
                }
            }
            finally
            {
                Destroy(baked);
                actor.driver.ApplyAtSample(0);
            }
            return results.ToArray();
        }

        private static float[] ReadMorphWeights(Actor actor, int tick)
        {
            actor.driver.ApplyAtSample(tick);
            return actor.routes.Select(route => route.renderer ?
                route.renderer.GetBlendShapeWeight(route.importedMesh.GetBlendShapeIndex(route.morphName)) : 0f).ToArray();
        }

        private static Vector3[] Bake(SkinnedMeshRenderer renderer, Mesh target)
        {
            renderer.BakeMesh(target, false);
            var vertices = target.vertices;
            Require(vertices.Length == renderer.sharedMesh.vertexCount, "The actual skinned bake did not preserve the vertex inventory.");
            return vertices;
        }

        private static float MaxVertexDelta(int[] indices, Vector3[] first, Vector3[] second) =>
            indices.Max(index => Vector3.Distance(first[index], second[index]));

        private void Present(Actor actor, int tick)
        {
            Require(tick >= 0 && tick <= Length, "Audio position lies outside the approved playable interval.");
            SampleBody(actor, tick / (float)Rate);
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
                var importedFullFrameWeight = route.importedMesh.GetBlendShapeFrameWeight(index, 0);
                var weight = route.renderer.GetBlendShapeWeight(index) / importedFullFrameWeight;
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

        private float SignedJaw(Actor actor)
        {
            var relative = (Quaternion.Inverse(actor.rest) * actor.jaw.localRotation).normalized;
            var halfSine = Vector3.Dot(new Vector3(relative.x, relative.y, relative.z), JawAxis());
            return 2 * Mathf.Atan2(relative.w < 0 ? -halfSine : halfSine, Mathf.Abs(relative.w)) * Mathf.Rad2Deg;
        }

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

        private static float MaxEquipmentDelta(Matrix4x4[] first, Matrix4x4[] second)
        {
            var largest = 0f;
            for (var item = 0; item < first.Length; item++)
                for (var field = 0; field < 16; field++)
                    largest = Mathf.Max(largest, Mathf.Abs(first[item][field] - second[item][field]));
            return largest;
        }

#if UNITY_EDITOR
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
#endif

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

#if UNITY_EDITOR
        private static T Read<T>(string name) where T : class
        {
            var decoded = JsonUtility.FromJson<T>(File.ReadAllText(StagedPath(name)));
            Require(decoded != null, "Missing staged fixture document: " + name);
            return decoded;
        }

        private static void VerifyFile(string name, string expected)
        {
            Require(FileDigest(StagedPath(name)) == expected, "The staged file changed before Editor use: " + name);
        }

        private static void VerifySeed(string expected)
        {
            VerifyFile("seed-inventory.json", expected);
            var seed = Read<SeedInventory>("seed-inventory.json");
            Require(seed.files?.Length > 0 && seed.files.Length <= 8192, "Missing bounded physical seed inventory.");
            foreach (var entry in seed.files)
            {
                var name = entry.path;
                Require(!string.IsNullOrWhiteSpace(name) && !name.Contains("\\") && !name.Contains(":")
                        && (name.StartsWith("Assets/", StringComparison.Ordinal) || name.StartsWith("Packages/", StringComparison.Ordinal)
                            || name.StartsWith("ProjectSettings/", StringComparison.Ordinal))
                        && name.Split('/').All(part => part.Length > 0 && part != "." && part != "..")
                        && FileDigest(ProjectPath(name)) == entry.sha256, "The physical staging seed changed: " + name);
            }
        }

        private static ImportBasis DescribeImport(Inputs input, AssetImporter importer, GameObject prefab, AnimationClip body,
                                                  out UnityImportedOutput.Snapshot observed)
        {
            var type = importer.GetType();
            var candidates = AssetDatabase.FindAssets("t:MonoScript", new[] { "Assets" })
                .Select(AssetDatabase.GUIDToAssetPath)
                .Where(path => AssetDatabase.LoadAssetAtPath<MonoScript>(path)?.GetClass() == type).ToArray();
            if (candidates.Length == 0)
            {
                var assembly = type.Assembly;
                var filename = assembly.GetName().Name + ".dll";
                // When the selected importer is precompiled, identify the exact
                // staged DLL through the bytes of the actual loaded assembly.
                var loaded = FileDigest(assembly.Location);
                candidates = AssetDatabase.GetAllAssetPaths().Where(path =>
                    path.StartsWith("Assets/", StringComparison.Ordinal) && Path.GetFileName(path) == filename
                    && FileDigest(ProjectPath(path)) == loaded).ToArray();
            }
            Require(candidates.Length == 1, "The actual importer needs one exact implementation asset in the offline seed.");
            var asset = candidates[0];
            observed = UnityImportedOutput.Observe(prefab, body);
            return new ImportBasis {
                editorVersion = input.editorVersion, editorSha256 = input.editorSha256, seedSha256 = input.seedSha256,
                packageSha256 = input.packageSha256, glbSha256 = input.glbSha256, rigFingerprint = input.rigFingerprint,
                clip = input.clip, curvesSha256 = input.curvesSha256, importerType = type.FullName,
                importerAssembly = type.Assembly.FullName, importerAsset = asset, importerAssetGuid = AssetDatabase.AssetPathToGUID(asset),
                importerSha256 = FileDigest(ProjectPath(asset)),
                importedAssetDigest = AssetDatabase.GetAssetDependencyHash(Assets + "performance.glb").ToString(),
                glbMetaSha256 = FileDigest(StagedPath("performance.glb.meta")),
                importedOutputSha256 = UnityImportedOutput.Digest(observed)
            };
        }

        private static string StagedPath(string name) => Path.Combine(Application.dataPath, "BuboPerformanceQualification", name);
        private static string ProjectPath(string relative) => Path.Combine(Path.GetDirectoryName(Application.dataPath), relative);
#endif

#if !UNITY_EDITOR
        private void VerifyPlayerAdmission()
        {
            Require(Application.platform == RuntimePlatform.WindowsPlayer && inputs?.mode == "standalone"
                    && Application.unityVersion == inputs.editorVersion && report != null && report.bindingBasis != null
                    && JsonUtility.ToJson(report.inputs) == JsonUtility.ToJson(inputs)
                    && bindings?.bindingBasis != null
                    && JsonUtility.ToJson(report.bindingBasis) == JsonUtility.ToJson(bindings.bindingBasis),
                    "Use the reviewed Windows standalone qualification scene.");
            var nonce = HexArgument("-buboQualificationNonce=", 32);
            Require(nonce == playerNonce, "The Player launch nonce differs from the packed scene.");
            var executableSha256 = HexArgument("-buboQualificationPlayerSha256=", 64);
            Require(FileDigest(StandaloneExecutable()) == executableSha256,
                    "The running Player differs from the exact built executable.");
            Require(imported && body && body.name == "ForgeIdle" && body.length >= 1 && converted
                    && report.importedOutput != null && report.importedOutput.forgeIdlePresent
                    && UnityImportedOutput.Digest(report.importedOutput) == report.bindingBasis.importedOutputSha256,
                    "The Player lacks the reviewed imported actor, body clip or converter admission.");
            UnityImportedOutput.VerifyPackedGeometry(imported, report.importedOutput);
            VerifyPackedAudio();
            Application.runInBackground = true;
            report.schemaVersion = PlayerFixtureId;
            report.player = new PlayerIdentity {
                nonce = nonce,
                buildGuid = CanonicalGuid(Application.buildGUID),
                executableSha256 = executableSha256,
                platform = Application.platform.ToString(),
                graphicsDevice = SystemInfo.graphicsDeviceType.ToString(),
                processorType = SystemInfo.processorType
            };
        }

        private void VerifyPackedAudio()
        {
            Require(dialogue && dialogue.channels == 1 && dialogue.frequency == Rate && dialogue.samples == AudioSamples,
                    "The packed dialogue changed the admitted PCM format or clock.");
            var samples = new float[AudioSamples];
            Require(dialogue.GetData(samples, 0), "Could not read the admitted PCM from the packed AudioClip.");
            // The runner stages one standard 16-bit mono RIFF/WAV. Rebuild it from the decoded
            // samples so the same source digest can verify the packaged audio without a WAV file.
            const int pcmBytes = AudioSamples * sizeof(short);
            using (var wav = new MemoryStream(44 + pcmBytes))
            using (var output = new BinaryWriter(wav, Encoding.ASCII, true))
            {
                output.Write(Encoding.ASCII.GetBytes("RIFF"));
                output.Write(pcmBytes + 36);
                output.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
                output.Write(16);
                output.Write((short)1);
                output.Write((short)1);
                output.Write(Rate);
                output.Write(Rate * sizeof(short));
                output.Write((short)sizeof(short));
                output.Write((short)16);
                output.Write(Encoding.ASCII.GetBytes("data"));
                output.Write(pcmBytes);
                foreach (var sample in samples)
                {
                    var pcm = Math.Round(sample * 32768.0);
                    Require(pcm >= short.MinValue && pcm <= short.MaxValue, "Packed PCM contains an invalid sample.");
                    output.Write((short)pcm);
                }
                output.Flush();
                wav.Position = 0;
                Require(StreamDigest(wav) == inputs.audioSha256, "The packed decoded PCM differs from the admitted WAV bytes.");
            }
        }

        private static string StandaloneExecutable()
        {
            var data = Path.GetFullPath(Application.dataPath);
            var directory = Directory.GetParent(data);
            Require(Path.GetFileName(data) == PlayerDataDirectory && directory != null && directory.Name == "Player"
                    && directory.Parent != null, "Launch the guarded standalone Player from its staged build directory.");
            var executable = Path.Combine(directory.FullName, PlayerExecutable);
            var process = System.Diagnostics.Process.GetCurrentProcess().MainModule.FileName;
            Require(string.Equals(Path.GetFullPath(process), executable, StringComparison.OrdinalIgnoreCase)
                    && (File.GetAttributes(executable) & FileAttributes.ReparsePoint) == 0,
                    "The running executable differs from the admitted staged Player path.");
            return executable;
        }
#endif

        private static string FileDigest(string path)
        {
            using (var input = File.OpenRead(path))
                return StreamDigest(input);
        }

        private static string StreamDigest(Stream input)
        {
            using (var hash = SHA256.Create())
                return BitConverter.ToString(hash.ComputeHash(input)).Replace("-", "").ToLowerInvariant();
        }

        private static string HexArgument(string prefix, int width)
        {
            var values = Environment.GetCommandLineArgs().Where(arg => arg.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
            Require(values.Length == 1, "Supply one guarded Player argument: " + prefix);
            var value = values[0].Substring(prefix.Length);
            Require(IsLowerHex(value, width), "Invalid guarded Player argument: " + prefix);
            return value;
        }

        private static string CanonicalGuid(string value)
        {
            var canonical = value?.Replace("-", "").ToLowerInvariant();
            Require(IsLowerHex(canonical, 32) && canonical.Any(character => character != '0'),
                    "Unity did not identify the actual standalone build.");
            return canonical;
        }

        private static bool IsLowerHex(string value, int width) =>
            value != null && value.Length == width
            && value.All(character => (character >= '0' && character <= '9') || (character >= 'a' && character <= 'f'));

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

        private static void WriteReport(string path, object value)
        {
            using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
            using (var writer = new StreamWriter(output))
                writer.WriteLine(JsonUtility.ToJson(value, true));
        }

        private static void Finish(Report value)
        {
#if UNITY_EDITOR
            WriteReport(ProjectPath("qualification-result.json"), value);
            EditorApplication.Exit(0);
#else
            var project = Directory.GetParent(Path.GetDirectoryName(StandaloneExecutable()));
            WriteReport(Path.Combine(project.FullName, "player-result.json"), value);
            Application.Quit(0);
#endif
        }

        private static void Fail(Exception error)
        {
            Debug.LogException(error);
#if UNITY_EDITOR
            EditorApplication.Exit(1);
#else
            Application.Quit(1);
#endif
        }
    }
}
