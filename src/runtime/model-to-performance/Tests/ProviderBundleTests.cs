using System.Text;
using System.Text.Json.Nodes;
using Bubo.Performance.Application;
using Bubo.Performance.Domain;

internal static class ProviderBundleTests
{
    static readonly ProviderBundleFile Notice = new("notices/LICENSE.txt", new string('a', 64), 15);
    static readonly ProviderBundleFile Wheel = new("wheels/example_lib-2.1+cpu-cp312-cp312-win_amd64.whl", new string('b', 64), 41);
    static readonly ProviderBundle Sample = new(ProviderBundle.Schema, "audio2face-3d-regression", "win-x64", "1.2-rc_1",
        PerformanceService.SdkRevision, "synthetic-fixture-4", "fixture.v1", "inputs/vendor",
        new("cp312", "fixture toolchain 1", [new("example_lib", "2.1+cpu")], ["-DTEST=1"], "wheel-cache/v1"),
        [Notice.Path], [Wheel, Notice, new("lib/.data/__init__.py", new string('c', 64), 0)]);

    internal static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        var document = PerformanceJson.Encode(Sample, indented: false);
        ProviderBundle Decode(byte[] bytes) => PerformanceJson.Decode<ProviderBundle>(bytes, ProviderBundle.ValidateShape);
        void BadWire(string name, Action<JsonNode> edit)
        {
            var json = JsonNode.Parse(document)!;
            edit(json);
            var bytes = Encoding.UTF8.GetBytes(json.ToJsonString());
            reject(() => Decode(bytes).Validate(), "bundle JSON rejects " + name);
        }
        void Bad(ProviderBundle bundle, string name) => reject(() => bundle.Validate(), "provider bundle rejects " + name);

        var summary = Decode(document).Validate();
        check(summary == new ProviderBundleSummary(
            ".hephaera/.cache/tools/model-to-performance/audio2face-3d-regression/win-x64/1.2-rc_1", 3, 56),
            "the provider plan derives the version root and counts wheel, notice and empty members exactly");
        foreach (var backend in new[] { "audio2face-3d-regression", "audio2face-3d-diffusion", "gnm-head", "gnm-prediction" })
        {
            var gnm = backend.StartsWith("gnm-", StringComparison.Ordinal);
            var bundle = Sample with { Backend = backend, SourceRevision = gnm ? PerformanceService.GnmSourceRevision : PerformanceService.SdkRevision };
            check(bundle.Validate().Destination == $"{ProviderBundle.StoreRoot}/{backend}/win-x64/{Sample.Version}",
                "Windows provider bundle uses the registered source pin for " + backend);
            Bad(bundle with { SourceRevision = gnm ? PerformanceService.SdkRevision : PerformanceService.GnmSourceRevision },
                "the other family revision for " + backend);
            var linux = bundle with { Target = "linux-x64" };
            if (gnm) Bad(linux, "unsupported Linux target for " + backend);
            else check(linux.Validate().Destination == $"{ProviderBundle.StoreRoot}/{backend}/linux-x64/{Sample.Version}",
                "Audio2Face admits the Linux x64 bundle for " + backend);
        }
        Bad(Sample with { SchemaVersion = "bubo-performance-provider-bundle/v2" }, "an unknown contract");
        Bad(Sample with { Backend = "audio2face" }, "a provider family in place of a backend");
        Bad(Sample with { Target = "win-arm64" }, "an unsupported CPU target");
        Bad(Sample with { Target = "linux-x64", SourceRevision = new string('e', 40) }, "an unpinned Linux revision");
        Bad(Sample with { ModelRevision = " " }, "an unspecified model revision");
        Bad(Sample with { ModelId = "folder/model" }, "an invalid model identity");
        foreach (var version in new[] { "", ".", "..", "../2", "A", "v1+", "1.0-", "_1", "nul.txt", new string('a', 81) })
            Bad(Sample with { Version = version }, $"version '{version}'");
        check((Sample with { Version = "0" }).Validate().FileCount == 3
            && (Sample with { Version = new string('z', 80) }).Validate().FileCount == 3, "version length bounds are inclusive");

        var environment = Sample.Environment;
        check((Sample with { Environment = environment with { Dependencies = [], BuildSettings = [] } }).Validate() == summary,
            "explicit empty environment lists are allowed");
        Bad(Sample with { Environment = environment with { Dependencies = [new("A", "1"), new("a", "2")] } }, "dependency aliases");
        Bad(Sample with { Environment = environment with { Dependencies = [new("worker", "")] } }, "empty dependency versions");
        Bad(Sample with { Environment = environment with { BuildSettings = ["one\ntwo"] } }, "control characters");
        Bad(Sample with { Environment = environment with { BuildSettings = [null!] } }, "a null build setting");
        Bad(Sample with { Environment = environment with { Dependencies = Enumerable.Range(0, 1025)
            .Select(i => new ProviderBundleDependency($"library-{i}", "1")).ToArray() } }, "too many dependencies");
        Bad(Sample with { Environment = environment with { Toolchain = new string('x', 257) } }, "oversized toolchain metadata");
        Bad(Sample with { Environment = environment with { Abi = " x64" } }, "edge whitespace");
        Bad(Sample with { Environment = environment with { CacheLayout = "" } }, "empty cache layout");

