// AnimeJaNaiUpdater — keeps an installed mpv-upscale-2x_animejanai folder up to date in place,
// preserving user files, and manages hardware-specific component packs ("AnimeJaNai Manager").
// Ships at the install root next to mpvnet.exe.
//
//   AnimeJaNaiUpdater.exe --check        prints UPDATE_AVAILABLE <ver> | UP_TO_DATE <ver> (for the lua)
//   AnimeJaNaiUpdater.exe --apply        waits for mpv to close, downloads + applies, relaunches mpv
//   AnimeJaNaiUpdater.exe --components   detect GPU, list installed/available packs + recommendation
//   AnimeJaNaiUpdater.exe --install X    download + install component pack X
//   AnimeJaNaiUpdater.exe --remove X     delete component pack X's files (trt-runtime: TensorRT is
//                                        then declined, see below)
//   AnimeJaNaiUpdater.exe --decline tensorrt   turn TensorRT down (the setup installer, when its box
//                                        is unticked): automatic installs leave it out from now on
//   AnimeJaNaiUpdater.exe --auto         install everything the detected hardware recommends
//                         [--include <packs>] [--exclude <packs>] also / not these packs; both take
//                         "tensorrt" for every trt-* pack: --exclude tensorrt also declines it,
//                         --include tensorrt installs what this hardware needs of it and clears that
//   AnimeJaNaiUpdater.exe --storage --json            where this copy keeps TensorRT (for the Manager)
//   AnimeJaNaiUpdater.exe --storage inside|shared|DIR keep it there from now on; the packs move along
//
// Update size is tiered: if the latest release's heavy deps match what's installed (compared via
// manifest.json) only the small overlay archive is fetched; otherwise the full package.
//
// Component packs are subsets of the install (TensorRT runtime, per-GPU-generation builder
// resources, RIFE models), emitted by the package builder as component-<name>.7z + packs.json
// release assets. Archives are rooted at the install dir, so extraction is installation;
// packs.json carries each pack's file list, so removal is deletion. Installed state lives in
// components.json at the install root (inferred from disk for installs that predate it).
//
// TensorRT is optional: the core's built-in CUDA kernels (aji_cuda) run on GeForce RTX 30 and newer
// without it (a model they can't run fails there), while RTX 20 / GTX 16 series GPUs need it for CUDA.
// Turning it down ("declined": ["tensorrt"] in components.json) makes --auto leave out the TensorRT
// packs that aren't installed; the ones that are stay up to date (--auto --exclude tensorrt leaves
// them all out for that run). Set by --decline tensorrt, --auto --exclude tensorrt and --remove
// trt-runtime, written before any download; cleared by --install of a trt-* pack and --auto --include
// tensorrt. A components.json with only the mark records no packs: they're inferred from disk as
// without one. The rules are ComponentsFile's and TensorRtChoice's (ComponentChoices.cs).
// Dev override: set ANIMEJANAI_PACKS_DIR to a local directory with packs.json + archives.
//
// Shared pack store: when manifest.json pins a shared runtime release ("runtime": its index URL and
// SHA-256) and aji-runtime(.exe) ships beside this updater, the TensorRT runtime and the builder packs
// live in a pack store instead (the-database/aji-runtime), as app "mpv-animejanai". Which store is
// aji-runtime's choice: the settings file aji-runtime.conf beside it, else the per-user store shared with
// the other apps (%LOCALAPPDATA%\the-database\aji or ~/.local/share/the-database/aji). Every change to
// them is one `aji-runtime ensure` with the install's full set, which also writes
// animejanai/inference/aji-runtime.json (libaji, the Lua scripts and the Manager read it).
// Each copy has its own ref: the copy the setup installer made (its unins000.exe, or the marker the
// installer writes first, in the folder the installer's uninstall entry names, or with no entry yet)
// keeps the plain id "mpv-animejanai"; any other Windows copy (a portable zip, a copy of the installed folder)
// passes --per-copy --app-path <its launcher>, so its ref is "mpv-animejanai-<8 hex>" of its path. The
// packs count as installed only when the ref show reads names this copy's launcher and aji-runtime.json
// is there; another copy's ref is never changed or dropped. A zip copy that has no settings file and no
// TensorRT yet gets `store = animejanai\runtime` (inside its folder, relative, so the folder can be
// moved or copied to another PC); --storage switches it (aji-runtime use) for AnimeJaNai Manager >
// Components > Storage. The package never ships aji-runtime.conf, and updates preserve it.
// Files an older version installed into the install folder are taken over by the store (matched by
// SHA-256) and then deleted here. RIFE stays this release's component pack. The pack names,
// --components --json and the exit codes stay the same, so the Manager and the installer don't
// change. The uninstaller runs `aji-runtime unref`. Without the runtime index (offline), an install
// that hasn't moved to the store keeps its own packs. ANIMEJANAI_RUNTIME_MIRROR=<dir> installs the
// store packs from a folder holding the runtime release's packs-<platform>.json and archives;
// AJI_RUNTIME_STORE=<dir> (read by aji-runtime) points the store at a test folder.

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using AnimeJaNai.Updates;
using static Downloader;

const string Repo = "the-database/mpv-upscale-2x_animejanai";

// Single-file exe: BaseDirectory is the folder the exe runs from = the install root.
string installDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, '/');

// Platform-specific names come from the install's manifest.json so this same code works on Windows
// and (later) Linux. Fallbacks keep older installs (no manifest fields) working on Windows.
string localManifest = Path.Combine(installDir, "manifest.json");
string playerExe = ReadManifestString(localManifest, "player_executable", "mpvnet.exe");
string archiveTool = ReadManifestString(localManifest, "archive_tool", "7z.exe");
// The thing to *launch* (vs. the process name to wait on). On Windows the
// player exe is both; on Linux the launcher (mpv-animejanai) wraps the mpv
// binary to set --config-dir + the bundled library path. Falls back to the
// player exe for older installs / Windows.
string playerLauncher = ReadManifestString(localManifest, "player_launcher", playerExe);
// Release assets are shared across platforms on one tag, suffixed by RID
// (…-linux-x64.tar.zst / overlay-…-linux-x64.7z / manifest-linux-x64.json).
// Windows keeps its legacy unsuffixed names. This RID selects our platform's
// assets from a release that may carry both.
string platformRid = ReadManifestString(localManifest, "platform", "win-x64");
bool isWinRid = platformRid == "win-x64";
// True if an asset belongs to our platform: Windows = anything not tagged
// "linux"; otherwise the name must carry our RID.
bool RidMatch(string name) => isWinRid ? !name.Contains("linux") : name.Contains(platformRid);

// The shared pack store: the runtime release this package pins, and the tool that manages the store.
string ajiRuntime = Path.Combine(installDir, OperatingSystem.IsWindows() ? "aji-runtime.exe" : "aji-runtime");
string? runtimeIndexUrl = ReadManifestNested(localManifest, "runtime", "index_url");
string? runtimeIndexSha = ReadManifestNested(localManifest, "runtime", "index_sha256");
string? runtimeMirror = Environment.GetEnvironmentVariable("ANIMEJANAI_RUNTIME_MIRROR") is { Length: > 0 } mirror ? mirror : null;
// Not in the AppImage: its AppRun installs TensorRT into the store itself (ref
// mpv-animejanai-appimage), and this updater runs from the read-only image there.
bool storeMode = (runtimeIndexUrl is not null && runtimeIndexSha is not null || runtimeMirror is not null) && File.Exists(ajiRuntime) &&
                 Environment.GetEnvironmentVariable("ANIMEJANAI_APPIMAGE") != "1";
// Where components.json is: the install root, except in the AppImage, whose install folder is the
// read-only image: there it's the writable data folder AppRun exports as ANIMEJANAI_ROOT, where AppRun
// keeps TensorRT's declined mark too (--no-tensorrt), so --components --json reports it.
string componentsRoot = Environment.GetEnvironmentVariable("ANIMEJANAI_APPIMAGE") == "1" &&
                        Environment.GetEnvironmentVariable("ANIMEJANAI_ROOT") is { Length: > 0 } dataRoot
    ? dataRoot
    : installDir;
const string StoreAppId = "mpv-animejanai";
// Written by the setup installer (installer/animejanai.iss) before it first runs this updater.
const string SetupMarker = "installed-by-setup.txt";
string inferenceDir = Path.Combine(installDir, "animejanai", "inference");
// Each copy of the player has its own ref. A copy the setup installer made keeps the plain id (its
// uninstaller unrefs it); any other copy on Windows (a portable zip, maybe next to an installed copy or
// an older zip) uses a per-copy id derived from its path, so copies never read or change each other's
// ref. On Linux every install outside the AppImage keeps the plain id.
bool zipCopy = OperatingSystem.IsWindows() && !IsSetupInstall(installDir, SetupInstallLocations());
string appPath = Path.Combine(installDir, playerLauncher);
string[] StoreIdArgs() => zipCopy ? ["--app-id", StoreAppId, "--per-copy", "--app-path", appPath] : ["--app-id", StoreAppId];
// A zip copy's default store: inside its own folder (relative to aji-runtime.conf at the install root).
const string InsideStore = @"animejanai\runtime";
string insideStoreDir = Path.Combine(installDir, "animejanai", "runtime");

// NVML ships in the NVIDIA driver as nvml.dll on Windows and libnvidia-ml.so.1
// on Linux; remap the DllImport library name on non-Windows so GPU detection
// (ListNvidiaGpus) works cross-platform without per-OS P/Invoke declarations.
if (!OperatingSystem.IsWindows())
{
    NativeLibrary.SetDllImportResolver(typeof(Nvml).Assembly, (name, asm, search) =>
        name == "nvml.dll" ? NativeLibrary.Load("libnvidia-ml.so.1", asm, search)
                           : IntPtr.Zero);
}

string mode = args.Length > 0 ? args[0].ToLowerInvariant() : "--check";
// --auto's --include / --exclude (comma-separated packs, or "tensorrt"), and this run's change to
// TensorRT's declined mark (SetTensorRtDeclined), null for none.
HashSet<string> AutoList(string flag) => mode == "--auto" && Array.IndexOf(args, flag) is int at and >= 0 && at + 1 < args.Length
    ? args[at + 1].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.OrdinalIgnoreCase)
    : [];
var autoInclude = AutoList("--include");
var autoExclude = AutoList("--exclude");
bool? tensorRtDeclineChange = null;

try
{
    switch (mode)
    {
        case "--check-install" when args.Length == 2:
            AddonUpdateTransaction.RequireAppsClosed(Path.GetFullPath(args[1]));
            return 0;
        case "--prepare-uninstall":
            await AddonUpdateTransaction.PrepareUninstallAsync(installDir);
            return 0;
        case "--recover":
            await AddonUpdateTransaction.RecoverAsync(installDir);
            Console.WriteLine("Update recovery completed. Addon settings and data were preserved.");
            return 0;
        case "--recover-target" when args.Length == 2:
            await AddonUpdateTransaction.RecoverAsync(Path.GetFullPath(args[1]));
            return 0;
        case "--apply-staged" when args.Length == 3:
        {
            string target = Path.GetFullPath(args[1]), source = Path.GetFullPath(args[2]);
            var preserved = ReadUserPreserve(Path.Combine(target, "manifest.json"));
            preserved.UnionWith(ReadUserPreserve(Path.Combine(source, "manifest.json")));
            await AddonUpdateTransaction.ApplyAsync(source, target, preserved);
            Console.WriteLine("Installation completed. Existing user settings and addon data were preserved.");
            return 0;
        }
        case "--check":
            await CheckAsync();
            return 0;
        case "--apply":
            return await ApplyAsync();
        case "--components" when args.Contains("--json"):
        {
            // Exactly one JSON object on stdout: the Manager parses all of the output. Anything
            // printed on the way (a pack index that can't be fetched, a store that couldn't be
            // set) goes into the object's "notes" instead of ahead of it.
            var stdout = Console.Out;
            var notes = new StringWriter();
            Console.SetOut(notes);
            try
            {
                DefaultZipStore();
                await ComponentsAsync(null, json: true, jsonOut: stdout, notes: notes);
            }
            finally
            {
                Console.SetOut(stdout);
            }
            return 0;
        }
        case "--components":
            DefaultZipStore();
            await ComponentsAsync(null);
            return 0;
        case "--install":
            DefaultZipStore();
            // installing TensorRT on purpose takes back a decline: here, not in InstallComponentAsync,
            // which --auto also runs (to update a builder pack left from before a decline)
            SetTensorRtDeclined(TensorRtChoice.InstallChange(args.Length > 1 ? args[1] : ""));
            return await InstallComponentAsync(args.Length > 1 ? args[1] : "");
        case "--remove":
            DefaultZipStore();
            return RemoveComponent(args.Length > 1 ? args[1] : "");
        case "--decline":
            return Decline(args.Length > 1 ? args[1] : "");
        case "--auto":
            DefaultZipStore();
            return await AutoComponentsAsync();
        case "--storage" when args.Length > 1 && args[1].Equals("--json", StringComparison.OrdinalIgnoreCase):
            return StorageJson();
        case "--storage" when args.Length > 1:
            return StorageSwitch(args[1]);
        case "--recommend":
            return await RecommendAsync();
        default:
            Console.WriteLine("Usage: AnimeJaNaiUpdater.exe [--check|--apply|--components|--install <pack>|--remove <pack>|--decline tensorrt|--auto [--include|--exclude <packs>]|--recommend|--storage --json|--storage inside|shared|<folder>]");
            return 2;
    }
}
catch (Exception ex)
{
    Console.WriteLine($"Updater error: {ex.Message}");
    if (AnimeJaNai.Addons.Management.InstallationActivity.Pending(installDir))
        Console.WriteLine(mode is "--install" or "--remove" or "--auto"
            ? "The change didn't finish and addons are paused until it's undone: close the player, then click Apply changes in AnimeJaNai Manager > Components again (or run AnimeJaNaiUpdater --recover)."
            : "Addon startup is paused. Close AnimeJaNai and run AnimeJaNaiUpdater --recover, or run the installer again.");
    return 1;
}

// ---- modes ---------------------------------------------------------------------------------

