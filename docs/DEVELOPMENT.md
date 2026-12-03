# Local development

Orientation and runtime architecture live in [`../CLAUDE.md`](../CLAUDE.md); the release
runbook lives in [`RELEASE.md`](RELEASE.md). This file is the local loop.

Repo: `the-database/mpv-AnimeJaNai`. Note the **directory name and the repo name differ** —
the working copy is usually `mpv-upscale-2x_animejanai` while `origin` is `mpv-AnimeJaNai`.
Code inside the repo consistently uses the old name (e.g. `AnimeJaNaiUpdater/Program.cs`:
`const string Repo = "the-database/mpv-upscale-2x_animejanai"`), and the GitHub redirect makes
both work.

## Prerequisites

| Need | Why (evidence) |
|---|---|
| **.NET 10 SDK** | all three csproj target `net10.0`; `deploy.yml` pins `dotnet-version: '10.x'` in both legs. No `global.json`. |
| **Node 20** | `.github/workflows/benchmarks.yml` pins `node-version: "20"` for the catalog build |
| **7-Zip** + **Inno Setup 6** | Windows release only; CI installs them with `choco install 7zip -y` / `choco install innosetup -y` |
| **`wrangler`** | only to deploy `benchmark-proxy/` (devDependency `wrangler ^3.80.0`) |
| **An NVIDIA GPU + driver** | only to *run* the assembled package on the TensorRT backend, not to build |

Nothing else: **there is no test suite, no linter, and no formatter config** in this repo — no
`.editorconfig`, `Directory.Build.props`, `dotnet-tools.json`, eslint, or pre-commit. Do not go
looking for a `dotnet test` target.

## The assembler

`BuildMpvUpscale2xAnimeJaNai/` is a C# console app (top-level statements in `Program.cs`) that
downloads every component by pinned version and lays out the redistributable tree.

```powershell
dotnet publish BuildMpvUpscale2xAnimeJaNai/BuildMpvUpscale2xAnimeJaNai.csproj -c Release -o publish
./addons/tools/bootstrap.ps1
./addons/tools/package.ps1 -OutputDirectory "$env:TEMP/ajn-host"
$env:AJN_ADDON_BUNDLE = "$env:TEMP/ajn-host"
./publish/BuildMpvUpscale2xAnimeJaNai.exe 3.6.0
# -> ./publish/mpv-upscale-2x_animejanai-v3.6.0/
```

Every Windows package carries addon support, so a Windows assembly needs `AJN_ADDON_BUNDLE`:
the addon host bundle built from this checkout by `addons/tools/package.ps1` (what `deploy.yml`
does). Without it the assembler stops before downloading anything. Linux packages have no addon
support and don't need it.

On Linux the same binary is invoked without the extension:
`./publish/BuildMpvUpscale2xAnimeJaNai 3.6.0 --target linux-x64`.

### CLI

```
BuildMpvUpscale2xAnimeJaNai <version> [--target win-x64|linux-x64] [--packs] [--packs-only [dir]]
```

- **`<version>`** — required, must be the **first** positional arg. `Program.cs` throws
  `"Version is required (first positional arg)."` when
  `args.Length < 1 || args[0].StartsWith("--")`. It is used only as the install-folder suffix;
  there is no semver parsing.
- **`--target`** — `win-x64` or `linux-x64`; defaults to the host RID. Anything else throws
  `Unsupported --target '<rid>' (use win-x64 or linux-x64)`.
- **`--packs`** — after assembling, emit the component packs (`EmitComponentPacks()`) and then
  **slim the core tree** (`SlimInstallTree(packFiles)`), removing from the install tree what now
  ships as a downloadable pack. This is what CI uses.
- **`--packs-only [dir]`** — emit packs from an **already-built** tree and exit, skipping the
  whole download/assemble path. If `dir` is given and exists, it overrides the version-derived
  install directory. **Use this when iterating on packaging** — it is the only cheap mode.

> **The install directory is deleted first.** `Main()` opens with
> `if (Directory.Exists(installDirectory)) Directory.Delete(installDirectory, true);`
> A full run downloads several GB and takes minutes.

### What `Main()` does, in order