        string[] badPaths = ["", "/sdk", @"c:\vendor", "file:stream", "x\\y", "a//b", "a/b/", "./a", "x/../b",
            "lib/a.", "file ", "a\u0000b", "a\nb", "a\u2215b", ".GiT/config", "x/NuL.txt", "CoM0", "AUX", "CON.sys", "PRN",
            "lib/lpt9/x", "COM¹", new string('x', 256), string.Join('/', Enumerable.Repeat("a", 33)),
            string.Join('/', Enumerable.Repeat(new string('a', 205), 5))];
        foreach (var path in badPaths)
        {
            Bad(Sample with { SourceRoot = path }, "a nonportable payload root");
            Bad(Sample with { Files = [Notice, Wheel with { Path = path }] }, "a nonportable inventory path");
        }
        foreach (var pair in new[] { ("sdk", "sdk"), ("dir/W", "dir/w"), ("a/B/file", "A/b/other"),
            ("a/b", "a/b/c"), ("a/b/c", "a/b"), ("a/B", "a/b/f") })
            Bad(Sample with { Files = [Notice, Wheel with { Path = pair.Item1 }, Wheel with { Path = "a/b+prefix" },
                Wheel with { Path = pair.Item2 }] }, "an alias or prefix collision across unordered files");
        Bad(Sample with { Notices = [] }, "missing notices");
        Bad(Sample with { Notices = [Notice.Path, Notice.Path] }, "repeated notices");
        Bad(Sample with { Notices = ["notices/license.txt"] }, "case-substituted notice paths");
        Bad(Sample with { Notices = [Sample.Files[2].Path] }, "an empty file as a notice");
        Bad(Sample with { Files = [Notice with { Sha256 = new string('A', 64) }] }, "a noncanonical digest");
        Bad(Sample with { Files = [Notice with { Bytes = -1 }] }, "negative bytes");
        Bad(Sample with { Files = [Notice with { Bytes = 8L * 1024 * 1024 * 1024 + 1 }] }, "a file over 8 GiB");
        var large = Enumerable.Range(0, 4).Select(i => Wheel with { Path = $"w/{i}", Bytes = 8L * 1024 * 1024 * 1024 }).ToArray();
        large[3] = large[3] with { Bytes = large[3].Bytes - Notice.Bytes };
        var full = Sample with { Files = [.. large, Notice] };
        check(full.Validate().TotalBytes == 32L * 1024 * 1024 * 1024, "8 GiB file and 32 GiB inventory ceilings are inclusive");
        Bad(full with { Files = [.. full.Files, Wheel with { Bytes = 1 }] }, "one byte over the total ceiling");
        var many = Enumerable.Range(0, 32_768).Select(i => Wheel with { Path = $"dir/{i}" }).ToArray();
        var limit = Sample with { Files = many, Notices = ["dir/0"] };
        check(limit.Validate().FileCount == 32_768, "the complete 32768-member inventory fits");
        Bad(limit with { Files = [.. many, Notice] }, "an extra member beyond the file count limit");

        var executable = JsonNode.Parse(document)!;
        executable["files"]![0]!.AsObject().Remove("executable");
        executable["files"]![1]!["executable"] = true;
        var decoded = Decode(Encoding.UTF8.GetBytes(executable.ToJsonString()));
        check(!decoded.Files[0].Executable && decoded.Files[1].Executable, "only explicit true grants an executable mode");
        BadWire("explicit null execution mode", node => node["files"]![0]!["executable"] = null);
        BadWire("a nonboolean execution mode", node => node["files"]![0]!["executable"] = 1);
        BadWire("an unknown manifest property", node => node["command"] = "unrecognized");
        BadWire("an unknown nested property", node => node["environment"]!["dependencies"]![0]!["extra"] = true);
        BadWire("missing model revision", node => node.AsObject().Remove("modelRevision"));
        BadWire("missing bytes even for an empty file", node => node["files"]![2]!.AsObject().Remove("bytes"));
        BadWire("fractional bytes", node => node["files"]![0]!["bytes"] = 1.5);
        BadWire("a string byte count", node => node["files"]![0]!["bytes"] = "41");
        BadWire("missing environment dependencies", node => node["environment"]!.AsObject().Remove("dependencies"));
        BadWire("oversized build settings", node => node["environment"]!["buildSettings"] =
            new JsonArray(Enumerable.Repeat("flag", 257).Select(value => JsonValue.Create(value)).ToArray()));
        BadWire("null dependency", node => node["environment"]!["dependencies"]![0] = null);
        BadWire("null file", node => node["files"]![1] = null);
        BadWire("null notice", node => node["notices"]![0] = null);
        var duplicate = Encoding.UTF8.GetString(document).Replace("\"bytes\":41", "\"bytes\":41,\"bytes\":41", StringComparison.Ordinal);
        reject(() => Decode(Encoding.UTF8.GetBytes(duplicate)).Validate(), "bundle JSON rejects nested duplicate fields");
    }
}