async Task CheckAsync()
{
    // Before the network call, so post-update housekeeping happens even offline.
    CleanupLegacy();
    MigrateUserConf();
    SyncInputConf();
    MigrateAnimeJaNaiConf();
    MigrateMpvConfProfile();
    string latest = await GetLatestTagAsync();
    string local = ReadLocalVersion();
    if (IsNewer(latest, local))
    {
        Console.WriteLine($"UPDATE_AVAILABLE {latest}");
    }
    else
    {
        Console.WriteLine($"UP_TO_DATE {local}");
    }
}

// 3.3.x -> 3.4.x leftovers: a full update copies the new package over the install but never
// deletes, so the retired VapourSynth/Python runtime (~5.5 GB, mostly vs-plugins) and the old
// in-folder ConfEditor survive the upgrade. The launcher lua runs --check on every mpv start,
// so this fires right after the post-update relaunch and is a cheap no-op afterwards. The gate
// is structural rather than a version compare: a legacy marker AND a 3.4-era marker must both
// exist, which is never true on a real 3.3.x install (no Manager / inference dir) nor on a
// fresh 3.4 one (no VSPipe).
void CleanupLegacy()
{
    try
    {
        bool legacy = File.Exists(Path.Combine(installDir, "VSPipe.exe"));
        bool current = File.Exists(Path.Combine(installDir, "AnimeJaNaiManager.exe")) ||
                       Directory.Exists(Path.Combine(installDir, "animejanai", "inference"));
        if (!legacy || !current)
        {
            return;
        }

        string[] dirs =
        {
            "vs-plugins", "vs-coreplugins", "vs-scripts", "vsgenstubs4", "Lib",
            "__pycache__", Path.Combine("animejanai", "core"),
        };
        // Only files 3.4.0 no longer ships. The mpv.net runtime (Locale/, *_cor3.dll, the
        // msvcp/vcruntime family, MediaInfo.dll), 7z.dll and yt-dlp.exe stay.
        string[] files =
        {
            "VSPipe.exe", "VSScript.dll", "VSVFW.dll", "AVFS.exe",
            "pfm-192-vapoursynth-win.exe", "portable.vs", "vsmlrt.py", "vsrepo.py",
            "vsgenstubs.py", "vspackages3.json", "MANIFEST.in", "7z.exe",
            "python.exe", "pythonw.exe", "python.cat", "python3.dll",
            "python313.dll", "python313._pth", "python313.zip", "sqlite3.dll",
            "libcrypto-3.dll", "libssl-3.dll", "libffi-8.dll",
            Path.Combine("animejanai", "AnimeJaNaiConfEditor.exe"),
            Path.Combine("animejanai", "av_libglesv2.dll"),
            Path.Combine("animejanai", "libHarfBuzzSharp.dll"),
            Path.Combine("animejanai", "libSkiaSharp.dll"),
        };

        long freed = 0;
        foreach (var rel in dirs)
        {
            string p = Path.Combine(installDir, rel);
            if (!Directory.Exists(p))
            {
                continue;
            }
            try
            {
                freed += new DirectoryInfo(p).EnumerateFiles("*", SearchOption.AllDirectories)
                                             .Sum(f => f.Length);
                Directory.Delete(p, true);
            }
            catch { /* locked file etc. - retried on a later start */ }
        }
        var pyds = Directory.EnumerateFiles(installDir, "*.pyd")
                            .Select(p => Path.GetFileName(p)!);
        foreach (var rel in files.Concat(pyds))
        {
            string p = Path.Combine(installDir, rel);
            if (!File.Exists(p))
            {
                continue;
            }
            try
            {
                long len = new FileInfo(p).Length;
                File.SetAttributes(p, FileAttributes.Normal);
                File.Delete(p);
                freed += len;
            }
            catch { /* retried on a later start */ }
        }
        if (freed > 0)
        {
            string amount = freed >= 1073741824
                ? $"{freed / 1073741824.0:F1} GB"
                : $"{freed / 1048576} MB";
            Console.WriteLine(
                $"LEGACY_CLEANUP freed {amount} of retired VapourSynth/Python files");
        }
    }
    catch { /* cleanup must never break --check */ }
}

// One-time retirement of mpv-user.conf. Since 3.4.0 mpv.conf is the user's own
// file (it includes the managed mpv-animejanai.conf), so the old separate
// mpv-user.conf is deprecated and confusing - it could still hold settings
// carried from 3.3.x. Fold its real settings into mpv.conf under the
// "Your settings below" marker, then delete it. Gated on mpv.conf being the
// new include-style file, so a pre-upgrade 3.3.x mpv.conf is left alone; once
// mpv-user.conf is gone this is a no-op. Fresh installs never ship it.
void MigrateUserConf()
{
    try
    {
        string pc = Path.Combine(installDir, "portable_config");
        string userConf = Path.Combine(pc, "mpv-user.conf");
        string mpvConf = Path.Combine(pc, "mpv.conf");
        if (!File.Exists(userConf) || !File.Exists(mpvConf))
        {
            return;
        }
        string mpv = File.ReadAllText(mpvConf);
        // Only fold into the new-style (include-based) mpv.conf; never touch a
        // legacy managed mpv.conf that an update is about to overwrite anyway.
        if (!mpv.Contains("mpv-animejanai.conf"))
        {
            return;
        }
        string nl = mpv.Contains("\r\n") ? "\r\n" : "\n";
        var keepLines = mpv.Replace("\r\n", "\n").Split('\n').ToList();
        // Drop any lingering include of mpv-user.conf (older 3.4.0 builds shipped one).
        keepLines.RemoveAll(l => l.TrimStart().StartsWith("include") &&
                                 l.Contains("mpv-user"));
        // Real settings = non-blank, non-comment lines the user actually added.
        var settings = File.ReadAllLines(userConf)
            .Where(l => l.Trim().Length > 0 && !l.TrimStart().StartsWith("#"))
            .ToList();
        if (settings.Count > 0)
        {
            keepLines.Add("");
            keepLines.Add("# Migrated from mpv-user.conf (retired in 3.4.0):");
            keepLines.AddRange(settings);
        }
        File.WriteAllText(mpvConf, string.Join(nl, keepLines));
        File.Delete(userConf);
        Console.WriteLine(settings.Count > 0
            ? $"USER_CONF_MIGRATED {settings.Count} setting(s) into mpv.conf"
            : "USER_CONF_RETIRED (no custom settings to migrate)");
    }
    catch { /* migration must never break --check */ }
}

// 3.5.x: the managed mpv-animejanai.conf moved its defaults out of top-level
// options into a named [animejanai] profile. Top-level options in an included
// file are appended to mpv's "default" profile and applied last, which silently
// beat the user's own top-level line in mpv.conf (e.g. volume-max). With the new
// layout mpv.conf must apply the profile itself, so inject `profile = animejanai`
// right after the include and BEFORE the user's own lines, so their overrides
// win. Gated on the new managed file (never fires against the old top-level
// layout), idempotent, and a no-op on fresh installs (they already ship the line).
void MigrateMpvConfProfile()
{
    try
    {
        string pc = Path.Combine(installDir, "portable_config");
        string mpvConf = Path.Combine(pc, "mpv.conf");
        string managed = Path.Combine(pc, "mpv-animejanai.conf");
        if (!File.Exists(mpvConf) || !File.Exists(managed))
        {
            return;
        }
        string mpv = File.ReadAllText(mpvConf);
        // Only the include-based mpv.conf; never a legacy managed mpv.conf.
        if (!mpv.Contains("mpv-animejanai.conf"))
        {
            return;
        }
        // Only once the installed managed file uses the new [animejanai] layout,
        // so we never apply a profile that isn't defined yet.
        if (!File.ReadAllText(managed).Contains("[animejanai]"))
        {
            return;
        }
        string nl = mpv.Contains("\r\n") ? "\r\n" : "\n";
        var lines = mpv.Replace("\r\n", "\n").Split('\n').ToList();
        // Idempotent: leave it alone if a profile=animejanai line already exists.
        if (lines.Any(l => Regex.IsMatch(l, @"^\s*profile\s*=\s*animejanai\s*(#.*)?$")))
        {
            return;
        }
        int inc = lines.FindIndex(l => l.TrimStart().StartsWith("include") &&
                                       l.Contains("mpv-animejanai.conf"));
        if (inc < 0)
        {
            return;  // unexpected layout; leave it alone
        }
        lines.Insert(inc + 1, "profile = animejanai");
        File.WriteAllText(mpvConf, string.Join(nl, lines));
        Console.WriteLine("MPV_CONF_MIGRATED (profile = animejanai applied; your mpv.conf overrides now win)");
    }
    catch { /* migration must never break --check */ }
}

// input.conf is the user's own file, but mpv's input.conf has no include and
// mpv.net builds its menu from input.conf's #menu: annotations - so the managed
// AnimeJaNai keybindings live inside input.conf as a marked block. This refreshes
// that block from input-animejanai.conf (overwritten on update) while preserving
// the user's section below the END marker, and one-time migrates the retired
// input-user.conf into that section. Mirrors the mpv-user.conf retirement.
void SyncInputConf()
{
    try
    {
        string pc = Path.Combine(installDir, "portable_config");
        string inputConf = Path.Combine(pc, "input.conf");
        string managedSrc = Path.Combine(pc, "input-animejanai.conf");
        if (!File.Exists(inputConf) || !File.Exists(managedSrc))
        {
            return;
        }
        string raw = File.ReadAllText(inputConf);
        string nl = raw.Contains("\r\n") ? "\r\n" : "\n";
        var lines = raw.Replace("\r\n", "\n").Split('\n').ToList();
        int begin = lines.FindIndex(l => l.StartsWith("#@ANIMEJANAI-MANAGED-BEGIN"));
        int end = lines.FindIndex(l => l.StartsWith("#@ANIMEJANAI-MANAGED-END"));
        if (begin < 0 || end < 0 || end <= begin)
        {
            return;  // not the managed-block layout (e.g. a pre-3.4 input.conf); leave it
        }

        string currentBlock = string.Join("\n", lines.GetRange(begin + 1, end - begin - 1)).Trim('\n');
        string newBlock = File.ReadAllText(managedSrc).Replace("\r\n", "\n").Trim('\n');
        var userSection = lines.GetRange(end + 1, lines.Count - end - 1);  // after END marker

        // One-time fold of the retired input-user.conf into the user section.
        string userConf = Path.Combine(pc, "input-user.conf");
        bool migrated = false;
        if (File.Exists(userConf))
        {
            var binds = File.ReadAllLines(userConf)
                .Where(l => l.Trim().Length > 0 && !l.TrimStart().StartsWith("#")).ToList();
            const string migrationMarker = "# Migrated from input-user.conf (retired in 3.4.0):";
            int previous = userSection.LastIndexOf(migrationMarker);
            bool alreadyMigrated = previous >= 0 &&
                userSection.Skip(previous + 1).Take(binds.Count).SequenceEqual(binds);
            if (binds.Count > 0 && !alreadyMigrated)
            {
                userSection.Add("");
                userSection.Add(migrationMarker);
                userSection.AddRange(binds);
            }
            migrated = true;
        }

        if (currentBlock == newBlock && !migrated)
        {
            try { File.Delete(Path.Combine(pc, "scripts", "animejanai_userinput.lua")); } catch { }
            return;  // block already current and nothing to migrate
        }

        var rebuilt = new List<string>();
        rebuilt.AddRange(lines.GetRange(0, begin + 1));  // header through the BEGIN marker
        rebuilt.AddRange(newBlock.Split('\n'));
        rebuilt.Add(lines[end]);                         // the END marker line
        rebuilt.AddRange(userSection);
        // Keep the old bindings and loader until the replacement is on disk.
        // Writing beside the destination also avoids truncating it on failure.
        string pending = inputConf + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(pending, string.Join(nl, rebuilt));
            File.Move(pending, inputConf, overwrite: true);
        }
        finally
        {
            try { File.Delete(pending); } catch { }
        }
        if (migrated)
        {
            try { File.Delete(userConf); } catch { }
        }
        try { File.Delete(Path.Combine(pc, "scripts", "animejanai_userinput.lua")); } catch { }
        Console.WriteLine(migrated
            ? File.Exists(userConf)
                ? "INPUT_CONF_SYNCED (bindings migrated; input-user.conf retirement will be retried)"
                : "INPUT_CONF_SYNCED (managed block refreshed; input-user.conf folded in and retired)"
            : "INPUT_CONF_SYNCED (managed keybindings block refreshed)");
    }
    catch (Exception ex)
    {
        Console.WriteLine($"INPUT_CONF_SYNC_FAILED (original bindings retained): {ex.Message}");
    }
}

// The SD model was re-exported at ONNX opset 21 (the op23 build fell back to the
// CPU on the DirectML backend); the op23 .onnx no longer ships. Two post-update
// chores, both on --check (every start), so they fire on the post-update relaunch
// - with the new binary, since the updater ships in overlay_paths - before play:
//  1. animejanai.conf is user-preserved, so a custom profile that named the old
//     model by hand would error "model not found". Idempotent name rewrite.
//  2. The additive update copies the new op21 .onnx in but never deletes the old
//     op23 one (or its TensorRT engines - clean_stale_engines only prunes other
//     GPU/TRT versions, so same-machine op23 engines, tens of MB each, linger).
//     Remove op23's .onnx + derived engine/timing-cache files, gated on op21
//     being present so the last copy of the SD model is never deleted.
void MigrateAnimeJaNaiConf()
{
    const string oldName =
        "2x_AnimeJaNai_SD_V1beta34_Compact_1x3xHxW_dyn-HW_strong_fp16_op23_dynamo";
    const string newName =
        "2x_AnimeJaNai_SD_V1beta34_Compact_1x3xHxW_dyn-HW_strong_fp16_op21_dynamo";

    try
    {
        string conf = Path.Combine(installDir, "animejanai", "animejanai.conf");
        if (File.Exists(conf))
        {
            string text = File.ReadAllText(conf);
            if (text.Contains(oldName))
            {
                File.WriteAllText(conf, text.Replace(oldName, newName));
                Console.WriteLine("ANIMEJANAI_CONF_MIGRATED (SD model op23 -> op21)");
            }
        }
    }
    catch { /* migration must never break --check */ }

    try
    {
        string onnx = Path.Combine(installDir, "animejanai", "onnx");
        if (Directory.Exists(onnx) &&
            File.Exists(Path.Combine(onnx, newName + ".onnx")))
        {
            int removed = 0;
            foreach (var f in Directory.EnumerateFiles(onnx))
            {
                if (!Path.GetFileName(f).StartsWith(oldName + ".", StringComparison.Ordinal))
                {
                    continue;
                }
                try
                {
                    File.SetAttributes(f, FileAttributes.Normal);
                    File.Delete(f);
                    removed++;
                }
                catch { /* locked etc. - retried on a later start */ }
            }
            if (removed > 0)
            {
                Console.WriteLine($"ANIMEJANAI_ORPHAN_REMOVED ({removed} op23 SD file(s))");
            }
        }
    }
    catch { /* cleanup must never break --check */ }
}