`InstallSevenZip` → `InstallInferenceRuntime` → `InstallAji` → `InstallOrtDml` *(Windows only)*
→ `InstallRife` → *(Windows:* `InstallMpvnet`, `InstallCustomLibmpv`, `InstallCustomMpvExe`*;
Linux:* `InstallLinuxMpv`*)* → `InstallYtDlp` → `InstallAnimeJaNaiCore` →
`PortConfigsForTarget` → `GenerateInputConf` → `InstallAnimeJaNaiManager` →
`WriteThirdPartyNotices` → `WriteLinuxLauncher` → `WriteVersionAndManifest` →
*(if `--packs`)* `EmitComponentPacks` + `SlimInstallTree`.

That order is where to intervene: to test a change to one component, find its `Install*`
function and use the matching override below rather than editing the function.

## Testing a locally built component instead of downloading it

These env vars are the actual dev hooks. All are read in
`BuildMpvUpscale2xAnimeJaNai/Program.cs` unless noted.

| Env var | Effect |
|---|---|
| `AJI_LOCAL_BUILD` | **Linux only** (guarded on non-Windows). Copies `libaji.so` / `libaji_trt.so` + tools from a local CMake build dir instead of downloading the release. |
| `AJI_LOCAL_ZIP` | Use a local built aji archive instead of downloading. On Windows this is how you test a fresh `aji-windows-x64.zip` — point it at the zip that `package-aji-release.ps1` emitted (`<aji-win>\dist\<tag>\aji-windows-x64.zip`; see that repo's `docs/BUILD-WINDOWS.md`). |
| `MPV_LINUX_LOCAL` | Use a local meson build dir for `mpv` + `libmpv.so*` (e.g. `~/src/mpv/build`) instead of the `the-database/mpv` release asset. |
| `MPV_LINUX_EXTRA_LIBS` | `:`-separated dirs; globs `libplacebo.so*` into `mpv/`. Pair with `MPV_LINUX_LOCAL` when your local mpv links a libplacebo the bundle does not carry. |
| `MANAGER_LOCAL` | A local directory (copied) **or** a zip / `tar.zst` (extracted) for the AnimeJaNai Manager, instead of its release asset. |
| `TRT_LOCAL_ZIP` | Windows: an already-downloaded NVIDIA TensorRT zip, instead of re-fetching ~2 GB each run. |
| `TRT_LINUX_ROOT` | Linux TensorRT source root (e.g. `/usr`). Reads `$root/lib/x86_64-linux-gnu` and `$root/bin/trtexec`. Unset = download the `.deb`s from NVIDIA. |
| `CUDA_LINUX_LIB` | Source dir for `libcudart.so*`. Unset = download the CUDA redistributable archive. |
| `ANIMEJANAI_PACKS_DIR` | **Updater**, not the assembler (`AnimeJaNaiUpdater/Program.cs:857`). Point at a local dir holding `packs.json` + the pack archives so `--components` / `--install` / `--recommend` work against **unpublished** packs. Essential while a release is still a draft: the public releases API cannot see draft assets. |
| `AJI_RUNTIME_LOCAL` | A local `aji-runtime(.exe)` (the shared pack store's tool) instead of the pinned the-database/aji-runtime release. |
| `ANIMEJANAI_RUNTIME_MIRROR` | **Updater.** A local dir holding the shared runtime release's `packs-<platform>.json` + archives, so store mode installs without the network. |
| `AJI_RUNTIME_STORE` | **aji-runtime** (the updater runs it). Points the shared pack store at a test folder; it overrides `aji-runtime.conf`, so a zip copy then gets no default settings file. To test the per-copy and settings-file behaviour, set `LOCALAPPDATA` to a scratch folder instead (aji-runtime derives the per-user store from it). Use one or the other for every test run: the real store is shared with the user's other apps. |
| `ANIMEJANAI_ROOT` | **Benchmark tool** fallback for the install root when `--install-root` is not given. |
| `ANIMEJANAI_SETUP_LOCATION` | **Updater** (testing). Stands in for the setup installer's uninstall entry when it decides whether a copy with `unins???.exe` / `installed-by-setup.txt` is the installed copy: a folder, or empty for no entry. Needed to simulate an installed copy on a PC where mpv-AnimeJaNai is really installed (that entry names the real folder, so every other copy is a zip copy). |
| `ANIMEJANAI_NVIDIA_GPUS` | **`animejanai_backend.lua`** (testing). Stands in for `nvidia-smi --query-gpu=uuid,compute_cap,name --format=csv,noheader`, lines separated by `;`, e.g. `GPU-1234, 6.1, NVIDIA GeForce GTX 1080`, to try the pre-Turing and RTX 20 rules without such a GPU. `luajit tests/lua/animejanai_backend_test.lua` runs the script against made-up PCs with it. |
| `AJI_ORT_VERBOSE=1` | Runtime, not build: makes ONNX Runtime log node placement to stderr. Use it to confirm no `Conv`/`PReLU` landed on `CPUExecutionProvider` on the DirectML backend. |

## The other three projects

All are published into the assembled tree by CI, not by the assembler.

### `AnimeJaNaiUpdater/`

Ships at the install root. Shares source with the assembler via
`<Compile Include="..\BuildMpvUpscale2xAnimeJaNai\Downloader.cs" Link="Downloader.cs" />`, so a
change to `Downloader.cs` affects both.

```
AnimeJaNaiUpdater.exe [--check|--apply|--components|--install <pack>|--remove <pack>|--decline tensorrt|--auto [--include|--exclude <packs>]|--recommend]
AnimeJaNaiUpdater.exe --storage --json | --storage inside|shared|<folder>
```

`--check` prints `UPDATE_AVAILABLE <ver>` or `UP_TO_DATE <ver>` (consumed by
`scripts/animejanai_update.lua`). `--components` also accepts `--json`. `--recommend` is what
the Inno Setup wizard shells out to for the GPU-aware component picker, parsing `NVIDIA=`,
`GPU=`, `NVIDIA_TOO_OLD=`, `NVIDIA_NATIVE=`, `TRT_PACKS=`, `TRT_SIZE=`, `RIFE=` lines back out of stdout.

**TensorRT is optional** where the CUDA backend runs on the built-in CUDA kernels alone (`aji_cuda`,
compute capability 8.0+: GeForce RTX 30 series and newer; `NVIDIA_NATIVE=1`), and **off by default**
there: `--auto` (the Manager's first-run setup) doesn't install the TensorRT packs while TensorRT
(`trt-runtime`) isn't installed, unless asked for (`--auto --include tensorrt`, `--install`, the
Components page); one that's installed stays current. `--components --json` then gives those packs
`recommended: false`, `optional: true` and `preselect: false`; elsewhere `optional` is false. The setup
installer starts its TensorRT box unticked there unless the install being upgraded has TensorRT (a
silent run the same), and AppRun installs it only after `--tensorrt` (`$DATA/.tensorrt-wanted`) or
when it's already in the store. Turning it down writes
`"declined": ["tensorrt"]` into `components.json`; `--auto` then leaves out the TensorRT packs that
aren't installed (a TensorRT already installed stays current). Set by `--decline tensorrt` (the setup
installer, when its TensorRT box is unticked on an RTX 20 / GTX 16 series PC), `--auto --exclude tensorrt` and
`--remove trt-runtime`; cleared only by an explicit `--install` of any `trt-*` pack and `--auto
--include tensorrt` (`tensorrt` stands for every `trt-*` pack in `--include` / `--exclude`), never by
`--auto` updating a builder pack left from before the decline. A `components.json` with
only the mark records no packs: they're still inferred from disk, and RIFE stays preselected.
`--components --json` adds `declined` (the marks) and, per pack, `declined` (a TensorRT pack the mark
leaves out; the Manager treats a declined `trt-runtime` as the whole group). An upgrade through the
setup installer starts with its TensorRT box unticked where the install declined it (and TensorRT
isn't installed), and a silent one doesn't install it. In the AppImage (`ANIMEJANAI_APPIMAGE=1`) the
updater keeps `components.json` in the data folder AppRun exports as `ANIMEJANAI_ROOT`, where
AppRun's `--no-tensorrt` (refused on a PC whose GPU needs TensorRT) writes the mark. The rules live in
`AnimeJaNaiUpdater/ComponentChoices.cs`; `tests/UpdaterGpu` and `tests/updater-regressions` check them.

**Which pack store, and whose ref.** The copy the setup installer made keeps the plain ref id
`mpv-animejanai`: it has an `unins???.exe` beside the updater or `installed-by-setup.txt` (which the
installer writes before it first runs the updater), and the installer's uninstall entry
(`HKCU\Software\Microsoft\Windows\CurrentVersion\Uninstall\<AppId>_is1`, `InstallLocation` /
`Inno Setup: App Path`, for both AppIds in `animejanai.iss`) names this folder or doesn't exist. A
copy of the installed folder elsewhere on the same PC has the files but not the entry, so it is a zip
copy. Any other Windows copy (a portable zip) passes
`--per-copy --app-path <launcher>` to every `ensure` / `show` / `unref` / `use`, so its ref is
`mpv-animejanai-<8 hex>` of its path. TensorRT counts as installed only when the ref `show` reads
names this copy's launcher and `animejanai/inference/aji-runtime.json` is there; another copy's ref
is never changed or dropped. A zip copy with no `aji-runtime.conf` and no TensorRT yet writes
`store = animejanai\runtime` (`aji-runtime use animejanai\runtime`) before `--components`,
`--install`, `--remove`, `--auto` and `--storage` touch the store: relative, so the folder can be
moved or copied to another PC. An older zip copy that already has TensorRT in the per-user store
stays there (its next `--auto` moves the ref to the per-copy id). Linux installs keep the plain id
and the per-user store.

`--storage --json` (for AnimeJaNai Manager > Components > Storage) prints one JSON object:
`choice` (`inside` | `shared` | `custom`), `root`, `moved`, `target`, `available` (from
`aji-runtime location --json`), `inside`, `shared` (the per-user store), `installed` (TensorRT of
this copy's own in that store) and `bytes` (its pack folders' size). It exits non-zero outside store
mode or with an aji-runtime older than 0.3.0. `--storage inside|shared|<folder>` switches with
`aji-runtime use` (packs move by hard link or copy, `AJI_MOVE <copied> <total>` lines on stdout);
it's refused while the player runs from this folder, and on failure the reason is the last line.
Both write UTF-8. `aji-runtime.conf` and `animejanai/runtime` are in `user_preserve` and never
shipped.

TensorRT needs compute capability 7.5+ (GeForce RTX 20 / GTX 16 series and newer;
`GpuSupport.TrtMinComputeCapability` in `AnimeJaNaiUpdater/GpuSupport.cs`), the built-in CUDA kernels
8.0+ (`GpuSupport.NativeMinComputeCapability`; `GpuSupport.StateOf` gives the CUDA backend's state per GPU). An older NVIDIA GPU
counts as no NVIDIA GPU: `NVIDIA=0`, `gpu.nvidia` false, no TensorRT packs, and it is left out
of `gpus`; it is listed in `NVIDIA_TOO_OLD=` and `unsupported_gpus` instead. A mixed PC ignores
only the old GPU. `dotnet run --project tests/UpdaterGpu` checks these rules on made-up GPU
lists.

```powershell
dotnet publish AnimeJaNaiUpdater/AnimeJaNaiUpdater.csproj -c Release -o updater-publish
```

### `AnimeJaNaiBenchmark/`

The cross-platform replacement for `benchmark.ps1`; drives mpv over JSON IPC and samples
estimated-frame-number.

```
AnimeJaNaiBenchmark [--install-root DIR] [--slots 1010,1011] [--fps-floor N] [--out results.json]
```

Defaults from source: `--fps-floor` 8, `--slots` `1010,1011`; the install root falls back to
`ANIMEJANAI_ROOT` then `AppContext.BaseDirectory`. Player path is `mpvnet.com` on Windows,
`mpv/mpv` on Linux. The csproj is deliberately RID-agnostic — RID and `--self-contained` come
from the publish command.

All three projects' `bin/` and `obj/` are `.gitignore`d. (`AnimeJaNaiBenchmark`'s were tracked
until they were removed from the index; nothing consumed them — `deploy.yml` publishes the tool
from source.)

### `benchmark-proxy/`

Cloudflare Worker that turns a benchmark submission into a PR. `npm install`, then
`npx wrangler dev` locally or `npx wrangler deploy`. Secrets are set out-of-band:
`npx wrangler secret put GITHUB_TOKEN` (a fine-grained PAT scoped to this repo with Contents +
Pull requests write) and the optional `SUBMIT_TOKEN`, which must match the Manager's
`X-Submit-Token`. Route and vars live in `wrangler.toml`.

## Editing the runtime overlay

`BuildMpvUpscale2xAnimeJaNai/mpv-upscale-2x_animejanai/` is copied verbatim into the install
tree by `InstallAnimeJaNaiCore()`. The rules that are easy to get wrong:

- **`portable_config/mpv-animejanai.conf` is managed** — its header says "DO NOT EDIT. Replaced
  on every update." This is where AnimeJaNai's mpv options belong, including the `[subs-gpu]`
  profile. Putting those options in Lua or in the Manager instead is the anti-pattern.
- **`portable_config/input.conf` is generated**, not committed. `GenerateInputConf()` writes a
  header, then the whole of `input-animejanai.conf` between
  `#@ANIMEJANAI-MANAGED-BEGIN` / `#@ANIMEJANAI-MANAGED-END`, then a user section. The updater's
  regenerator matches those markers by prefix (`AnimeJaNaiUpdater/Program.cs:325-326`), so **the
  marker text must stay byte-identical** in both places. Edit `input-animejanai.conf`, never a
  generated `input.conf`.
- **Never-overwritten user files** (`user_preserve` in `WriteVersionAndManifest()`):
  `animejanai/animejanai.conf`, `animejanai/currentanimejanai.log`, `portable_config/mpv.conf`,
  `portable_config/input.conf`, `portable_config/saved-props.json`,
  `portable_config/settings.xml`, `portable_config/screenshots`.
  `installer/animejanai.iss` installs the same set with `Flags: onlyifdoesntexist` — **keep the
  two lists in sync**; the `.iss` says so in a comment.
- **`overlay_paths`** decides what a lightweight in-place update overwrites: `version.txt`,
  `manifest.json`, the updater exe, `animejanai/onnx`, `animejanai/benchmarks`, plus the
  platform's aji libs and tools. A new file only reaches existing installs via a full update
  unless it is added here.

## Benchmark catalog and site

```bash
node scripts/build-benchmarks.mjs     # data/benchmarks/submissions/*.json -> site/benchmarks.json
```

Pure Node built-ins, no dependencies. Validation: `schema === 1`, backend in
`{TensorRT, DirectML, ncnn}`, resolution matching `/^\d{2,5}x\d{2,5}$/`, numeric fps with `-1`
as the "too slow" sentinel, and at least one real measurement.

`benchmarks.yml` runs this on pushes to `main` touching `data/benchmarks/submissions/**`,
`site/**`, or the script, then deploys `site/` to GitHub Pages (`benchmarks.animejan.ai`).
To reject a submission, close its PR; to unpublish a result, delete its JSON — the next catalog
build drops it.

> The committed `site/benchmarks.json` is a placeholder (`"count": 0`, empty `submissions`,
> `generated_at` 2026-06-13). It is regenerated in CI and never committed back, so do not read
> the checked-in copy as the live catalog.

## Known rough edges

- **`build/Dockerfile.ubuntu2204` references a `build-stack.sh`** that exists in no repo on this
  machine (a `find` across every checkout finds nothing). How the from-source
  wayland/FFmpeg/libplacebo stack inside that image is built is therefore not documented
  anywhere here. The mpv fork's `ci/build-linux-portable.sh` does the equivalent work for the
  mpv bundle.
- **`README.md` documents `portable_config/mpv-user.conf` and `input-user.conf`.** Neither file
  exists in the overlay, and `manifest.json`'s `user_preserve` names `portable_config/mpv.conf`
  and `portable_config/input.conf` instead. Treat the README's filenames as unverified.
- **`.gitignore` still lists `animejanai/core/currentanimejanai.log` and `*.pyc`** — leftovers
  from the removed Python layer. `animejanai/core/` does not exist; the log now lives at
  `animejanai/currentanimejanai.log`.
- **No Windows publish step for `AnimeJaNaiBenchmark`.** `deploy.yml` publishes it only in the
  Linux leg; the Windows tree still relies on `benchmark.ps1`.
