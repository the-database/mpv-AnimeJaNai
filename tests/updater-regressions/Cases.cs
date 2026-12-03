using System.Net;
using System.Text.Json;

try
{
    Environment.SetEnvironmentVariable("ANIMEJANAI_PACKS_DIR", null);
    string root = Path.Combine(AppContext.BaseDirectory, "fixtures", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    int passed = 0;
    void Check(bool ok, string message) { if (!ok) throw new Exception(message); }
    void Pass(string name) { passed++; Console.WriteLine("PASS " + name); }
    foreach (string mode in new[] { "normal", "replace-fails", "retire-fails", "crlf", "empty-legacy", "no-legacy" })
    {
        string dir = Path.Combine(root, mode), pc = Path.Combine(dir, "portable_config");
        Directory.CreateDirectory(Path.Combine(pc, "scripts"));
        string target = Path.Combine(pc, "input.conf"), legacy = Path.Combine(pc, "input-user.conf");
        string loader = Path.Combine(pc, "scripts", "animejanai_userinput.lua");
        string nl = mode == "crlf" ? "\r\n" : "\n";
        string original = string.Join(nl, new[] { "# header", "#@ANIMEJANAI-MANAGED-BEGIN",
            "SPACE cycle pause", "#@ANIMEJANAI-MANAGED-END", "q quit", "" });
        File.WriteAllText(target, original);
        if (mode != "no-legacy")
            File.WriteAllText(legacy, mode == "empty-legacy" ? "# no bindings\n" : "F11 cycle fullscreen\n");
        File.WriteAllText(loader, "-- legacy fixture");
        File.WriteAllText(Path.Combine(pc, "input-animejanai.conf"),
            "SPACE cycle pause\n" + (mode == "normal" ? "F10 cycle mute\n" : ""));
        var app = new Production(dir, new FixtureHttp());
        string? locked = mode == "replace-fails" ? target : mode == "retire-fails" ? legacy : null;
        if (locked != null)
        {
            using var held = new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.Read);
            app.Sync();
        }
        else app.Sync();
        if (mode == "replace-fails")
        {
            Check(File.ReadAllText(target) == original, "Failed replacement changed original");
            Check(File.Exists(legacy) && File.Exists(loader), "Failed replacement retired legacy files");
            Check(!Directory.EnumerateFiles(pc, "*.tmp").Any(), "Failed replacement left temporary output");
        }
        if (mode == "retire-fails") Check(File.Exists(legacy), "Fixture failed to hold legacy file");
        app.Sync();
        string saved = File.ReadAllText(target);
        int count = saved.Split("F11 cycle fullscreen").Length - 1;
        Check(count == (mode is "empty-legacy" or "no-legacy" ? 0 : 1), "Lost or duplicated migrated binding");
        Check(saved.Contains("q quit") && saved.Contains("SPACE cycle pause"), "Lost existing bindings");
        if (mode == "normal") Check(saved.Contains("F10 cycle mute"), "Did not refresh managed bindings");
        if (mode == "no-legacy") Check(saved == original, "Changed already current input.conf");
        Check(!File.Exists(legacy) && !File.Exists(loader), "Successful retry did not retire legacy files");
        if (mode == "crlf") Check(!saved.Replace("\r\n", "").Contains('\n'), "Changed line endings");
        app.Sync(); Check(File.ReadAllText(target) == saved, "Migration is not idempotent");
        Pass("migration-" + mode);
    }

    foreach (string version in new[] { "3.5.0", "3.6.0" })
    {
        var http = new FixtureHttp();
        string dir = Path.Combine(root, version); Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "version.txt"), version + "\n");
        var index = await new Production(dir, http).Packs();
        Check(index.PackageVersion == version, "Selected another release's packs");
        Check(http.Urls[0].EndsWith("/releases/download/" + version + "/packs.json"), "Did not request exact installed tag");
        Check(!http.Urls.Any(u => u.EndsWith("/latest")), "Component lookup requested latest");
        Check(!http.Urls.Any(u => u.Contains("api.github.com")), "Component lookup used the rate-limited REST API");
        Check(index.Packs.Single().Url == $"https://github.com/the-database/mpv-upscale-2x_animejanai/releases/download/{version}/component-rife.7z",
            "Pack URL isn't the release download URL");
        Pass("installed-tag-" + version);
    }
    {
        var http = new FixtureHttp();
        var release = await new Production(root, http).Latest();
        Check(release.Tag == "3.5.0" && http.Urls[0].EndsWith("/releases/latest") && http.Urls[1].EndsWith("/releases/tags/3.5.0"),
            "Changed application-update selection");
        Check(release.Assets.Any(a => a.Name == "packs.json"), "Lost the API's file list");
        Pass("application-latest-control");
    }
    {
        // the REST API rate limited (403): the update's files are found by name instead
        var http = new FixtureHttp { ApiLimited = true };
        var release = await new Production(root, http).Latest();
        Check(release.Tag == "3.5.0", "Lost the latest tag without the API");
        Check(release.Assets.Select(a => a.Name).SequenceEqual(new[] { "manifest.json",
            "mpv-upscale-2x_animejanai-overlay-3.5.0.7z", "mpv-upscale-2x_animejanai-full-package-3.5.0.7z.001",
            "mpv-upscale-2x_animejanai-full-package-3.5.0.7z.002" }), "Wrong files without the API: " +
            string.Join(", ", release.Assets.Select(a => a.Name)));
        Check(release.Assets.All(a => a.Url.Contains("/releases/download/3.5.0/")), "Probed files aren't download URLs");
        Pass("application-latest-rate-limited");
    }
    {
        var http = new FixtureHttp();
        bool failed = false;
        try { await new Production(root, http).Packs(); }
        catch (InvalidOperationException) { failed = true; }
        Check(failed && http.Urls.Count == 0, "Missing installed version selected network packs");
        Pass("missing-version");
    }
    {
        var http = new FixtureHttp();
        string dir = Path.Combine(root, "unpublished"); Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "version.txt"), "3.7.0");
        bool failed = false;
        try { await new Production(dir, http).Packs(); }
        catch (InvalidOperationException) { failed = true; }
        Check(failed && http.Urls.Count == 1, "Missing tag silently fell back to another release");
        Pass("missing-release");
    }
    {
        var http = new FixtureHttp();
        var index = await new Production(Path.Combine(root, "3.6.0"), http, false).Packs();
        Check(index.PackageVersion == "3.6.0" && http.Urls[0].EndsWith("/3.6.0/packs-linux-x64.json"), "Wrong platform index");
        Pass("linux-index-control");
    }
    {
        var http = new FixtureHttp(); string packs = Path.Combine(root, "local-packs"); Directory.CreateDirectory(packs);
        File.WriteAllText(Path.Combine(packs, "packs.json"), FixtureHttp.Index("3.6.0"));
        Environment.SetEnvironmentVariable("ANIMEJANAI_PACKS_DIR", packs);
        var index = await new Production(root, http).Packs();
        Environment.SetEnvironmentVariable("ANIMEJANAI_PACKS_DIR", null);
        Check(index.PackageVersion == "3.6.0" && http.Urls.Count == 0, "Local pack override used network");
        Pass("local-pack-control");
    }
    {
        var http = new FixtureHttp();
        string dir = Path.Combine(root, "pinned-components"); Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "version.txt"), "3.6.1-test.1");
        File.WriteAllText(Path.Combine(dir, "manifest.json"),
            "{\"package_version\":\"3.6.1-test.1\",\"component_package_version\":\"3.6.0\"}");
        var app = new Production(dir, http);
        var index = await app.Packs();
        Check(index.PackageVersion == "3.6.0" && http.Urls[0].Contains("/releases/download/3.6.0/"),
            "Test package did not select its explicit component release");
        Check(app.Mismatch(index) == null, "Rejected explicitly selected matching packs");
        Check(app.Mismatch(index with { PackageVersion = "3.5.0" }) != null,
            "Explicit pin allowed a different component release");
        Pass("explicit-component-release");
    }
    {
        var app = new Production(Path.Combine(root, "3.6.0"), new FixtureHttp());
        var index = await app.Packs();
        Check(app.Mismatch(index) == null, "Rejected normal matching release");
        Check(app.Mismatch(index with { PackageVersion = "3.5.0" }) != null,
            "Normal package accepted a different release");
        Pass("normal-version-validation");
    }
    {
        // The non-journaled update's preflight: a replaced file held open by another program stops
        // the update before anything changes; preserved files, the running updater, files the update
        // doesn't replace and read-only files don't.
        string src = Path.Combine(root, "preflight-src"), dst = Path.Combine(root, "preflight-dst");
        foreach (var rel in new[] { "a.dll", "sub/b.txt", "animejanai/animejanai.conf", "AnimeJaNaiUpdater.exe", "new.txt" })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(src, rel))!);
            File.WriteAllText(Path.Combine(src, rel), "new");
            if (rel == "new.txt") continue;
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(dst, rel))!);
            File.WriteAllText(Path.Combine(dst, rel), "old");
        }
        var preserve = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "animejanai/animejanai.conf" };
        File.SetAttributes(Path.Combine(dst, "a.dll"), FileAttributes.ReadOnly);
        using (new FileStream(Path.Combine(dst, "animejanai/animejanai.conf"), FileMode.Open, FileAccess.Read, FileShare.Read))
        using (new FileStream(Path.Combine(dst, "AnimeJaNaiUpdater.exe"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Production.Preflight(src, dst, preserve, "AnimeJaNaiUpdater.exe");
            string? error = null;
            using (new FileStream(Path.Combine(dst, "sub", "b.txt"), FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                try { Production.Preflight(src, dst, preserve, "AnimeJaNaiUpdater.exe"); }
                catch (IOException e) { error = e.Message; }
            }
            Check(error != null && error.StartsWith("sub/b.txt is in use"), "Preflight missed a file in use: " + error);
            Check(File.ReadAllText(Path.Combine(dst, "sub", "b.txt")) == "old", "Preflight changed a file");
            Production.Preflight(src, dst, preserve, "AnimeJaNaiUpdater.exe");
        }
        Pass("preflight-in-use");
    }
    {
        // Installed copy vs zip copy: the setup's uninstaller (unins000.exe ...) or its marker.
        string dir = Path.Combine(root, "copy-kind"); Directory.CreateDirectory(dir);
        Check(!Production.SetupInstall(dir), "An empty folder counted as installed");
        File.WriteAllText(Path.Combine(dir, "uninstall-notes.exe"), "");
        File.WriteAllText(Path.Combine(dir, "unins.exe"), "");
        Check(!Production.SetupInstall(dir), "Another exe named like an uninstaller counted as installed");
        File.WriteAllText(Path.Combine(dir, "unins000.exe"), "");
        Check(Production.SetupInstall(dir), "An install with unins000.exe counted as a zip copy");
        File.Delete(Path.Combine(dir, "unins000.exe"));
        File.WriteAllText(Path.Combine(dir, "installed-by-setup.txt"), "");
        Check(Production.SetupInstall(dir), "The setup's marker was ignored");
        // The installer's uninstall entry (InstallLocation has a trailing separator, App Path none).
        File.WriteAllText(Path.Combine(dir, "unins000.exe"), "");
        Check(Production.SetupInstall(dir, dir + Path.DirectorySeparatorChar, dir), "The entry naming this folder made it a zip copy");
        Check(Production.SetupInstall(dir, dir.ToUpperInvariant() + Path.DirectorySeparatorChar), "Folder case decided the copy kind");
        string elsewhere = Path.Combine(root, "installed-elsewhere");
        Check(!Production.SetupInstall(dir, elsewhere + Path.DirectorySeparatorChar, elsewhere),
            "A copy of the installed folder (the entry names another folder) took the installed copy's id");
        // both AppIds' entries: this folder's makes it the installed copy, whatever the other names
        Check(Production.SetupInstall(dir, elsewhere, dir), "An entry for the other AppId hid this folder's");
        string zip = Path.Combine(root, "copy-kind-zip"); Directory.CreateDirectory(zip);
        Check(!Production.SetupInstall(zip, zip), "An entry naming a folder without the setup's files made it installed");
        Check(Production.InstallerAppIds.Length == 2 && Production.InstallerAppIds.OrderBy(i => i).SequenceEqual(Production.UpdaterAppIds.OrderBy(i => i)),
            $"The updater reads other AppIds ({string.Join(",", Production.UpdaterAppIds)}) than the installer has ({string.Join(",", Production.InstallerAppIds)})");
        Pass("copy-kind");
    }
    {
        // Only this copy's ref counts: a plain ref naming another copy's launcher is another copy's.
        string Show(string? appPath, bool hasRef = true) => JsonSerializer.Serialize(new
        {
            app_id = "mpv-animejanai", app_path = appPath, has_ref = hasRef, ref_id = "mpv-animejanai",
            packs = new object[]
            {
                new { name = "trt-runtime", version = "11.4", dir = @"C:\s\packs\trt-runtime\11.4", installed = true },
                new { name = "trt-sm89", version = "11.4", dir = @"C:\s\packs\trt-sm89\11.4", installed = false },
            },
        });
        string me = @"C:\Apps\mpv-AnimeJaNai\mpvnet.exe";
        var own = Production.OwnRef(Show(@"c:\apps\MPV-AnimeJaNai\.\mpvnet.exe"), me);
        Check(own is not null && own.Packs.Count == 1 && own.Packs.ContainsKey("trt-runtime"), "Did not read this copy's ref");
        Check(Production.OwnRef(Show(@"C:\Other\mpv-AnimeJaNai\mpvnet.exe"), me) is null, "Took another copy's ref as this copy's");
        Check(Production.OwnRef(Show(null, hasRef: false), me) is null, "Took a missing ref as this copy's");
        Check(Production.OwnRef("not json", me) is null, "Unreadable show output counted as a ref");
        Pass("own-ref");
    }
    {
        var loc = Production.Location("""
            {"available": false, "default_root": "C:\\u\\aji", "moved": false, "relative": true,
             "root": "D:\\p\\animejanai\\runtime", "setting": "animejanai\\runtime",
             "settings_file": "D:\\p\\aji-runtime.conf", "source": "settings", "target": null}
            """);
        Check(loc is { Available: false, Source: "settings", Relative: true, Folder: @"D:\p\animejanai\runtime" }, "Misread location --json");
        var moved = Production.Location("""{"available": false, "moved": true, "root": "C:\\u\\aji", "target": "E:\\aji"}""");
        Check(moved is { Folder: @"E:\aji", Source: null }, "A moved store's folder isn't its target (or an old aji-runtime got a source)");
        Pass("store-location");
    }
    {
        // The package's user_preserve keeps a copy's store setting and the store inside it.
        var preserve = new HashSet<string>(Production.BuilderUserPreserve, StringComparer.OrdinalIgnoreCase);
        Check(Production.Preserved("aji-runtime.conf", preserve), "aji-runtime.conf isn't preserved");
        Check(Production.Preserved("animejanai/runtime/packs/trt-runtime/11.4/nvinfer_11.dll", preserve), "animejanai/runtime isn't preserved");
        Check(!Production.Preserved("aji-runtime.exe", preserve) && !Production.Preserved("animejanai/runtime-notes.txt", preserve),
            "Preserved more than the store");
        string manifest = Path.Combine(root, "preserve-manifest.json");
        File.WriteAllText(manifest, JsonSerializer.Serialize(new { user_preserve = Production.BuilderUserPreserve }));
        Check(Production.UserPreserve(manifest).SetEquals(preserve), "The updater reads user_preserve differently");
        Pass("user-preserve-store");
    }
    {
        // TensorRT declined before any setup (the installer's --decline tensorrt on a fresh install):
        // components.json gets the mark alone, so the packs are still inferred from disk and the setup
        // still counts as not run (RIFE stays preselected); the mark survives the first record.
        string dir = Path.Combine(root, "declined-fresh");
        Directory.CreateDirectory(Path.Combine(dir, "animejanai", "rife"));
        File.WriteAllText(Path.Combine(dir, "animejanai", "rife", "rife.onnx"), "model");
        var app = new Production(dir, new FixtureHttp());
        var rife = new Pack("rife", "component-rife.7z", null, 1, ["animejanai/rife/rife.onnx"], "rife");
        var runtime = new Pack("trt-runtime", "component-trt-runtime.7z", null, 1, ["animejanai/inference/nvinfer_11.dll"], "inference_runtime");
        var sm86 = new Pack("trt-sm86", "component-trt-sm86.7z", null, 1, ["animejanai/inference/nvinfer_builder_resource_sm86.dll"], "inference_runtime");
        var index = new PackIndex("3.6.0", [runtime, sm86, rife]);
        List<string> rec = ["trt-runtime", "trt-sm86"];
        Check(app.NeverManaged() && app.Declined().Count == 0, "A fresh folder isn't unmanaged and undeclined");
        app.SetDeclined(true);
        string file = Path.Combine(dir, "components.json");
        Check(File.Exists(file) && !File.ReadAllText(file).Contains("installed"), "The decline wrote an installed record");
        Check(app.Declined().Contains("tensorrt"), "The decline was lost when components.json didn't exist yet");
        Check(app.NeverManaged(), "A decline alone made the setup count as run");
        var installed = app.Installed(index);
        Check(installed.ContainsKey("rife") && installed.Count == 1, "A decline alone stopped the disk inference");
        Check(app.Preselect(rife, installed, rec), "RIFE isn't preselected on a never-managed install");
        Check(!app.Preselect(runtime, installed, rec) && !app.Preselect(sm86, installed, rec),
            "A declined TensorRT's packs are still preselected (the decline is per group, not per pack)");
        app.WriteInstalled(installed);
        Check(app.Declined().Contains("tensorrt") && !app.NeverManaged(), "Recording the packs lost the decline");
        Check(new Production(dir, new FixtureHttp()).Declined().Contains("tensorrt"), "The decline didn't persist");
        // an explicit install of a TensorRT pack takes it back; then the packs are preselected again
        app = new Production(dir, new FixtureHttp());
        app.SetDeclined(false);
        Check(!app.Declined().Contains("tensorrt") && app.Installed(index).ContainsKey("rife"), "Taking back the decline lost the record");
        Check(app.Preselect(runtime, installed, rec), "A taken-back decline still leaves TensorRT out");
        // installed TensorRT: the mark doesn't leave its packs out (they stay current)
        app.SetDeclined(true);
        installed["trt-runtime"] = "11.4";
        Check(app.Preselect(sm86, installed, rec), "A declined mark left out the packs of an installed TensorRT");
        Pass("tensorrt-declined");
    }
    {
        // a components.json from before the mark reads as it did; taking back a mark on a folder
        // without a file writes nothing
        string dir = Path.Combine(root, "declined-legacy"); Directory.CreateDirectory(dir);
        var app = new Production(dir, new FixtureHttp());
        app.SetDeclined(false);
        Check(!File.Exists(Path.Combine(dir, "components.json")), "Taking back nothing wrote components.json");
        File.WriteAllText(Path.Combine(dir, "components.json"), "{\"installed\":{\"rife\":\"4.25\"}}");
        Check(app.Declined().Count == 0 && app.Installed(new PackIndex("3.6.0", [])).ContainsKey("rife"),
            "An older components.json reads differently");
        Pass("tensorrt-declined-legacy-file");
    }
    {
        // TensorRT declined with a builder pack still installed from before (no runtime): a dependency
        // bump makes --auto update that pack, which must not take the decline back (only an explicit
        // --install or --include tensorrt does), nor install the runtime
        string dir = Path.Combine(root, "declined-auto-bump");
        Directory.CreateDirectory(Path.Combine(dir, "animejanai", "inference"));
        Directory.CreateDirectory(Path.Combine(dir, "animejanai", "rife"));
        File.WriteAllText(Path.Combine(dir, "animejanai", "inference", "nvinfer_builder_resource_sm86.dll"), "11.4");
        File.WriteAllText(Path.Combine(dir, "animejanai", "rife", "rife.onnx"), "model");
        File.WriteAllText(Path.Combine(dir, "manifest.json"), "{\"deps\":{\"inference_runtime\":\"11.5\",\"rife\":\"4.25\"}}");
        File.WriteAllText(Path.Combine(dir, "components.json"),
            "{\"installed\":{\"trt-sm86\":\"11.4\",\"rife\":\"4.25\"},\"declined\":[\"tensorrt\"]}");
        var app = new Production(dir, new FixtureHttp())
        {
            Index = new PackIndex("", [
                new Pack("trt-runtime", "component-trt-runtime.7z", "packs/component-trt-runtime.7z", 1, ["animejanai/inference/nvinfer_11.dll"], "inference_runtime"),
                new Pack("trt-sm86", "component-trt-sm86.7z", "packs/component-trt-sm86.7z", 1, ["animejanai/inference/nvinfer_builder_resource_sm86.dll"], "inference_runtime"),
                new Pack("rife", "component-rife.7z", "packs/component-rife.7z", 1, ["animejanai/rife/rife.onnx"], "rife")]),
            Gpus = [new NvidiaGpu("NVIDIA GeForce RTX 3080", 8, 6, "aaa")],
        };
        Check(await app.Auto() == 0, "--auto failed");
        Check(app.Extracted.SequenceEqual(["trt-sm86"]), "--auto installed " + string.Join(", ", app.Extracted) + ", not just the bumped builder pack");
        var after = new Production(dir, new FixtureHttp());
        Check(after.Declined().Contains("tensorrt"), "--auto updating a builder pack took the decline back");
        var installed = after.Installed(app.Index);
        Check(installed.GetValueOrDefault("trt-sm86") == "11.5" && !installed.ContainsKey("trt-runtime"), "The record after --auto is wrong");
        // again: nothing to do, still declined
        app.Extracted.Clear();
        Check(await app.Auto() == 0 && app.Extracted.Count == 0 && after.Declined().Contains("tensorrt"), "A second --auto changed something");
        // --auto --include tensorrt takes it back and installs the runtime
        app.autoInclude.Add("tensorrt");
        Check(await app.Auto() == 0 && app.Extracted.SequenceEqual(["trt-runtime"]), "--include tensorrt didn't install the runtime");
        Check(!new Production(dir, new FixtureHttp()).Declined().Contains("tensorrt"), "--include tensorrt didn't take the decline back");
        Pass("tensorrt-declined-auto-update");
    }
    {
        // the AppImage: its install folder is the read-only image, so components.json (and the mark
        // AppRun's --no-tensorrt writes) is in the data folder AppRun exports as ANIMEJANAI_ROOT
        string image = Path.Combine(root, "appimage-image"), data = Path.Combine(root, "appimage-data");
        Directory.CreateDirectory(image); Directory.CreateDirectory(data);
        File.WriteAllText(Path.Combine(data, "components.json"), "{\n  \"declined\": [\n    \"tensorrt\"\n  ]\n}\n");
        Environment.SetEnvironmentVariable("ANIMEJANAI_APPIMAGE", "1");
        Environment.SetEnvironmentVariable("ANIMEJANAI_ROOT", data);
        try
        {
            var app = new Production(image, new FixtureHttp());
            Check(app.ComponentsPath == Path.Combine(data, "components.json"), "The AppImage's components.json isn't in its data folder");
            Check(app.Declined().Contains("tensorrt"), "The updater doesn't see the AppImage's decline");
            var runtime = new Pack("trt-runtime", "component-trt-runtime.7z", null, 1, ["animejanai/inference/libnvinfer.so.11"], "inference_runtime");
            Check(!app.Preselect(runtime, app.Installed(new PackIndex("", [runtime])), ["trt-runtime"]),
                "The AppImage's declined TensorRT is still preselected");
            app.SetDeclined(false);
            Check(!File.ReadAllText(Path.Combine(data, "components.json")).Contains("tensorrt") &&
                  !File.Exists(Path.Combine(image, "components.json")), "Taking the decline back wrote to the wrong place");
        }
        finally
        {
            Environment.SetEnvironmentVariable("ANIMEJANAI_APPIMAGE", null);
            Environment.SetEnvironmentVariable("ANIMEJANAI_ROOT", null);
        }
        Check(new Production(image, new FixtureHttp()).ComponentsPath == Path.Combine(image, "components.json"),
            "Outside the AppImage components.json moved");
        Pass("tensorrt-declined-appimage");
    }
    {
        // TensorRT is off by default on a GPU that runs the built-in CUDA kernels (RTX 30 and newer):
        // --auto (the Manager's first-run setup) leaves it out of a fresh install there, installs it on
        // an RTX 20 / GTX 16 series GPU, keeps an installed one current, and installs it when asked
        PackIndex OffIndex() => new("", [
            new Pack("trt-runtime", "component-trt-runtime.7z", "packs/component-trt-runtime.7z", 1, ["animejanai/inference/nvinfer_11.dll"], "inference_runtime"),
            new Pack("trt-sm75", "component-trt-sm75.7z", "packs/component-trt-sm75.7z", 1, ["animejanai/inference/nvinfer_builder_resource_sm75.dll"], "inference_runtime"),
            new Pack("trt-sm86", "component-trt-sm86.7z", "packs/component-trt-sm86.7z", 1, ["animejanai/inference/nvinfer_builder_resource_sm86.dll"], "inference_runtime"),
            new Pack("rife", "component-rife.7z", "packs/component-rife.7z", 1, ["animejanai/rife/rife.onnx"], "rife")]);
        var rtx3080 = new NvidiaGpu("NVIDIA GeForce RTX 3080", 8, 6, "aaa");
        var rtx2080 = new NvidiaGpu("NVIDIA GeForce RTX 2080", 7, 5, "bbb");
        Production Fixture(string name, NvidiaGpu gpu)
        {
            string dir = Path.Combine(root, name);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "manifest.json"), "{\"deps\":{\"inference_runtime\":\"11.5\",\"rife\":\"4.25\"}}");
            return new Production(dir, new FixtureHttp()) { Index = OffIndex(), Gpus = [gpu] };
        }
        string Got(Production app) => string.Join(", ", app.Extracted.Order());

        var app = Fixture("trt-off-fresh-native", rtx3080);
        Check(await app.Auto() == 0, "--auto failed");
        Check(Got(app) == "rife", "A fresh --auto on an RTX 3080 installed " + Got(app) + ", not RIFE alone");
        Check(!app.Declined().Contains("tensorrt"), "Off by default wrote the declined mark");
        Check(!app.Preselect(app.Index.Packs[0], app.Installed(app.Index), ["trt-runtime", "trt-sm86"], native: true),
            "TensorRT is preselected where it's off by default");
        app.Extracted.Clear();
        Check(await app.Auto() == 0 && app.Extracted.Count == 0, "A second --auto on an RTX 3080 installed " + Got(app));
        Pass("tensorrt-off-fresh-native");

        app = Fixture("trt-off-fresh-turing", rtx2080);
        Check(await app.Auto() == 0, "--auto failed");
        Check(Got(app) == "rife, trt-runtime, trt-sm75", "A fresh --auto on an RTX 2080 installed " + Got(app));
        Pass("tensorrt-required-fresh-turing");

        // installed TensorRT on an RTX 3080: a dependency bump updates it, and its missing builder pack installs
        app = Fixture("trt-off-installed-native", rtx3080);
        string inf = Path.Combine(root, "trt-off-installed-native", "animejanai", "inference");
        Directory.CreateDirectory(inf);
        File.WriteAllText(Path.Combine(inf, "nvinfer_11.dll"), "11.4");
        File.WriteAllText(Path.Combine(root, "trt-off-installed-native", "components.json"), "{\"installed\":{\"trt-runtime\":\"11.4\"}}");
        Check(await app.Auto() == 0, "--auto failed");
        Check(Got(app) == "trt-runtime, trt-sm86", "--auto with TensorRT installed on an RTX 3080 installed " + Got(app));
        var installed = new Production(Path.Combine(root, "trt-off-installed-native"), new FixtureHttp()).Installed(app.Index);
        Check(installed.GetValueOrDefault("trt-runtime") == "11.5" && installed.GetValueOrDefault("trt-sm86") == "11.5",
            "An installed TensorRT didn't stay current where it's off by default");
        Pass("tensorrt-off-installed-stays-current");

        app = Fixture("trt-off-include-native", rtx3080);
        app.autoInclude.Add("tensorrt");
        Check(await app.Auto() == 0, "--auto failed");
        Check(Got(app) == "rife, trt-runtime, trt-sm86", "--auto --include tensorrt on an RTX 3080 installed " + Got(app));
        Pass("tensorrt-off-include-native");
    }
    Console.WriteLine($"Completed {passed} updater regression cases.");
    return 0;
}
catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }

class FixtureHttp : HttpMessageHandler
{
    public List<string> Urls = new();
    public bool ApiLimited;
    public static string Index(string version) => JsonSerializer.Serialize(new { package_version = version,
        packs = new[] { new { name = "rife", asset = "component-rife.7z", bytes = 1, files = new[] { "fixture" } } } });
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var url = request.RequestUri!; Urls.Add(url.ToString());
        string path = url.AbsolutePath, version = path.Contains("3.6.0") ? "3.6.0" : "3.5.0";
        if (path.Contains("3.7.0")) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        if (path.EndsWith("/releases/latest"))
        {
            var moved = new HttpResponseMessage(HttpStatusCode.Found);
            moved.Headers.Location = new Uri("https://github.com/the-database/mpv-AnimeJaNai/releases/tag/3.5.0");
            return Task.FromResult(moved);
        }
        if (url.Host == "api.github.com" && ApiLimited)
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
        if (request.Method == HttpMethod.Head)
        {
            string name = path[(path.LastIndexOf('/') + 1)..];
            bool published = name is "manifest.json" or "mpv-upscale-2x_animejanai-overlay-3.5.0.7z"
                or "mpv-upscale-2x_animejanai-full-package-3.5.0.7z.001" or "mpv-upscale-2x_animejanai-full-package-3.5.0.7z.002";
            return Task.FromResult(new HttpResponseMessage(published ? HttpStatusCode.OK : HttpStatusCode.NotFound));
        }
        string body = path.EndsWith(".json") ? Index(version) : JsonSerializer.Serialize(new {
            tag_name = version, assets = new[] {
                new { name = "packs.json", browser_download_url = $"https://fixture.invalid/{version}/packs.json" },
                new { name = "packs-linux-x64.json", browser_download_url = $"https://fixture.invalid/{version}/packs-linux-x64.json" }
            } });
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
    }
}