async Task<int> ApplyAsync()
{
    // The launching lua quits mpv right after starting us; wait for it to release file locks.
    WaitForProcessExit(Path.GetFileNameWithoutExtension(playerExe), TimeSpan.FromSeconds(30));

    // A partial manifest/version can falsely select an overlay or report that
    // the update already completed. Restore the installed state first.
    if (AnimeJaNai.Addons.Management.InstallationActivity.Pending(installDir))
        await AddonUpdateTransaction.RecoverAsync(installDir);

    var release = await GetLatestReleaseAsync();
    string local = ReadLocalVersion();
    if (!IsNewer(release.Tag, local))
    {
        Console.WriteLine($"Already up to date (v{local}). Relaunching mpv.");
        RelaunchMpv();
        return 0;
    }

    Console.WriteLine($"Updating from v{local} to v{release.Tag}...");
    string work = Path.Combine(Path.GetTempPath(), $"animejanai-update-{release.Tag}");
    Directory.CreateDirectory(work);
    string staging = Path.Combine(work, "staging");

    try
    {
        bool overlay = await IsOverlaySufficientAsync(release, work);
        Console.WriteLine(overlay
            ? "Heavy dependencies unchanged — downloading lightweight overlay update."
            : "Dependencies changed — downloading full package (this is large).");

        string archiveEntry = overlay
            ? await DownloadOverlayAsync(release, work)
            : await DownloadFullAsync(release, work);

        Console.WriteLine("Extracting...");
        Extract(archiveEntry, staging);

        // For the full package the archive root is the versioned folder; the overlay is flat.
        string sourceRoot = overlay ? staging : FindVersionedRoot(staging);

        BackupInputConf(local);
        Console.WriteLine("Applying update (your animejanai.conf, mpv-user.conf and added models are kept)...");
        ApplyOver(sourceRoot, installDir, overlay);

        Console.WriteLine($"Update to v{release.Tag} complete.");
    }
    finally
    {
        TryDelete(() => Directory.Delete(work, true));
    }

    // Migrate the user-preserved mpv.conf now that the new managed file is in
    // place (ApplyOver above copied it), BEFORE the relaunch reads config, so a
    // config-layout migration never waits for the next --check. Idempotent.
    MigrateMpvConfProfile();
    RelaunchMpv();
    return 0;
}

// ---- update decision -----------------------------------------------------------------------

// Overlay is enough when the latest release's heavy deps match the installed manifest's deps.
async Task<bool> IsOverlaySufficientAsync(Release release, string work)
{
    string manifestName = isWinRid ? "manifest.json" : $"manifest-{platformRid}.json";
    var asset = release.Assets.FirstOrDefault(a => a.Name == manifestName)
                ?? release.Assets.FirstOrDefault(a => a.Name == "manifest.json");
    if (asset is null)
    {
        return false; // no manifest published -> play safe with a full update
    }

    string remotePath = Path.Combine(work, "manifest.remote.json");
    await DownloadFileAsync(asset.Url, remotePath, _ => { });

    string? localDeps = ReadDepsRaw(Path.Combine(installDir, "manifest.json"));
    string? remoteDeps = ReadDepsRaw(remotePath);
    return localDeps != null && remoteDeps != null && localDeps == remoteDeps;
}

static string ReadManifestString(string manifestPath, string key, string fallback)
{
    try
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
        if (doc.RootElement.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String)
        {
            var s = v.GetString();
            if (!string.IsNullOrEmpty(s)) return s;
        }
    }
    catch { /* missing/unreadable manifest -> fallback */ }
    return fallback;
}

static string? ReadDepsRaw(string manifestPath)
{
    try
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
        return doc.RootElement.TryGetProperty("deps", out var deps) ? deps.GetRawText() : null;
    }
    catch
    {
        return null;
    }
}

// One heavy-dependency version out of a manifest's deps (e.g. "inference_runtime", "rife").
// "" if the manifest/key is missing - used to decide whether an already-present component pack's
// content is unchanged and the download can be skipped.
static string ReadManifestDep(string manifestPath, string depKey)
{
    try
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
        if (doc.RootElement.TryGetProperty("deps", out var deps) &&
            deps.TryGetProperty(depKey, out var v) && v.ValueKind == JsonValueKind.String)
        {
            return v.GetString() ?? "";
        }
    }
    catch { /* missing/unreadable manifest -> "" */ }
    return "";
}

// ---- downloads -----------------------------------------------------------------------------

async Task<string> DownloadOverlayAsync(Release release, string work)
{
    // The overlay archive is a .7z on both platforms (extracted with the
    // manifest's archive_tool: 7za.exe / 7zz). Pick our platform's asset.
    var asset = release.Assets.FirstOrDefault(a => Regex.IsMatch(a.Name, @"overlay-.*\.7z$") && RidMatch(a.Name))
        ?? throw new InvalidOperationException("No overlay asset found on the latest release.");
    string dest = Path.Combine(work, asset.Name);
    await DownloadWithProgress(asset, dest);
    return dest;
}

async Task<string> DownloadFullAsync(Release release, string work)
{
    if (!isWinRid)
    {
        // Linux full package is a single zstd tarball (…-<rid>.tar.zst).
        var tar = release.Assets.FirstOrDefault(a =>
                Regex.IsMatch(a.Name, $@"{Regex.Escape(platformRid)}\.tar\.zst$"))
            ?? throw new InvalidOperationException("No full-package tarball found on the latest release.");
        string tarDest = Path.Combine(work, tar.Name);
        await DownloadWithProgress(tar, tarDest);
        return tarDest;
    }

    // Windows full package is a multi-volume .7z (full-package-*.7z.001/.002/...).
    var parts = release.Assets
        .Where(a => a.Name.Contains("full-package-") && Regex.IsMatch(a.Name, @"\.7z\.\d+$"))
        .OrderBy(a => a.Name)
        .ToList();
    if (parts.Count == 0)
    {
        throw new InvalidOperationException("No full-package assets found on the latest release.");
    }

    foreach (var part in parts)
    {
        await DownloadWithProgress(part, Path.Combine(work, part.Name));
    }
    // 7z auto-discovers the remaining volumes from the first part.
    return Path.Combine(work, parts[0].Name);
}

async Task DownloadWithProgress(Asset asset, string dest)
{
    double last = -10;
    Console.WriteLine($"Downloading {asset.Name}...");
    await DownloadFileAsync(asset.Url, dest, p =>
    {
        if (p >= last + 5)
        {
            Console.WriteLine($"  {asset.Name}: {p}%");
            last = p;
        }
    });
}

// A pack downloaded by an earlier, failed install that is still the published archive.
static bool DownloadedPackMatches(Pack pack, string archive)
{
    if (string.IsNullOrEmpty(pack.Sha256) || !File.Exists(archive) || new FileInfo(archive).Length != pack.Bytes)
    {
        return false;
    }
    using var stream = File.OpenRead(archive);
    return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream)).Equals(pack.Sha256, StringComparison.OrdinalIgnoreCase);
}

// A downloaded pack against packs.json's sha256 (older indexes have none).
static void VerifyPackSha256(Pack pack, string archive)
{
    if (string.IsNullOrEmpty(pack.Sha256))
    {
        return;
    }
    string actual;
    using (var stream = File.OpenRead(archive))
    {
        actual = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream));
    }
    if (!actual.Equals(pack.Sha256, StringComparison.OrdinalIgnoreCase))
    {
        TryDelete(() => File.Delete(archive));
        throw new InvalidOperationException(
            $"{pack.Asset}: the download doesn't match its SHA-256 (got {actual.ToLowerInvariant()}, expected {pack.Sha256.ToLowerInvariant()}); try again");
    }
}

// ---- extraction / apply --------------------------------------------------------------------

void Extract(string archiveEntry, string outDir)
{
    Directory.CreateDirectory(outDir);
    // The Linux full package is a zstd tarball; the overlay (.7z) and the
    // Windows archives extract with the manifest's archive_tool.
    bool isTar = archiveEntry.EndsWith(".tar.zst", StringComparison.OrdinalIgnoreCase);
    string tool = isTar ? "tar" : Path.Combine(installDir, archiveTool);
    string toolArgs = isTar
        ? $"--zstd -xf \"{archiveEntry}\" -C \"{outDir}\""
        : $"x \"{archiveEntry}\" -o\"{outDir}\" -snl -y";   // -snl: restore symlinks as links
    var psi = new ProcessStartInfo
    {
        FileName = tool,
        Arguments = toolArgs,
        UseShellExecute = false,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        CreateNoWindow = true,
    };
    using var p = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start {tool}");
    string err = p.StandardError.ReadToEnd();
    p.StandardOutput.ReadToEnd();
    p.WaitForExit();
    if (p.ExitCode != 0)
    {
        throw new InvalidOperationException($"7z extraction failed (exit {p.ExitCode}): {err}");
    }
}

string FindVersionedRoot(string staging)
{
    var dir = Directory.GetDirectories(staging)
        .FirstOrDefault(d => Path.GetFileName(d).StartsWith("mpv-upscale-2x_animejanai-v"));
    return dir ?? staging;
}

// Copy the freshly-extracted tree over the install. user_preserve paths from the local manifest are
// never overwritten (relevant only to a full update — the overlay archive doesn't contain them).
void ApplyOver(string sourceRoot, string targetRoot, bool overlay)
{
    var preserve = overlay ? new HashSet<string>() : ReadUserPreserve(Path.Combine(targetRoot, "manifest.json"));
    if (OperatingSystem.IsWindows() && (File.Exists(Path.Combine(sourceRoot, AddonUpdateTransaction.PackageManifest)) ||
        File.Exists(Path.Combine(targetRoot, AddonUpdateTransaction.PackageManifest))))
    {
        preserve.UnionWith(ReadUserPreserve(Path.Combine(sourceRoot, "manifest.json")));
        AddonUpdateTransaction.ApplyAsync(sourceRoot, targetRoot, preserve).GetAwaiter().GetResult();
        return;
    }

    // Self-update: a running exe can't be overwritten, but it can be renamed out of the way first.
    // Derive the name from the running process so this works whether it's AnimeJaNaiUpdater.exe
    // (Windows) or AnimeJaNaiUpdater (Linux).
    string ownExe = Environment.ProcessPath ?? "";
    string ownName = string.IsNullOrEmpty(ownExe) ? "" : Path.GetFileName(ownExe);
    string newUpdater = Path.Combine(sourceRoot, ownName);

    EnsureReplaceable(sourceRoot, targetRoot, preserve, ownName);

    if (!string.IsNullOrEmpty(ownExe) && File.Exists(newUpdater) &&
        Path.GetFullPath(ownExe).Equals(Path.GetFullPath(Path.Combine(targetRoot, ownName)), StringComparison.OrdinalIgnoreCase))
    {
        string old = ownExe + ".old";
        TryDelete(() => File.Delete(old));
        TryDelete(() => File.Move(ownExe, old));
    }

    CopyTree(sourceRoot, targetRoot, sourceRoot, preserve);
}

// Fails before anything is changed when a file the update replaces is in use (another program has it
// open: a second player window, the Manager, mpv.exe), so a failed update leaves the old version intact
// instead of half-updated. The journaled addon path above has its own preflight. Windows sharing
// semantics: on Linux an open file never refuses this, and replacing it is safe anyway.
static void EnsureReplaceable(string sourceRoot, string targetRoot, HashSet<string> preserve, string ownName)
{
    foreach (var file in Directory.EnumerateFiles(sourceRoot, "*", SearchOption.AllDirectories))
    {
        string rel = NormalizeRel(Path.GetRelativePath(sourceRoot, file));
        string dst = Path.Combine(targetRoot, rel);
        if (IsPreserved(rel, preserve) || rel.Equals(ownName, StringComparison.OrdinalIgnoreCase) || !File.Exists(dst))
        {
            continue;
        }
        // CopyTree clears the read-only bit before replacing a file; clear it first here too, or the
        // write probe below would fail on it.
        TryDelete(() =>
        {
            var attrs = File.GetAttributes(dst);
            if (attrs.HasFlag(FileAttributes.ReadOnly)) File.SetAttributes(dst, attrs & ~FileAttributes.ReadOnly);
        });
        try
        {
            using var _ = new FileStream(dst, FileMode.Open, FileAccess.ReadWrite,
                FileShare.ReadWrite | FileShare.Delete);
        }
        catch (IOException e)
        {
            throw new IOException($"{rel} is in use by another program. Close it and try again.", e);
        }
        catch (UnauthorizedAccessException e)
        {
            throw new IOException($"{rel} can't be replaced (access denied). Nothing was changed.", e);
        }
    }
}

void CopyTree(string srcDir, string dstDir, string sourceRoot, HashSet<string> preserve)
{
    Directory.CreateDirectory(dstDir);

    foreach (var file in Directory.GetFiles(srcDir))
    {
        string rel = NormalizeRel(Path.GetRelativePath(sourceRoot, file));
        if (IsPreserved(rel, preserve))
        {
            continue;
        }
        string dst = Path.Combine(dstDir, Path.GetFileName(file));
        TryDelete(() => { if (File.Exists(dst)) File.SetAttributes(dst, FileAttributes.Normal); });
        File.Copy(file, dst, true);
    }

    foreach (var sub in Directory.GetDirectories(srcDir))
    {
        string rel = NormalizeRel(Path.GetRelativePath(sourceRoot, sub));
        if (IsPreserved(rel, preserve))
        {
            continue;
        }
        CopyTree(sub, Path.Combine(dstDir, Path.GetFileName(sub)), sourceRoot, preserve);
    }
}

static bool IsPreserved(string rel, HashSet<string> preserve)
{
    foreach (var p in preserve)
    {
        if (rel == p || rel.StartsWith(p + "/", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
    }
    return false;
}

static string NormalizeRel(string rel) => rel.Replace('\\', '/');

static HashSet<string> ReadUserPreserve(string manifestPath)
{
    var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    try
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
        if (doc.RootElement.TryGetProperty("user_preserve", out var arr))
        {
            foreach (var e in arr.EnumerateArray())
            {
                var v = e.GetString();
                if (!string.IsNullOrEmpty(v)) set.Add(NormalizeRel(v));
            }
        }
    }
    catch { /* if unreadable, preserve nothing extra — overlay path is unaffected */ }
    return set;
}

void BackupInputConf(string oldVersion)
{
    string input = Path.Combine(installDir, "portable_config", "input.conf");
    if (File.Exists(input))
    {
        string bak = Path.Combine(installDir, "portable_config", $"input.conf.bak-{oldVersion}");
        TryDelete(() => File.Delete(bak));
        try { File.Copy(input, bak, true); }
        catch (Exception e) { Console.WriteLine($"  (could not back up input.conf: {e.Message})"); }
    }
}

// ---- helpers -------------------------------------------------------------------------------

string ReadLocalVersion()
{
    string path = Path.Combine(installDir, "version.txt");
    return File.Exists(path) ? File.ReadAllText(path).Trim() : "0.0.0";
}

// Release lookups stay off GitHub's REST API where they can: without a token it allows 60 requests
// an hour per IP address, and the update check on every mpv start plus every Components refresh
// used to spend one each. Once it ran out, the API answered 403, the component lookup printed
// "This release's component packs are unavailable (...)" and Components failed. Release files
// download from github.com/<repo>/releases/download/<tag>/<name>, which that limit doesn't cover.
string ReleaseDownloadUrl(string tag, string name) => $"https://github.com/{Repo}/releases/download/{Uri.EscapeDataString(tag)}/{Uri.EscapeDataString(name)}";

// The newest release's tag, from github.com's /releases/latest redirect to .../releases/tag/<tag>.
async Task<string> GetLatestTagAsync()
{
    using var client = NewClient(redirects: false);
    var url = new Uri($"https://github.com/{Repo}/releases/latest");
    for (int hop = 0; hop < 5; hop++)
    {
        using var response = await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, url));
        if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is Uri next)
        {
            url = next.IsAbsoluteUri ? next : new Uri(url, next);
            const string marker = "/releases/tag/";
            int at = url.AbsolutePath.IndexOf(marker, StringComparison.Ordinal);
            if (at >= 0)
            {
                return Uri.UnescapeDataString(url.AbsolutePath[(at + marker.Length)..].TrimEnd('/'));
            }
            continue;
        }
        response.EnsureSuccessStatusCode();
        break;
    }
    throw new InvalidOperationException("GitHub didn't say which release is the latest.");
}

// The newest release and its files, for an update: the REST API's file list, else (rate limited,
// or no API access) the files an update uses, found by name.
async Task<Release> GetLatestReleaseAsync()
{
    string tag = await GetLatestTagAsync();
    try
    {
        return await GetReleaseAsync($"https://api.github.com/repos/{Repo}/releases/tags/{Uri.EscapeDataString(tag)}");
    }
    catch (HttpRequestException)
    {
        return await ProbeReleaseAsync(tag);
    }
}

// A release's update files by the names deploy.yml publishes them under: the manifests, the
// overlays, the Linux tarball and the Windows full-package volumes (.001, .002, ... until one is
// missing). Each is checked with a HEAD request to its download URL.
async Task<Release> ProbeReleaseAsync(string tag)
{
    const string pkg = "mpv-upscale-2x_animejanai";
    using var client = NewClient();
    var assets = new List<Asset>();
    async Task<bool> Add(string name)
    {
        using var response = await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, ReleaseDownloadUrl(tag, name)));
        if (response.IsSuccessStatusCode)
        {
            assets.Add(new Asset(name, ReleaseDownloadUrl(tag, name)));
        }
        return response.IsSuccessStatusCode;
    }
    foreach (var name in new[] { "manifest.json", $"manifest-{platformRid}.json", $"{pkg}-overlay-{tag}.7z",
                                 $"{pkg}-overlay-{tag}-{platformRid}.7z", $"{pkg}-v{tag}-{platformRid}.tar.zst" })
    {
        await Add(name);
    }
    if (isWinRid)
    {
        for (int part = 1; part < 100 && await Add($"{pkg}-full-package-{tag}.7z.{part:D3}"); part++)
        {
        }
    }
    return new Release(tag, assets);
}

// A test/core-only package may reuse an explicitly pinned component release
// when its inference/runtime/model dependencies are unchanged. Normal packages
// omit this field and resolve components against their own installed version.
string ReadComponentVersion() => ReadManifestString(
    localManifest, "component_package_version", ReadLocalVersion()).Trim();

string InstalledComponentTag()
{
    string tag = ReadComponentVersion();
    if (string.IsNullOrWhiteSpace(tag) || tag == "0.0.0")
    {
        throw new InvalidOperationException(
            "Cannot select component packs: the installed component version is missing or empty.");
    }
    return tag;
}

// A release file's text, or null when the release doesn't have it (404).
static async Task<string?> GetReleaseFileAsync(HttpClient client, string url)
{
    using var response = await client.GetAsync(url);
    if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
    {
        return null;
    }
    response.EnsureSuccessStatusCode();
    return await response.Content.ReadAsStringAsync();
}

async Task<Release> GetReleaseAsync(string url)
{
    using var client = NewClient();
    string json = await client.GetStringAsync(url);
    using var doc = JsonDocument.Parse(json);
    var root = doc.RootElement;
    string tag = root.GetProperty("tag_name").GetString() ?? "";
    var assets = new List<Asset>();
    if (root.TryGetProperty("assets", out var arr))
    {
        foreach (var a in arr.EnumerateArray())
        {
            assets.Add(new Asset(
                a.GetProperty("name").GetString() ?? "",
                a.GetProperty("browser_download_url").GetString() ?? ""));
        }
    }
    return new Release(tag, assets);
}

void RelaunchMpv()
{
    // Launch through the platform launcher: mpvnet.exe on Windows (shell-exec
    // so file associations/working dir resolve), the mpv-animejanai shell
    // launcher on Linux (sets --config-dir + the bundled library path).
    string launcher = Path.Combine(installDir, playerLauncher);
    if (!File.Exists(launcher))
    {
        return;
    }
    try
    {
        if (OperatingSystem.IsWindows())
        {
            Process.Start(new ProcessStartInfo { FileName = launcher, UseShellExecute = true });
        }
        else
        {
            // ensure the launcher is executable (overlay extraction may have
            // dropped the bit), then start it directly with an absolute path.
            try
            {
                File.SetUnixFileMode(launcher, File.GetUnixFileMode(launcher)
                    | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
            }
            catch { /* best effort */ }
            Process.Start(new ProcessStartInfo
            {
                FileName = launcher,
                UseShellExecute = false,
                WorkingDirectory = installDir,
            });
        }
    }
    catch (Exception e) { Console.WriteLine($"Could not relaunch mpv: {e.Message}"); }
}

static void WaitForProcessExit(string name, TimeSpan timeout)
{
    var sw = Stopwatch.StartNew();
    while (sw.Elapsed < timeout && Process.GetProcessesByName(name).Length > 0)
    {
        Thread.Sleep(500);
    }
}

static void TryDelete(Action action)
{
    try { action(); } catch { /* best effort */ }
}

// Numeric-dotted semver compare; "3.2.10" > "3.2.9". Falls back to ordinal on non-numeric parts.
static bool IsNewer(string remote, string local)
{
    int[] R = Parse(remote), L = Parse(local);
    for (int i = 0; i < Math.Max(R.Length, L.Length); i++)
    {
        int r = i < R.Length ? R[i] : 0;
        int l = i < L.Length ? L[i] : 0;
        if (r != l) return r > l;
    }
    return false;

    static int[] Parse(string v)
    {
        var parts = v.TrimStart('v', 'V').Split('.');
        var nums = new int[parts.Length];
        for (int i = 0; i < parts.Length; i++)
        {
            nums[i] = int.TryParse(new string(parts[i].TakeWhile(char.IsDigit).ToArray()), out var n) ? n : 0;
        }
        return nums;
    }
}

// ---- component manager ----------------------------------------------------------------------

Task<PackIndex> GetPackIndexAsync() => storeMode ? GetStorePackIndexAsync() : GetReleasePackIndexAsync();

// This release's component packs (packs.json).
async Task<PackIndex> GetReleasePackIndexAsync()
{
    string? local = Environment.GetEnvironmentVariable("ANIMEJANAI_PACKS_DIR");
    string json;
    Func<string, string?> urlOf;
    if (!string.IsNullOrEmpty(local))
    {
        // the platform's index, as a release names it (packs-linux-x64.json on Linux)
        string localIndex = Path.Combine(local, isWinRid ? "packs.json" : $"packs-{platformRid}.json");
        json = File.ReadAllText(File.Exists(localIndex) ? localIndex : Path.Combine(local, "packs.json"));
        var assets = Directory.GetFiles(local, "component-*.7z")
            .Select(f => new Asset(Path.GetFileName(f), f)).ToList();
        urlOf = name => assets.FirstOrDefault(a => a.Name == name)?.Url;
    }
    else
    {
        // Packs must match this installation, including prereleases and older
        // versions. The latest release is only for updating the application.
        // From the release's download URLs, not the REST API (see ReleaseDownloadUrl).
        string tag = InstalledComponentTag();
        // packs index is RID-suffixed on Linux (packs-linux-x64.json) so it can
        // coexist with the Windows packs.json on a shared release; its "asset"
        // fields already carry the matching component-*-<rid>.7z names.
        string packsName = isWinRid ? "packs.json" : $"packs-{platformRid}.json";
        using var client = NewClient();
        json = await GetReleaseFileAsync(client, ReleaseDownloadUrl(tag, packsName))
            ?? (packsName != "packs.json" ? await GetReleaseFileAsync(client, ReleaseDownloadUrl(tag, "packs.json")) : null)
            ?? throw new InvalidOperationException(
                $"Release {tag} publishes no component packs (packs.json missing).");
        urlOf = name => name.Length > 0 ? ReleaseDownloadUrl(tag, name) : null;
    }

    var packs = new List<Pack>();
    using var doc = JsonDocument.Parse(json);
    foreach (var e in doc.RootElement.GetProperty("packs").EnumerateArray())
    {
        var files = e.GetProperty("files").EnumerateArray()
            .Select(f => f.GetString() ?? "").Where(f => f.Length > 0).ToList();
        string asset = e.GetProperty("asset").GetString() ?? "";
        packs.Add(new Pack(
            e.GetProperty("name").GetString() ?? "",
            asset,
            urlOf(asset),
            e.GetProperty("bytes").GetInt64(),
            files,
            e.TryGetProperty("dep", out var d) ? d.GetString() : null,
            e.TryGetProperty("installed_bytes", out var ib) ? ib.GetInt64() : 0,
            Sha256: e.TryGetProperty("sha256", out var sha) ? sha.GetString() : null,
            FileSha256: e.TryGetProperty("file_sha256", out var fs)
                ? fs.EnumerateObject().ToDictionary(f => f.Name, f => f.Value.GetString() ?? "", StringComparer.OrdinalIgnoreCase)
                : null));
    }
    return new PackIndex(
        doc.RootElement.TryGetProperty("package_version", out var v)
            ? v.GetString() ?? "" : "", packs);
}

// Does the pack's content on disk actually match the published pack? components.json records only
// what the updater BELIEVES it installed, and that record can be wrong - e.g. a component whose
// download was skipped or failed while the record was still written, leaving the previous release's
// files in place. That state is self-perpetuating: the record then says "current" forever and the
// real files are never refreshed (this is how a TensorRT 11.0 runtime survived an upgrade to a
// package built for 11.1). Comparing the total extracted size against the index catches it - a
// different upstream build is a different size - and costs only a directory stat.
// Older indexes carry no installed_bytes; there is nothing to verify against, so trust the record.
bool PackContentMatches(Pack pack)
{
    if (pack.InstalledBytes <= 0)
    {
        return true;
    }
    long actual = 0;
    foreach (var f in pack.Files)
    {
        var fi = new FileInfo(Path.Combine(installDir, f));
        if (!fi.Exists)
        {
            return false;
        }
        actual += fi.Length;
    }
    if (actual != pack.InstalledBytes)
    {
        Console.WriteLine($"{pack.Name}: on-disk content does not match the published pack " +
                          $"({actual:N0} vs {pack.InstalledBytes:N0} bytes); reinstalling.");
        return false;
    }
    return true;
}

// Every file of the pack is on disk with the published file's SHA-256 (packs.json file_sha256, from
// 3.12.3 on; an older index has none, so nothing is inferred). Sizes are compared first, so the hashing
// only runs for a copy that looks complete.
bool PackOnDisk(Pack pack)
{
    if (pack.Files.Count == 0 || pack.InstalledBytes <= 0 || pack.FileSha256 is null ||
        pack.Files.Any(f => !pack.FileSha256.ContainsKey(f)))
    {
        return false;
    }
    long total = 0;
    foreach (var f in pack.Files)
    {
        var fi = new FileInfo(Path.Combine(installDir, f));
        if (!fi.Exists)
        {
            return false;
        }
        total += fi.Length;
    }
    if (total != pack.InstalledBytes)
    {
        return false;
    }
    foreach (var f in pack.Files)
    {
        using var stream = File.OpenRead(Path.Combine(installDir, f));
        if (!Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream)).Equals(pack.FileSha256[f], StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
    }
    return true;
}

// Installed state: components.json, else inferred from what's on disk so
// full installs that predate the manager work out of the box. In store mode
// the trt-* packs are the store's for this install.
Dictionary<string, string> ReadInstalledComponents(PackIndex index)
{
    var installed = ReadPrivateComponents(index);
    if (storeMode)
    {
        foreach (var name in installed.Keys.Where(StorePackName).ToList())
        {
            installed.Remove(name);
        }
        foreach (var (name, pack) in ReadStorePacks())
        {
            installed[name] = pack.Version;
        }
    }
    return installed;
}

// What the install folder holds (components.json, else what's on disk), whatever the store has.
Dictionary<string, string> ReadPrivateComponents(PackIndex index)
{
    var installed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    // a file without "installed" (a decline only) records nothing: inferred, as without one
    if (ComponentsFile.ReadInstalled(ComponentsFile.TryRead(ComponentsFile.PathIn(componentsRoot))) is { } recorded)
    {
        try
        {
            installed = recorded;
            // A pack put in place by hand (component-rife.7z extracted into the folder) isn't in the
            // record; it counts when the files hash to the published pack's, so Manager shows it
            // installed and --install doesn't download it again. It goes into the record then, so the
            // files are hashed once, not on every Manager refresh.
            bool found = false;
            foreach (var pack in index.Packs.Where(p => !p.Store && !installed.ContainsKey(p.Name)))
            {
                if (PackOnDisk(pack))
                {
                    installed[pack.Name] = pack.Dep is null ? index.PackageVersion : ReadManifestDep(localManifest, pack.Dep);
                    found = true;
                }
            }
            if (found)
            {
                try { WriteInstalledComponents(installed); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
            return installed;
        }
        catch { /* fall through to inference */ }
    }
    foreach (var pack in index.Packs.Where(p => !p.Store).Concat(index.Replaced ?? []))
    {
        // a pack counts as installed when all its files exist
        if (pack.Files.Count > 0 &&
            pack.Files.All(f => File.Exists(Path.Combine(installDir, f))))
        {
            installed[pack.Name] = "(pre-manager install)";
        }
    }
    return installed;
}

// In store mode only this release's packs are recorded (the store keeps its own); the file also marks
// that the hardware setup ran, and keeps what the user declined.
void WriteInstalledComponents(Dictionary<string, string> installed)
{
    if (storeMode)
    {
        installed = installed.Where(kv => !StorePackName(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value);
    }
    File.WriteAllText(ComponentsFile.PathIn(componentsRoot), ComponentsFile.Write(installed, ReadDeclined()));
}

// The components the user turned down (only "tensorrt" so far), with this run's change.
HashSet<string> ReadDeclined() =>
    ComponentsFile.WithTensorRt(ComponentsFile.ReadDeclined(ComponentsFile.TryRead(ComponentsFile.PathIn(componentsRoot))),
                                tensorRtDeclineChange);

// Declines TensorRT (true), or takes that back (false), from now on; null changes nothing. Written at
// once, before any download, so it holds if one fails. The file's "installed" is kept as it is: a
// tree without one (no setup yet, or an install from before components.json) gets the mark alone, so
// its packs are still inferred from disk and its first --auto runs as before.
void SetTensorRtDeclined(bool? change)
{
    if (change is null)
    {
        return;
    }
    tensorRtDeclineChange = change;
    var path = ComponentsFile.PathIn(componentsRoot);
    if (ComponentsFile.WithTensorRtChange(ComponentsFile.TryRead(path), change) is string text)
    {
        File.WriteAllText(path, text);
    }
}

bool TensorRtDeclined(Dictionary<string, string> installed) => TensorRtChoice.Declined(ReadDeclined(), installed);

// --decline tensorrt: only the mark (the setup installer runs it when its TensorRT box is unticked).
int Decline(string name)
{
    if (!name.Equals(TensorRtChoice.Alias, StringComparison.OrdinalIgnoreCase))
    {
        Console.WriteLine("--decline takes: tensorrt");
        return 2;
    }
    SetTensorRtDeclined(true);
    Console.WriteLine("TensorRT declined: it isn't installed automatically. Install it later from AnimeJaNai Manager > Components.");
    return 0;
}

// --auto's --include / --exclude with the "tensorrt" alias expanded and the declined mark applied
// (TensorRtChoice.AutoChoices); says when the mark, or the default off on a GPU that runs the built-in
// CUDA kernels (native), leaves TensorRT out.
(HashSet<string> Include, HashSet<string> Exclude) AutoChoices(PackIndex index, List<string> rec,
                                                              Dictionary<string, string> installed, bool hasNvidia, bool native)
{
    var choices = TensorRtChoice.AutoChoices(autoInclude, autoExclude, index.Packs.Select(p => p.Name), rec, installed, ReadDeclined(), native);
    if (hasNvidia && !choices.Include.Contains("trt-runtime"))
    {
        if (TensorRtDeclined(installed))
        {
            Console.WriteLine("TensorRT: not selected, so it isn't installed.");
        }
        else if (TensorRtChoice.Off(ReadDeclined(), installed, native))
        {
            Console.WriteLine("TensorRT: optional on this GPU and off by default (only needed for custom models the built-in " +
                              "CUDA kernels can't run), so it isn't installed. Install it from AnimeJaNai Manager > Components.");
        }
    }
    return choices;
}

string? PackVersionMismatch(PackIndex index)
{
    string localVersion = ReadComponentVersion();
    return localVersion != "" && index.PackageVersion != "" && localVersion != index.PackageVersion
        ? $"This installation selects component release v{localVersion} but the published packs are for v{index.PackageVersion}."
        : null;
}

// NVIDIA detection via NVML (ships with the driver); its absence means a
// non-NVIDIA GPU, which is exactly the DirectML recommendation.
//
// Every NVIDIA GPU NVML sees, in its order, with its compute capability and device UUID (NVML's
// without its "GPU-" prefix, lowercased: the CUDA/Vulkan device UUID mpv's --vulkan-device takes).
// Empty without an NVIDIA driver. NVML enumerates in PCI order while CUDA picks the fastest GPU
// first, and aji builds engines on the GPU mpv renders on, so the recommendations cover every GPU
// TensorRT can use (GpuSupport.Summary), not just NVML's device 0.
static List<NvidiaGpu> ListNvidiaGpus()
{
    var gpus = new List<NvidiaGpu>();
    try
    {
        if (Nvml.nvmlInit_v2() != 0)
        {
            return gpus;
        }
        try
        {
            if (Nvml.nvmlDeviceGetCount_v2(out uint count) != 0)
            {
                return gpus;
            }
            for (uint i = 0; i < count; i++)
            {
                if (Nvml.nvmlDeviceGetHandleByIndex_v2(i, out var dev) != 0)
                {
                    continue;
                }
                bool known = Nvml.nvmlDeviceGetCudaComputeCapability(dev, out int major, out int minor) == 0;
                var name = new byte[96];
                Nvml.nvmlDeviceGetName(dev, name, (uint)name.Length);
                var uuid = new byte[96];
                var u = Nvml.nvmlDeviceGetUUID(dev, uuid, (uint)uuid.Length) == 0
                    ? System.Text.Encoding.ASCII.GetString(uuid).TrimEnd('\0') : "";
                if (u.StartsWith("GPU-", StringComparison.OrdinalIgnoreCase))
                {
                    u = u[4..];
                }
                gpus.Add(new NvidiaGpu(System.Text.Encoding.ASCII.GetString(name).TrimEnd('\0'),
                    known ? major : 0, known ? minor : 0, u.ToLowerInvariant(), known));
            }
        }
        finally { Nvml.nvmlShutdown(); }
    }
    catch
    {
    }
    return gpus;
}

// Hardware-matched packs only. RIFE is a user choice, not a recommendation:
// it is preselected on installs that have never managed components (fresh or
// legacy-full), and once the user has made any component decision their
// choice stands - no nagging after a deliberate removal.
List<string> RecommendedPacks(PackIndex index, List<NvidiaGpu> gpus) =>
    GpuSupport.RecommendedPacks(index.Packs.Select(p => p.Name), gpus);

// no components.json recording packs (a decline alone doesn't count)
bool ComponentsNeverManaged() => !ComponentsFile.SetupRan(componentsRoot);

// A declined TensorRT's packs aren't preselected (the whole group), until its runtime is installed;
// nor, on a GPU that runs the built-in CUDA kernels (native: RTX 30 and newer), where TensorRT is off by
// default, until it's installed.
bool PreselectPack(Pack pack, Dictionary<string, string> installed, List<string> rec, bool native) =>
    installed.ContainsKey(pack.Name) ||
    (rec.Contains(pack.Name) && !TensorRtChoice.PackOff(pack.Name, ReadDeclined(), installed, native)) ||
    (pack.Name == "rife" && ComponentsNeverManaged());

// A hardware-matched TensorRT pack that is off by default here: TensorRT isn't installed and a GPU runs
// the built-in CUDA kernels. Not recommended (so the Manager doesn't tag it or offer it at setup), but
// optional.
static bool OptionalPack(string name, Dictionary<string, string> installed, List<string> rec, bool native) =>
    native && rec.Contains(name) && TensorRtChoice.Group(name) && !installed.ContainsKey("trt-runtime");

async Task ComponentsAsync(PackIndex? prefetched, bool json = false, TextWriter? jsonOut = null, StringWriter? notes = null)
{
    var index = prefetched ?? await GetPackIndexAsync();
    var installed = ReadInstalledComponents(index);
    var gpus = ListNvidiaGpus();
    var (hasNvidia, sm, gpu) = GpuSupport.Summary(gpus);
    var tooOld = GpuSupport.TooOld(gpus);
    var rec = RecommendedPacks(index, gpus);
    var declined = ReadDeclined();
    bool native = GpuSupport.NativeGpu(gpus);
    if (json)
    {
        // consumed by the AnimeJaNai Manager GUI; keep keys stable. gpu.nvidia, gpu.sm and gpus
        // cover only the NVIDIA GPUs TensorRT can use: a GPU too old for it (GpuSupport) is in
        // unsupported_gpus instead, so a Manager from before that key treats a PC with only such
        // GPUs as one without an NVIDIA GPU (DirectML). declined: the components the user turned
        // down ("tensorrt"); per pack, a TensorRT pack the mark leaves out (the whole group). Per pack,
        // optional: matched to these GPUs but off by default (TensorRT on RTX 30 and newer, until it's
        // installed), so not recommended.
        (jsonOut ?? Console.Out).WriteLine(JsonSerializer.Serialize(new
        {
            package_version = index.PackageVersion,
            version_mismatch = PackVersionMismatch(index),
            gpu = new { nvidia = hasNvidia, sm, name = gpu },
            // each NVIDIA GPU TensorRT can use, for the Manager's TensorRT GPU choice; the uuid is
            // the CUDA/Vulkan device UUID (NVML's without its "GPU-" prefix), which mpv's
            // --vulkan-device takes and CUDA decoding follows
            gpus = GpuSupport.Capable(gpus).Where(g => g.Uuid.Length > 0).Select(g => new { name = g.Name, uuid = g.Uuid }),
            // NVIDIA GPUs too old for TensorRT (compute capability below 7.5), which run on DirectML
            unsupported_gpus = tooOld.Select(g => new { name = g.Name, uuid = g.Uuid, compute = g.Compute }),
            declined = declined.Order(StringComparer.OrdinalIgnoreCase).ToArray(),
            packs = index.Packs.Select(p => new
            {
                name = p.Name,
                bytes = p.Bytes,
                installed = installed.ContainsKey(p.Name),
                recommended = rec.Contains(p.Name) && !OptionalPack(p.Name, installed, rec, native),
                optional = OptionalPack(p.Name, installed, rec, native),
                preselect = PreselectPack(p, installed, rec, native),
                declined = TensorRtChoice.PackDeclined(p.Name, declined, installed),
            }),
            // what the updater said while gathering this (e.g. "This release's component packs are
            // unavailable (...)"), one line each; empty when all went well
            notes = (notes?.ToString() ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
        }));
        return;
    }
    if (PackVersionMismatch(index) is string warn)
    {
        Console.WriteLine(warn);
        Console.WriteLine();
    }
    Console.WriteLine(hasNvidia
        ? $"GPU: {gpu} ({sm}) - CUDA, " + (native
            ? "TensorRT optional and off by default (only needed for custom models the built-in CUDA kernels can't run)"
            : "needs TensorRT on this GPU")
        : tooOld.Count > 0
            ? $"GPU: {GpuSupport.Describe(tooOld)} - " + (OperatingSystem.IsWindows()
                ? "too old for TensorRT; the DirectML engine (in the core install) runs on it"
                : "too old for TensorRT, which needs a GeForce RTX 20 / GTX 16 series or newer GPU; upscaling on Linux needs TensorRT")
            : "GPU: no NVIDIA device detected - DirectML (in the core install) covers AMD/Intel");
    if (hasNvidia && tooOld.Count > 0)
    {
        Console.WriteLine($"     {GpuSupport.Describe(tooOld)}: too old for TensorRT (compute capability 7.5+ needed), ignored");
    }
    if (hasNvidia && TensorRtChoice.Declined(declined, installed))
    {
        Console.WriteLine("TensorRT: not selected - install it in AnimeJaNai Manager > Components");
    }
    Console.WriteLine($"Packs for this GPU: {string.Join(", ", rec)}");
    Console.WriteLine();
    foreach (var pack in index.Packs)
    {
        // TensorRT is optional on a GPU that runs the built-in CUDA kernels (RTX 30 and newer)
        string state = installed.ContainsKey(pack.Name) ? "installed" :
                       rec.Contains(pack.Name) && TensorRtChoice.PackDeclined(pack.Name, declined, installed)
                           ? (native ? "optional, not selected" : "recommended, not selected") :
                       OptionalPack(pack.Name, installed, rec, native) ? "optional" :
                       rec.Contains(pack.Name) ? "RECOMMENDED" :
                       PreselectPack(pack, installed, rec, native) ? "default on new installs" :
                       "available";
        Console.WriteLine($"  {pack.Name,-14} {pack.Bytes / 1048576,6} MB  {state}");
    }
}

// Before 3.12.3 a failed component change left its extracted pack in %TEMP% (animejanai-packs-<id> or
// animejanai-remove-<id>; about 0.9 GB for RIFE), once per retry. Each component change deletes those older
// than an hour, which no running change still uses, and downloads kept for a retry (animejanai-packs) older
// than a week.
static void CleanStalePackTemp()
{
    string temp = Path.GetTempPath();
    var now = DateTime.UtcNow;
    try
    {
        foreach (var dir in Directory.EnumerateDirectories(temp, "animejanai-*"))
        {
            if (Regex.IsMatch(Path.GetFileName(dir), "^animejanai-(packs|remove)-[0-9a-f]{32}$") &&
                now - Directory.GetCreationTimeUtc(dir) > TimeSpan.FromHours(1))
            {
                TryDelete(() => Directory.Delete(dir, true));
            }
        }
        string kept = Path.Combine(temp, "animejanai-packs");
        if (Directory.Exists(kept))
        {
            foreach (var file in Directory.EnumerateFiles(kept))
            {
                if (now - File.GetLastWriteTimeUtc(file) > TimeSpan.FromDays(7))
                {
                    TryDelete(() => File.Delete(file));
                }
            }
        }
    }
    catch (IOException) { }
    catch (UnauthorizedAccessException) { }
}

async Task<int> InstallComponentAsync(string name)
{
    if (string.IsNullOrEmpty(name))
    {
        Console.WriteLine("--install needs a pack name (see --components)");
        return 2;
    }
    CleanStalePackTemp();
    var index = await GetPackIndexAsync();
    var pack = index.Packs.FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
    if (pack is null)
    {
        Console.WriteLine($"Unknown pack '{name}'. Available: {string.Join(", ", index.Packs.Select(p => p.Name))}");
        return 2;
    }
    if (pack.Name.StartsWith("trt-", StringComparison.Ordinal) && ListNvidiaGpus() is { Count: > 0 } nv &&
        GpuSupport.Capable(nv).Count == 0)
    {
        // installed as asked (it may be for another PC), but it won't run here
        Console.WriteLine($"Note: {GpuSupport.TooOldMessage(GpuSupport.TooOld(nv))}, so {pack.Name} won't be used on this PC.");
    }
    if (pack.Store)
    {
        var want = StoreWanted(index);
        want.Add(pack.Name);
        int rc = StoreEnsure(index, want).Item1;
        if (rc == 0)
        {
            Console.WriteLine($"{pack.Name} installed.");
        }
        return rc;
    }
    if (pack.Url is null)
    {
        Console.WriteLine($"Pack '{name}' has no downloadable asset on the selected release.");
        return 1;
    }
    if (PackVersionMismatch(index) is string warn)
    {
        // a pack from a different release can mismatch the installed aji/TensorRT builds
        Console.WriteLine(warn);
        Console.WriteLine("Update first (AnimeJaNaiUpdater.exe --apply), then install components.");
        return 1;
    }

    // Skip the (large) download when the identical content is already on disk: every file the pack
    // ships is present AND the upstream version that governs it is unchanged. That version is the
    // manifest dep the build tagged the pack with (inference_runtime for TensorRT, rife for RIFE).
    // We treat it as unchanged when the just-installed core's manifest (target) matches either the
    // snapshot the setup installer leaves of the pre-upgrade manifest (manifest.prev.json - the
    // bootstrap for the first upgrade off an install that recorded only the package version) or the
    // dep version components.json recorded on a prior managed install. A future TensorRT/RIFE bump
    // changes the dep, so this correctly re-downloads then; a different GPU's builder-resource pack
    // has files that aren't present, so it isn't skipped either.
    string target = pack.Dep is null ? "" : ReadManifestDep(localManifest, pack.Dep);
    bool filesPresent = pack.Files.Count > 0 &&
        pack.Files.All(f => File.Exists(Path.Combine(installDir, f)));
    if (filesPresent && target != "" && PackContentMatches(pack))
    {
        string prev = pack.Dep is null ? "" :
            ReadManifestDep(Path.Combine(installDir, "manifest.prev.json"), pack.Dep);
        var current = ReadInstalledComponents(index);
        current.TryGetValue(pack.Name, out var recorded);
        if (prev == target || recorded == target)
        {
            current[pack.Name] = target;
            WriteInstalledComponents(current);
            Console.WriteLine($"{pack.Name} already up to date ({target}); skipping download.");
            return 0;
        }
    }

    bool addonUpdate = OperatingSystem.IsWindows() && File.Exists(Path.Combine(installDir, AddonUpdateTransaction.PackageManifest));
    if (addonUpdate)
    {
        // before the download, not after it: the transaction would refuse the same change
        AddonUpdateTransaction.RequireFilesNotInUse(installDir, pack.Files);
    }
    // The download stays here until the install succeeds, so a retry after a failed install (a file
    // in use, no disk space) reuses it instead of fetching the pack again.
    string work = Path.Combine(Path.GetTempPath(), "animejanai-packs");
    Directory.CreateDirectory(work);
    string archive = Path.Combine(work, pack.Asset);
    bool reused = DownloadedPackMatches(pack, archive);
    if (reused)
    {
        Console.WriteLine($"Using the {pack.Asset} downloaded earlier.");
    }
    else if (pack.Url.Contains("://"))
    {
        await DownloadWithProgress(new Asset(pack.Asset, pack.Url), archive);
    }
    else
    {
        File.Copy(pack.Url, archive, true); // ANIMEJANAI_PACKS_DIR dev path
    }
    if (!reused)
    {
        VerifyPackSha256(pack, archive);
    }
    Console.WriteLine($"Installing {pack.Name}...");
    if (addonUpdate)
    {
        string staging = Path.Combine(Path.GetTempPath(), "animejanai-packs-" + Guid.NewGuid().ToString("N"));
        try
        {
            Extract(archive, staging);
            var state = ReadInstalledComponents(index);
            state[pack.Name] = target != "" ? target : index.PackageVersion;
            File.WriteAllText(ComponentsFile.PathIn(staging), ComponentsFile.Write(state, ReadDeclined()));
            await AddonUpdateTransaction.ApplyAsync(staging, installDir, new HashSet<string>(), component: true);
        }
        finally
        {
            TryDelete(() => Directory.Delete(staging, true));
        }
        TryDelete(() => File.Delete(archive));
        Console.WriteLine($"{pack.Name} installed. Addon work was stopped for the component update; start it again when ready.");
        return 0;
    }
    Extract(archive, installDir);
    TryDelete(() => File.Delete(archive));

    var installed = ReadInstalledComponents(index);
    // Record the dep version (not the package version) so a later reinstall can tell whether this
    // pack's content actually changed; fall back to the package version for an untagged pack.
    installed[pack.Name] = target != "" ? target : index.PackageVersion;
    WriteInstalledComponents(installed);
    Console.WriteLine($"{pack.Name} installed.");
    return 0;
}

int RemoveComponent(string name)
{
    CleanStalePackTemp();
    var index = GetPackIndexAsync().GetAwaiter().GetResult();
    var pack = index.Packs.FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
    if (pack is null)
    {
        Console.WriteLine($"Unknown pack '{name}'. Available: {string.Join(", ", index.Packs.Select(p => p.Name))}");
        return 2;
    }
    // removing TensorRT's runtime turns TensorRT down: the next --auto (an update) doesn't bring it
    // back. Recorded with the removal (not when it fails).
    var removeChange = TensorRtChoice.RemoveChange(pack.Name);
    if (pack.Store)
    {
        var want = StoreWanted(index);
        want.Remove(pack.Name);
        int rc = want.Count == 0 ? StoreUnref() : StoreEnsure(index, want).Item1;
        if (rc == 0)
        {
            tensorRtDeclineChange = removeChange ?? tensorRtDeclineChange;
            WriteInstalledComponents(ReadInstalledComponents(index));
            Console.WriteLine($"{pack.Name} removed. Engine caches and models you added are untouched.");
        }
        return rc;
    }
    if (OperatingSystem.IsWindows() && File.Exists(Path.Combine(installDir, AddonUpdateTransaction.PackageManifest)))
    {
        string staging = Path.Combine(Path.GetTempPath(), "animejanai-remove-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(staging);
            var state = ReadInstalledComponents(index); state.Remove(pack.Name);
            tensorRtDeclineChange = removeChange ?? tensorRtDeclineChange;
            File.WriteAllText(ComponentsFile.PathIn(staging), ComponentsFile.Write(state, ReadDeclined()));
            AddonUpdateTransaction.ApplyAsync(staging, installDir, new HashSet<string>(), component: true,
                removals: pack.Files.Select(f => f.Replace('\\', '/'))).GetAwaiter().GetResult();
        }
        finally
        {
            TryDelete(() => Directory.Delete(staging, true));
        }
        Console.WriteLine($"{pack.Name} removed. Addon work was stopped; engine caches and added models were preserved.");
        return 0;
    }
    int gone = 0;
    foreach (var f in pack.Files)
    {
        string abs = Path.Combine(installDir, f);
        if (File.Exists(abs))
        {
            TryDelete(() => { File.SetAttributes(abs, FileAttributes.Normal); File.Delete(abs); });
            gone++;
        }
    }
    var installed = ReadInstalledComponents(index);
    installed.Remove(pack.Name);
    tensorRtDeclineChange = removeChange ?? tensorRtDeclineChange;
    WriteInstalledComponents(installed);
    Console.WriteLine($"{pack.Name} removed ({gone} files). Engine caches and models you added are untouched.");
    return 0;
}

async Task<int> AutoComponentsAsync()
{
    var index = await GetPackIndexAsync();
    var gpus = ListNvidiaGpus();
    var (hasNvidia, _, gpu) = GpuSupport.Summary(gpus);
    var rec = RecommendedPacks(index, gpus);
    bool native = GpuSupport.NativeGpu(gpus);
    // --exclude tensorrt declines it, --include of it takes that back
    SetTensorRtDeclined(TensorRtChoice.AutoChange(autoInclude, autoExclude));
    if (storeMode)
    {
        return await AutoStoreAsync(index, rec, hasNvidia, gpu, native);
    }
    var installed = ReadInstalledComponents(index);
    var (include, exclude) = AutoChoices(index, rec, installed, hasNvidia, native);
    // "Needs installing" is not just "absent": a pack already recorded as installed is stale when
    // the dep that governs it moved (a TensorRT/RIFE bump) or when its files on disk are not this
    // pack's content. Without this, --auto reports "everything is installed" after an upgrade and
    // the old runtime is kept forever; InstallComponentAsync re-checks and still skips genuine no-ops.
    var missing = index.Packs
        .Where(p => (PreselectPack(p, installed, rec, native) || include.Contains(p.Name)) && !exclude.Contains(p.Name))
        .Where(p => !installed.TryGetValue(p.Name, out var recorded) ||
                    (p.Dep is not null && ReadManifestDep(localManifest, p.Dep) is string t &&
                     t != "" && recorded != t) ||
                    !PackContentMatches(p))
        .Select(p => p.Name).ToList();
    if (missing.Count == 0)
    {
        Console.WriteLine("Everything the detected hardware needs is already installed.");
        await ComponentsAsync(index, false);
        return 0;
    }
    Console.WriteLine($"Installing for {(hasNvidia ? gpu : "DirectML-class GPU")}: {string.Join(", ", missing)}");
    foreach (var name in missing)
    {
        int rc = await InstallComponentAsync(name);
        if (rc != 0)
        {
            return rc;
        }
    }
    return 0;
}

// Hardware summary for the setup installer's component picker, as trivially
// parseable KEY=value lines (Inno Setup has no JSON parser). GPU identity is
// local NVML and always available; TRT_PACKS needs the pack index (network or
// ANIMEJANAI_PACKS_DIR) - if that fails it is emitted empty and the installer
// falls back to a generic TensorRT toggle.
async Task<int> RecommendAsync()
{
    var gpus = ListNvidiaGpus();
    var (hasNvidia, _, gpu) = GpuSupport.Summary(gpus);
    // NVIDIA=1 only for a GPU TensorRT can use; NVIDIA_TOO_OLD names the NVIDIA GPUs too old for it
    // (the installer says why TensorRT is off); NVIDIA_NATIVE=1: one runs CUDA without TensorRT (RTX
    // 30 and newer), where TensorRT is optional rather than required, and off by default (setup starts
    // its box unticked unless the install has TensorRT)
    Console.WriteLine($"NVIDIA={(hasNvidia ? 1 : 0)}");
    Console.WriteLine($"GPU={gpu}");
    Console.WriteLine($"NVIDIA_TOO_OLD={GpuSupport.Describe(GpuSupport.TooOld(gpus))}");
    Console.WriteLine($"NVIDIA_NATIVE={(GpuSupport.NativeGpu(gpus) ? 1 : 0)}");
    string trtPacks = "";
    string trtSize = "";
    string rife = "rife";
    try
    {
        var index = await GetPackIndexAsync();
        var rec = RecommendedPacks(index, gpus);
        trtPacks = string.Join(",", rec);
        long bytes = index.Packs.Where(p => rec.Contains(p.Name)).Sum(p => p.Bytes);
        if (bytes > 0)
        {
            trtSize = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{bytes / 1e9:0.0} GB");
        }
        if (!index.Packs.Any(p => p.Name == "rife"))
        {
            rife = "";
        }
    }
    catch
    {
        // offline / no published packs yet: GPU lines still printed; the
        // installer keeps the TensorRT toggle and resolves packs at install
        // time (when network is needed anyway to download them).
    }
    Console.WriteLine($"TRT_PACKS={trtPacks}");
    // the download size of TRT_PACKS ("2.3 GB"), for the label
    Console.WriteLine($"TRT_SIZE={trtSize}");
    Console.WriteLine($"RIFE={rife}");
    return 0;
}

// ---- shared pack store ------------------------------------------------------------------------

// Store mode: the TensorRT runtime and the builder packs live in the per-user pack store
// (aji-runtime), from the shared runtime release this package pins; this release's own component
// packs keep the rest (RIFE). The store's pack names are this updater's (trt-runtime, trt-smNN,
// trt-ptx).
static bool StorePackName(string pack) => pack.StartsWith("trt-", StringComparison.OrdinalIgnoreCase);

// Whether this copy is the one the setup installer made: its uninstaller (unins000.exe, unins001.exe,
// ...) or the marker the installer writes before it first runs the updater is beside this updater, AND
// the installer's own record doesn't put the installed copy in another folder. `setupLocations` are the
// folders that record names (SetupInstallLocations). Both files come along when someone copies the
// installed folder, so a copy elsewhere on the same PC is a zip copy; with no record (a first install
// before Inno writes it, another PC, an unreadable registry) the files decide. Any other copy is a zip
// copy.
static bool IsSetupInstall(string dir, IReadOnlyCollection<string> setupLocations)
{
    bool setupFiles;
    try
    {
        setupFiles = File.Exists(Path.Combine(dir, SetupMarker)) ||
                     Directory.EnumerateFiles(dir, "unins*.exe").Any(f => Regex.IsMatch(Path.GetFileName(f), @"^unins\d{3}\.exe$", RegexOptions.IgnoreCase));
    }
    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
    {
        return false;
    }
    return setupFiles && (setupLocations.Count == 0 || setupLocations.Any(l => SamePath(l, dir)));
}

// The folders the setup installer's uninstall entries name: Inno Setup writes InstallLocation ({app}\)
// and "Inno Setup: App Path" ({app}) under HKCU\...\Uninstall\<AppId>_is1 (the installer is per-user:
// PrivilegesRequired=lowest). Both AppIds of installer/animejanai.iss: the release one and the
// /DInstallerTest one. Empty without an entry, off Windows, or on any registry error.
// ANIMEJANAI_SETUP_LOCATION (tests) stands in for the registry: a folder, or empty for no entry.
static List<string> SetupInstallLocations()
{
    var folders = new List<string>();
    if (Environment.GetEnvironmentVariable("ANIMEJANAI_SETUP_LOCATION") is { } fake)
    {
        if (fake.Trim().Length > 0)
        {
            folders.Add(fake.Trim());
        }
        return folders;
    }
    if (!OperatingSystem.IsWindows())
    {
        return folders;
    }
    foreach (var appId in new[] { "{8B2F4E1A-9C3D-4A7E-B5F6-AJANAI340MPV}", "{78315E8B-A449-4D53-940F-452A227D80AA}" })
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey($@"Software\Microsoft\Windows\CurrentVersion\Uninstall\{appId}_is1");
            foreach (var value in new[] { "InstallLocation", "Inno Setup: App Path" })
            {
                if (key?.GetValue(value) is string s && s.Trim().Length > 0)
                {
                    folders.Add(s.Trim());
                }
            }
        }
        catch (Exception e) when (e is System.Security.SecurityException or IOException or UnauthorizedAccessException) { }
    }
    return folders;
}

static bool SamePath(string? a, string? b)
{
    if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b))
    {
        return false;
    }
    try
    {
        return string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }
    catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
    {
        return false;
    }
}

// `aji-runtime show` output -> this copy's ref: only when there is a ref and it names this copy's
// launcher (show's app_path is absolute). A ref naming another path is another copy's.
static StoreRef? ParseOwnRef(string showJson, string appPath)
{
    try
    {
        using var doc = JsonDocument.Parse(showJson);
        var r = doc.RootElement;
        if (r.TryGetProperty("has_ref", out var has) && has.ValueKind == JsonValueKind.False)
        {
            return null;
        }
        string? refPath = r.TryGetProperty("app_path", out var ap) && ap.ValueKind == JsonValueKind.String ? ap.GetString() : null;
        if (!SamePath(refPath, appPath))
        {
            return null;
        }
        var packs = new Dictionary<string, (string, string)>(StringComparer.OrdinalIgnoreCase);
        if (r.TryGetProperty("packs", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var p in arr.EnumerateArray())
            {
                if (p.TryGetProperty("installed", out var i) && i.ValueKind == JsonValueKind.True)
                {
                    packs[p.GetProperty("name").GetString() ?? ""] =
                        (p.GetProperty("version").GetString() ?? "", p.GetProperty("dir").GetString() ?? "");
                }
            }
        }
        string id = r.TryGetProperty("ref_id", out var rid) && rid.ValueKind == JsonValueKind.String ? rid.GetString() ?? "" : "";
        return new StoreRef(id, packs);
    }
    catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException)
    {
        return null;
    }
}

static string? ReadManifestNested(string manifestPath, string key, string field)
{
    try
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
        if (doc.RootElement.TryGetProperty(key, out var o) && o.ValueKind == JsonValueKind.Object &&
            o.TryGetProperty(field, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s)
        {
            return s;
        }
    }
    catch { /* missing/unreadable manifest */ }
    return null;
}

static string Sha256Hex(byte[] data) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data)).ToLowerInvariant();

string StoreIndexPath() => Path.Combine(runtimeMirror!, $"packs-{(isWinRid ? "windows" : "linux")}-x64.json");

// The component list in store mode: the runtime release's TensorRT and builder packs (Files are paths
// inside the pack), then this release's own packs that aren't the store's (RIFE). This release's
// trt-* packs are kept aside (Replaced): their file lists are what an older version installed into
// the install folder. Without the runtime index (offline), an install that hasn't moved to the store
// yet keeps using its own release's packs.
async Task<PackIndex> GetStorePackIndexAsync()
{
    List<Pack> store;
    try
    {
        store = await GetStorePacksAsync();
    }
    catch (Exception e) when (!File.Exists(Path.Combine(inferenceDir, "aji-runtime.json")))
    {
        Console.WriteLine($"The shared runtime packs are unavailable ({e.Message}); using this release's component packs.");
        storeMode = false;
        return await GetReleasePackIndexAsync();
    }
    PackIndex own;
    try
    {
        own = await GetReleasePackIndexAsync();
    }
    catch (Exception e)
    {
        Console.WriteLine($"This release's component packs are unavailable ({e.Message}); RIFE can't be installed.");
        own = new PackIndex(ReadComponentVersion(), []);
    }
    return new PackIndex(own.PackageVersion,
        [.. store, .. own.Packs.Where(p => !StorePackName(p.Name))],
        own.Packs.Where(p => StorePackName(p.Name)).ToList());
}

async Task<List<Pack>> GetStorePacksAsync()
{
    string json;
    if (runtimeMirror is not null)
    {
        json = File.ReadAllText(StoreIndexPath());
    }
    else
    {
        using var client = NewClient();
        byte[] data = await client.GetByteArrayAsync(runtimeIndexUrl);
        if (Sha256Hex(data) != runtimeIndexSha!.ToLowerInvariant())
        {
            throw new InvalidOperationException("the runtime packs' index doesn't match the SHA-256 this version pins");
        }
        json = System.Text.Encoding.UTF8.GetString(data);
    }
    var packs = new List<Pack>();
    using var doc = JsonDocument.Parse(json);
    foreach (var e in doc.RootElement.GetProperty("packs").EnumerateArray())
    {
        string kind = e.TryGetProperty("kind", out var k) ? k.GetString() ?? "" : "";
        if (kind is not ("trt" or "trt-builder"))
        {
            continue; // mpv takes no TensorRT-RTX; DirectML ships in the core; the models are the manga apps'
        }
        var files = e.GetProperty("files").EnumerateArray()
            .Select(f => f.ValueKind == JsonValueKind.Object ? f.GetProperty("path").GetString() ?? "" : f.GetString() ?? "")
            .Where(f => f.Length > 0).ToList();
        packs.Add(new Pack(
            e.GetProperty("name").GetString() ?? "",
            e.GetProperty("asset").GetString() ?? "",
            e.GetProperty("url").GetString(),
            e.GetProperty("bytes").GetInt64(),
            files,
            null,
            e.TryGetProperty("installed_bytes", out var ib) ? ib.GetInt64() : 0,
            Store: true));
    }
    return packs;
}

// This copy's ref in the store (aji-runtime show), or null when the ref show reads isn't this copy's:
// none, or the plain id's ref naming another copy (an installed copy next to an older zip, a zip folder
// next to its copy). Packs: name -> (version, folder) of the packs installed.
StoreRef? ReadOwnRef()
{
    var (rc, stdout) = RunAjiRuntime(["show", .. StoreIdArgs()], quiet: true);
    return rc == 0 ? ParseOwnRef(stdout, appPath) : null;
}

// This copy's packs in the store (name -> (version, folder)): they count as installed here only when the
// ref is this copy's and animejanai/inference/aji-runtime.json, which libaji loads them by, is there.
// Otherwise nothing is installed here, and the next install is a normal ensure for this copy (nothing is
// downloaded for packs the store already has).
Dictionary<string, (string Version, string Dir)> ReadStorePacks() =>
    ReadOwnRef() is { } own && File.Exists(Path.Combine(inferenceDir, "aji-runtime.json"))
        ? own.Packs
        : new Dictionary<string, (string, string)>(StringComparer.OrdinalIgnoreCase);

// What this install uses from the store now: the store's packs for it, plus the trt-* packs an older
// version installed into the install folder, which the next ensure moves to the store.
HashSet<string> StoreWanted(PackIndex index)
{
    var want = new HashSet<string>(ReadStorePacks().Keys, StringComparer.OrdinalIgnoreCase);
    foreach (var name in ReadPrivateComponents(index).Keys)
    {
        if (StorePackName(name) && index.Packs.Any(p => p.Store && p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
        {
            want.Add(name);
        }
    }
    return want;
}

// aji-runtime ensure for exactly `want`: writes the ref and animejanai/inference/aji-runtime.json (libaji,
// the Lua scripts and the Manager read it), takes matching files from the inference folder first, then
// frees what no app uses; afterwards this install's private copies of those packs are deleted. With
// `check`, only the plan (its AJI_* lines are returned).
(int, string) StoreEnsure(PackIndex index, HashSet<string> want, bool check = false)
{
    if (StoreMissing())
    {
        return (1, "");
    }
    string indexArg = runtimeMirror is not null ? StoreIndexPath() : runtimeIndexUrl!;
    string sha = runtimeMirror is not null ? Sha256Hex(File.ReadAllBytes(indexArg)) : runtimeIndexSha!;
    // install order as the index lists them
    var ordered = index.Packs.Where(p => p.Store && want.Contains(p.Name)).Select(p => p.Name).ToList();
    List<string> arguments =
    [
        "ensure", "--app-id", StoreAppId, .. (zipCopy ? new[] { "--per-copy" } : []), "--app-path", appPath,
        "--app-version", ReadLocalVersion(), "--index", indexArg, "--index-sha256", sha,
        "--want", string.Join(",", ordered), "--gpus", "none", "--aji-dir", inferenceDir, "--adopt-from", inferenceDir,
    ];
    if (runtimeMirror is not null)
    {
        arguments.AddRange(["--mirror", runtimeMirror]);
    }
    if (check)
    {
        arguments.AddRange(["--check", "--progress", "lines"]);
        return RunAjiRuntime(arguments, quiet: true);
    }
    var (rc, output) = RunAjiRuntime(arguments, quiet: false);
    if (rc != 0)
    {
        return (rc, output);
    }
    RemovePrivatePackFiles(index);
    WriteInstalledComponents(ReadInstalledComponents(index));
    return (0, output);
}

// Drops this copy's ref. A ref show reads that names another copy is left alone (with the plain id an
// unref would drop it: an installed copy beside an older zip that still has the plain ref).
int StoreUnref()
{
    if (StoreMissing())
    {
        return 1;
    }
    int rc = 0;
    if (ReadOwnRef() is not null)
    {
        // the plain id with --app-path too: aji-runtime drops the plain ref only while it names this copy
        (rc, _) = RunAjiRuntime(["unref", .. StoreIdArgs(), .. (zipCopy ? Array.Empty<string>() : ["--app-path", appPath])], quiet: false);
    }
    if (rc == 0)
    {
        TryDelete(() => File.Delete(Path.Combine(inferenceDir, "aji-runtime.json")));
    }
    return rc;
}

// libaji's own files ship in the core and always stay, as do DirectML's (an older release's
// trt-runtime pack listed DirectML_LICENSE.txt, which the core needs with DirectML.dll).
static bool IsLibaji(string rel)
{
    string n = Path.GetFileName(rel).ToLowerInvariant();
    return (n.StartsWith("aji") && n.EndsWith(".dll")) || n.StartsWith("libaji") || n.StartsWith("directml");
}

// Where a store pack's file sat in the install folder before the store.
static string PrivatePath(string f) => Path.Combine("animejanai", "inference", f);

// The files an older version installed for the store's packs: this release's trt-* packs' lists, and
// files named like the store packs' in the inference folder.
IEnumerable<string> PrivatePackFiles(PackIndex index, Func<string, bool> pack) =>
    (index.Replaced ?? []).Where(p => pack(p.Name)).SelectMany(p => p.Files)
        .Concat(index.Packs.Where(p => p.Store && pack(p.Name)).SelectMany(p => p.Files.Select(PrivatePath)))
        .Where(f => !IsLibaji(f)).Distinct(StringComparer.OrdinalIgnoreCase);

bool PrivatePackFilesLeft(PackIndex index)
{
    var have = ReadStorePacks();
    return PrivatePackFiles(index, have.ContainsKey).Any(f => File.Exists(Path.Combine(installDir, f)));
}

// Once the store holds a pack, its copy in the install folder is unused (libaji loads the store's by
// full path), so it goes.
void RemovePrivatePackFiles(PackIndex index)
{
    var have = ReadStorePacks();
    int gone = 0;
    foreach (var f in PrivatePackFiles(index, have.ContainsKey))
    {
        string abs = Path.Combine(installDir, f);
        if (File.Exists(abs) || new FileInfo(abs).LinkTarget is not null)
        {
            TryDelete(() => { File.SetAttributes(abs, FileAttributes.Normal); File.Delete(abs); });
            gone++;
        }
    }
    if (gone > 0)
    {
        Console.WriteLine($"Removed {gone} file(s) from the install folder that the shared pack store now holds.");
    }
}

// The store's folder is missing, e.g. on a drive that isn't connected: the per-user store moved to another
// drive, or a folder chosen in AnimeJaNai Manager > Components > Storage. aji-runtime refuses to start an
// empty store in its place. Say so instead of passing on its error. Asks `aji-runtime location --json`
// (0.2.0+); an older one can't move the store.
bool StoreMissing()
{
    if (ReadLocation() is not { } loc || loc.Available)
    {
        return false;
    }
    Console.WriteLine(StoreMissingMessage(loc.Folder));
    return true;
}

static string StoreMissingMessage(string folder) =>
    $"The TensorRT runtime's folder {folder} isn't available. Is its drive connected? " +
    "Reconnect it, or choose another place in AnimeJaNai Manager > Components > Storage.";

// `aji-runtime location --json`; null when aji-runtime can't say (older than 0.2.0, or an error).
StoreLocation? ReadLocation()
{
    var (rc, stdout) = RunAjiRuntime(["location", "--json"], quiet: true);
    return rc == 0 ? ParseLocation(stdout) : null;
}

static StoreLocation? ParseLocation(string json)
{
    try
    {
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        string? Str(string key) => r.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        bool Flag(string key, bool fallback) => r.TryGetProperty(key, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? v.GetBoolean() : fallback;
        if (Str("root") is not { Length: > 0 } root)
        {
            return null;
        }
        return new StoreLocation(root, Flag("moved", false), Str("target"), Flag("available", true), Str("source"),
            Str("setting"), Flag("relative", false), Str("settings_file"), Str("default_root"));
    }
    catch (JsonException)
    {
        return null;
    }
}

// Runs aji-runtime. Its human output (stderr) is passed on line by line, as the Manager shows this
// updater's output; `quiet` shows only its errors. stdout (JSON, or AJI_* lines) is returned, and each of
// its lines goes to `onStdoutLine` as it arrives. aji-runtime writes UTF-8 (paths can hold any character).
(int, string) RunAjiRuntime(IEnumerable<string> arguments, bool quiet, Action<string>? onStdoutLine = null,
    Action<string>? onStderrLine = null)
{
    var psi = new ProcessStartInfo
    {
        FileName = ajiRuntime,
        UseShellExecute = false,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        StandardOutputEncoding = System.Text.Encoding.UTF8,
        StandardErrorEncoding = System.Text.Encoding.UTF8,
        CreateNoWindow = true,
        WorkingDirectory = installDir,
    };
    foreach (var a in arguments)
    {
        psi.ArgumentList.Add(a);
    }
    using var p = Process.Start(psi) ?? throw new InvalidOperationException("failed to start aji-runtime");
    var stdout = Task.Run(() =>
    {
        var all = new System.Text.StringBuilder();
        string? l;
        while ((l = p.StandardOutput.ReadLine()) != null)
        {
            all.Append(l).Append('\n');
            onStdoutLine?.Invoke(l);
        }
        return all.ToString();
    });
    string? line;
    while ((line = p.StandardError.ReadLine()) != null)
    {
        if (!quiet || line.StartsWith("error:", StringComparison.Ordinal))
        {
            Console.WriteLine(line.TrimEnd());
        }
        onStderrLine?.Invoke(line);
    }
    p.WaitForExit();
    return (p.ExitCode, stdout.Result);
}

// A zip copy keeps TensorRT inside its own folder unless told otherwise: before anything touches the
// store, a zip copy with no settings file and no TensorRT of its own yet (no aji-runtime.json) gets one
// naming animejanai\runtime (relative, so the folder can be moved or copied to another PC). An older zip
// copy that already has TensorRT in the per-user store stays there; installed copies use the per-user
// store. Needs aji-runtime 0.3.0+ (location's `source`); an older one is left as it is.
void DefaultZipStore()
{
    if (!storeMode || !zipCopy || File.Exists(Path.Combine(inferenceDir, "aji-runtime.json")))
    {
        return;
    }
    if (ReadLocation() is not { Source: "default", SettingsFile: { Length: > 0 } conf } || File.Exists(conf))
    {
        return;
    }
    var (rc, _) = RunAjiRuntime(["use", InsideStore], quiet: true);
    if (rc != 0)
    {
        Console.WriteLine("Couldn't set this copy's runtime folder; it uses the shared one.");
    }
}

// The bytes of the files in a folder (0 when it can't be read).
static long FolderBytes(string dir)
{
    try
    {
        return Directory.Exists(dir)
            ? new DirectoryInfo(dir).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length)
            : 0;
    }
    catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
    {
        return 0;
    }
}

// Which of the Manager's choices a store is: inside this copy, the per-user store, or another folder.
string StorageChoice(StoreLocation loc) =>
    SamePath(loc.Root, insideStoreDir) ? "inside" :
    SamePath(loc.Root, loc.DefaultRoot) ? "shared" : "custom";

// `--storage --json`, for AnimeJaNai Manager > Components > Storage: which store this copy uses and
// whether it has TensorRT there. Exactly one JSON object on stdout; offline and quick (aji-runtime
// location and show only).
int StorageJson()
{
    // UTF-8 when redirected (the Manager reads it so); a terminal keeps the console's own writer
    var json = Console.IsOutputRedirected ? Utf8Writer(Console.OpenStandardOutput()) : Console.Out;
    // anything else (aji-runtime's errors, the updater's own) goes to stderr
    Console.SetOut(Console.IsErrorRedirected ? Utf8Writer(Console.OpenStandardError()) : Console.Error);
    if (!storeMode)
    {
        Console.WriteLine("This install doesn't keep TensorRT in a pack store.");
        return 1;
    }
    DefaultZipStore();
    if (ReadLocation() is not { Source: not null, DefaultRoot: not null } loc)
    {
        Console.WriteLine("aji-runtime is too old to choose where TensorRT is kept.");
        return 1;
    }
    // A folder that isn't there can't be read: this copy has TensorRT in it when it has aji-runtime.json.
    var packs = loc.Available ? ReadStorePacks() : [];
    json.WriteLine(JsonSerializer.Serialize(new
    {
        choice = StorageChoice(loc),
        root = loc.Root,
        moved = loc.Moved,
        target = loc.Target,
        available = loc.Available,
        inside = insideStoreDir,
        shared = loc.DefaultRoot,
        installed = loc.Available ? packs.Count > 0 : File.Exists(Path.Combine(inferenceDir, "aji-runtime.json")),
        bytes = packs.Values.Sum(p => FolderBytes(p.Dir)),
    }));
    json.Flush();
    return 0;
}

// `--storage inside|shared|<folder>`: this copy uses that store from now on, and its packs move along
// (aji-runtime use: hard links or copies, never a download). AJI_MOVE <copied> <total> lines go to stdout
// as they come. On failure the reason is the last line of output.
int StorageSwitch(string choice)
{
    if (Console.IsOutputRedirected)
    {
        Console.SetOut(Utf8Writer(Console.OpenStandardOutput()));
    }
    int Fail(string reason)
    {
        Console.WriteLine(reason);
        return 1;
    }
    if (!storeMode)
    {
        return Fail("This install doesn't keep TensorRT in a pack store.");
    }
    try
    {
        AddonUpdateTransaction.RequireAppsClosed(installDir, includeManager: false);
    }
    catch (IOException)
    {
        return Fail("Close the player first: TensorRT can't be moved while it's in use. You can keep AnimeJaNai Manager open.");
    }
    DefaultZipStore();
    if (ReadLocation() is not { Source: not null, DefaultRoot: not null } loc)
    {
        return Fail("aji-runtime is too old to choose where TensorRT is kept.");
    }
    string target;
    if (choice.Equals("inside", StringComparison.OrdinalIgnoreCase))
    {
        target = InsideStore;
    }
    else if (choice.Equals("shared", StringComparison.OrdinalIgnoreCase))
    {
        target = "--shared";
    }
    else if (Path.IsPathFullyQualified(choice))
    {
        string folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(choice));
        target = SamePath(folder, insideStoreDir) ? InsideStore : SamePath(folder, loc.DefaultRoot) ? "--shared" : folder;
    }
    else
    {
        return Fail($"{choice}: give inside, shared or a full folder path.");
    }
    // Only this copy's ref moves along. Without one (nothing installed here yet, or the ref show reads is
    // another copy's) only the setting changes, and the next install goes there.
    bool own = ReadOwnRef() is not null;
    var arguments = new List<string> { "use", target };
    if (own)
    {
        arguments.AddRange(StoreIdArgs());
        if (!zipCopy)
        {
            arguments.AddRange(["--app-path", appPath]);
        }
        arguments.AddRange(["--aji-dir", inferenceDir]);
    }
    arguments.AddRange(["--progress", "lines"]);
    string? error = null;
    var (rc, _) = RunAjiRuntime(arguments, quiet: false, onStdoutLine: line =>
    {
        if (line.StartsWith("AJI_MOVE ", StringComparison.Ordinal))
        {
            Console.WriteLine(line.Trim());
        }
        else if (line.Trim() == "AJI_WAIT")
        {
            Console.WriteLine("Waiting for another app that is changing the runtime folder...");
        }
    }, onStderrLine: line =>
    {
        if (line.StartsWith("error: ", StringComparison.Ordinal))
        {
            error = line["error: ".Length..].Trim();
        }
    });
    if (rc != 0)
    {
        return Fail(error ?? $"aji-runtime exited with {rc}; nothing was moved.");
    }
    // as StoreEnsure leaves it: components.json records only this release's packs (it also marks that the
    // hardware setup ran, so it isn't created here, nor written where it holds only a decline)
    if (ComponentsFile.SetupRan(componentsRoot))
    {
        WriteInstalledComponents(ReadPrivateComponents(new PackIndex("", [])));
    }
    var now = ReadLocation();
    Console.WriteLine(now is null ? "Done." : $"TensorRT is now kept in {now.Folder}.");
    return 0;
}

static TextWriter Utf8Writer(Stream stream) =>
    TextWriter.Synchronized(new StreamWriter(stream, new System.Text.UTF8Encoding(false)) { AutoFlush = true });

// --auto in store mode: one ensure for the store's packs (if anything changed), then this release's
// packs (RIFE) as before.
async Task<int> AutoStoreAsync(PackIndex index, List<string> rec, bool hasNvidia, string gpu, bool native)
{
    var installed = ReadInstalledComponents(index);
    var (include, exclude) = AutoChoices(index, rec, installed, hasNvidia, native);
    var storeWant = StoreWanted(index);
    // what the store holds for this copy stays (an excluded one just isn't added)
    foreach (var p in index.Packs.Where(p => p.Store && (PreselectPack(p, installed, rec, native) || include.Contains(p.Name)) && !exclude.Contains(p.Name)))
    {
        storeWant.Add(p.Name);
    }
    var ownMissing = index.Packs
        .Where(p => !p.Store && (PreselectPack(p, installed, rec, native) || include.Contains(p.Name)) && !exclude.Contains(p.Name))
        .Where(p => !installed.TryGetValue(p.Name, out var recorded) ||
                    (p.Dep is not null && ReadManifestDep(localManifest, p.Dep) is string t && t != "" && recorded != t) ||
                    !PackContentMatches(p))
        .ToList();
    // Up to date only when ensure --check says everything is installed (it compares the store with the
    // packs this version pins, so a newer runtime release is noticed).
    bool storeCurrent;
    if (storeWant.Count > 0)
    {
        var (rc, lines) = StoreEnsure(index, storeWant, check: true);
        if (rc != 0)
        {
            return rc;
        }
        storeCurrent = lines.Split('\n').Any(l => l.Trim() == "AJI_DONE") &&
                       File.Exists(Path.Combine(inferenceDir, "aji-runtime.json")) && !PrivatePackFilesLeft(index);
    }
    else
    {
        // nothing wanted from the store: current unless this copy still holds a ref there (another
        // copy's ref is left alone)
        storeCurrent = ReadOwnRef() is null;
    }
    if (storeCurrent && ownMissing.Count == 0)
    {
        WriteInstalledComponents(ReadInstalledComponents(index));
        Console.WriteLine("Everything the detected hardware needs is already installed.");
        await ComponentsAsync(index, false);
        return 0;
    }
    Console.WriteLine($"Installing for {(hasNvidia ? gpu : "DirectML-class GPU")}: " +
        string.Join(", ", storeWant.Concat(ownMissing.Select(p => p.Name))));
    if (!storeCurrent)
    {
        int rc = storeWant.Count == 0 ? StoreUnref() : StoreEnsure(index, storeWant).Item1;
        if (rc != 0)
        {
            return rc;
        }
    }
    foreach (var p in ownMissing)
    {
        int rc = await InstallComponentAsync(p.Name);
        if (rc != 0)
        {
            return rc;
        }
    }
    WriteInstalledComponents(ReadInstalledComponents(index));
    return 0;
}

static HttpClient NewClient(bool redirects = true)
{
    var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = redirects });
    client.DefaultRequestHeaders.UserAgent.ParseAdd("AnimeJaNaiUpdater");
    return client;
}

static class Nvml
{
    [System.Runtime.InteropServices.DllImport("nvml.dll")]
    public static extern int nvmlInit_v2();
    [System.Runtime.InteropServices.DllImport("nvml.dll")]
    public static extern int nvmlShutdown();
    [System.Runtime.InteropServices.DllImport("nvml.dll")]
    public static extern int nvmlDeviceGetCount_v2(out uint deviceCount);
    [System.Runtime.InteropServices.DllImport("nvml.dll")]
    public static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out IntPtr device);
    [System.Runtime.InteropServices.DllImport("nvml.dll")]
    public static extern int nvmlDeviceGetCudaComputeCapability(IntPtr device, out int major, out int minor);
    [System.Runtime.InteropServices.DllImport("nvml.dll")]
    public static extern int nvmlDeviceGetName(IntPtr device, byte[] name, uint length);
    [System.Runtime.InteropServices.DllImport("nvml.dll")]
    public static extern int nvmlDeviceGetUUID(IntPtr device, byte[] uuid, uint length);
}

record Release(string Tag, List<Asset> Assets);
record Asset(string Name, string Url);
// InstalledBytes: the pack's total size once extracted (sum of its files on disk). Used to verify
// that what is on disk really is this pack's content, since components.json bookkeeping alone can
// be wrong. 0 when the index predates the field (older release) - verification is then skipped.
// Store: one of the shared runtime release's packs (aji-runtime installs it into the pack store; Files
// are paths inside the pack).
record Pack(string Name, string Asset, string? Url, long Bytes, List<string> Files, string? Dep,
            long InstalledBytes = 0, bool Store = false, string? Sha256 = null,
            Dictionary<string, string>? FileSha256 = null);
// Replaced (store mode): this release's own packs that the store's replace, for the files an older
// version installed.
record PackIndex(string PackageVersion, List<Pack> Packs, List<Pack>? Replaced = null);
// This copy's ref in the pack store: its id and its installed packs (name -> (version, folder)).
record StoreRef(string RefId, Dictionary<string, (string Version, string Dir)> Packs);
// `aji-runtime location --json`. Folder: where the store's files are (a moved per-user store's target).
record StoreLocation(string Root, bool Moved, string? Target, bool Available, string? Source, string? Setting,
                     bool Relative, string? SettingsFile, string? DefaultRoot)
{
    public string Folder => Moved && Target is { Length: > 0 } t ? t : Root;
}
