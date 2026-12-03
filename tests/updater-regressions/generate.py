"""Generate an offline .NET test project using current updater methods unchanged.

Usage: python tests/updater-regressions/generate.py OUTPUT_DIRECTORY
Then: dotnet run --project OUTPUT_DIRECTORY/Checks.csproj
The HTTP-client factory is substituted; filesystem operations are real.
"""
from pathlib import Path
import re
import sys

here=Path(__file__).resolve().parent
source=(here.parents[1]/'AnimeJaNaiUpdater/Program.cs').read_text(encoding='utf-8-sig')
out=Path(sys.argv[1]).resolve(); out.mkdir(parents=True,exist_ok=True)
def method(signature):
    start=source.index(signature); end=source.index('{',start)+1; depth=1
    while depth:
        depth+=(source[end]=='{')-(source[end]=='}'); end+=1
    return source[start:end]
methods=[method(s) for s in ('void SyncInputConf()', 'string ReadLocalVersion()',
    'static string ReadManifestString(', 'string? PackVersionMismatch(',
    'string InstalledComponentTag()', 'static async Task<string?> GetReleaseFileAsync(',
    'async Task<string> GetLatestTagAsync()', 'async Task<Release> GetLatestReleaseAsync()',
    'async Task<Release> ProbeReleaseAsync(string tag)', 'async Task<Release> GetReleaseAsync(string url)',
    'async Task<PackIndex> GetReleasePackIndexAsync()', 'static void EnsureReplaceable(',
    'static bool IsPreserved(', 'static void TryDelete(', 'static HashSet<string> ReadUserPreserve(',
    'static bool IsSetupInstall(', 'static bool SamePath(', 'static StoreRef? ParseOwnRef(',
    'static StoreLocation? ParseLocation(',
    # components.json and TensorRT's declined mark (outside store mode)
    'Dictionary<string, string> ReadPrivateComponents(', 'bool PackOnDisk(', 'static string ReadManifestDep(',
    'void WriteInstalledComponents(', 'void SetTensorRtDeclined(',
    # --auto and --install as they run outside store mode (downloads, extraction, the store and the GPUs
    # are stand-ins below)
    'async Task<int> AutoComponentsAsync()', 'async Task<int> InstallComponentAsync(string name)',
    '(HashSet<string> Include, HashSet<string> Exclude) AutoChoices(', 'bool PackContentMatches(Pack pack)')]
for one_line in ('string ReadComponentVersion() =>', 'static string NormalizeRel(', 'string ReleaseDownloadUrl(',
                 'HashSet<string> ReadDeclined() =>', 'bool ComponentsNeverManaged() =>', 'bool PreselectPack(',
                 'static bool StorePackName(', 'List<string> RecommendedPacks(', 'bool TensorRtDeclined('):
    start=source.index(one_line)
    methods.append(source[start:source.index(';',start)+1])
repo=next(s for s in source.splitlines() if s.startswith('const string Repo ='))
# the assembler's user_preserve list, as the package's manifest.json carries it
builder=(here.parents[1]/'BuildMpvUpscale2xAnimeJaNai/Program.cs').read_text(encoding='utf-8-sig')
block=builder[builder.index('user_preserve = new[]'):]
block=block[:block.index('},')]
preserve=re.findall(r'^\s*"([^"]+)",', block, re.M)
# the installer's AppIds (Inno's {{ escape is one brace) and the ones the updater reads
iss=(here.parents[1]/'installer/animejanai.iss').read_text(encoding='utf-8-sig')
iss_ids=[i.replace('{{','{',1) for i in re.findall(r'^AppId=(\S+)', iss, re.M)]
fn=source[source.index('static List<string> SetupInstallLocations()'):]
updater_ids=re.findall(r'"(\{[0-9A-Za-z-]+\})"', fn[:fn.index('foreach (var value')])
marker=next(s for s in source.splitlines() if s.startswith('const string SetupMarker ='))
# where components.json is (the AppImage keeps it in its data folder), as the updater decides it
croot=source[source.index('string componentsRoot ='):]
croot=croot[len('string componentsRoot ='):croot.index(';')].strip()
wrapper='''using System.Text.Json;
using System.Text.RegularExpressions;
class Production
{
    MARKER
    private readonly string installDir;
    private string localManifest => Path.Combine(installDir, "manifest.json");
    private readonly HttpMessageHandler handler;
    private readonly bool isWinRid;
    private readonly string platformRid;
    private readonly bool storeMode = false;
    private bool? tensorRtDeclineChange;
    private readonly string componentsRoot;
    REPO
    public Production(string root, HttpMessageHandler handler, bool windows = true)
    { installDir=root; this.handler=handler; isWinRid=windows; platformRid=windows ? "win-x64" : "linux-x64";
      componentsRoot = CROOT; }
    // --auto / --install stand-ins: the pack index, the GPUs, --auto's lists, and what was extracted
    public PackIndex Index = new("", []);
    public List<NvidiaGpu> Gpus = [];
    public HashSet<string> autoInclude = new(StringComparer.OrdinalIgnoreCase), autoExclude = new(StringComparer.OrdinalIgnoreCase);
    public List<string> Extracted = [];
    Task<PackIndex> GetPackIndexAsync() => Task.FromResult(Index);
    List<NvidiaGpu> ListNvidiaGpus() => Gpus;
    static void CleanStalePackTemp() { }
    Dictionary<string, string> ReadInstalledComponents(PackIndex index) => ReadPrivateComponents(index);
    HashSet<string> StoreWanted(PackIndex index) => throw new InvalidOperationException("store mode");
    (int, string) StoreEnsure(PackIndex index, HashSet<string> want, bool check = false) => throw new InvalidOperationException("store mode");
    Task<int> AutoStoreAsync(PackIndex index, List<string> rec, bool hasNvidia, string gpu, bool native) => throw new InvalidOperationException("store mode");
    Task ComponentsAsync(PackIndex? prefetched, bool json = false, TextWriter? jsonOut = null, StringWriter? notes = null) => Task.CompletedTask;
    static bool DownloadedPackMatches(Pack pack, string archive) => true;
    Task DownloadWithProgress(Asset asset, string dest) => throw new InvalidOperationException("no downloads");
    static void VerifyPackSha256(Pack pack, string archive) { }
    void Extract(string archive, string outDir)
    {
        var pack = Index.Packs.First(p => p.Asset == Path.GetFileName(archive));
        Extracted.Add(pack.Name);
        foreach (var f in pack.Files)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(outDir, f))!);
            File.WriteAllText(Path.Combine(outDir, f), pack.Name);
        }
    }
    static class AddonUpdateTransaction
    {
        public const string PackageManifest = "addon-package.json";
        public static void RequireFilesNotInUse(string root, IEnumerable<string> files) { }
        public static Task ApplyAsync(string source, string target, HashSet<string> preserve, bool component = false) =>
            throw new InvalidOperationException("no addon package");
    }
    public Task<int> Auto() => AutoComponentsAsync();
    public string ComponentsPath => ComponentsFile.PathIn(componentsRoot);
    HttpClient NewClient(bool redirects = true) => new HttpClient(handler, disposeHandler:false);
    public void Sync() => SyncInputConf();
    public Task<PackIndex> Packs() => GetReleasePackIndexAsync();
    public Task<Release> Latest() => GetLatestReleaseAsync();
    public string? Mismatch(PackIndex index) => PackVersionMismatch(index);
    public static void Preflight(string source, string target, HashSet<string> preserve, string ownName) =>
        EnsureReplaceable(source, target, preserve, ownName);
    public static bool SetupInstall(string dir, params string[] setupLocations) => IsSetupInstall(dir, setupLocations);
    public static StoreRef? OwnRef(string json, string appPath) => ParseOwnRef(json, appPath);
    public static StoreLocation? Location(string json) => ParseLocation(json);
    public Dictionary<string, string> Installed(PackIndex index) => ReadPrivateComponents(index);
    public void WriteInstalled(Dictionary<string, string> installed) => WriteInstalledComponents(installed);
    public void SetDeclined(bool? change) => SetTensorRtDeclined(change);
    public HashSet<string> Declined() => ReadDeclined();
    public bool NeverManaged() => ComponentsNeverManaged();
    public bool Preselect(Pack pack, Dictionary<string, string> installed, List<string> rec, bool native = false) =>
        PreselectPack(pack, installed, rec, native);
    public static bool Preserved(string rel, HashSet<string> preserve) => IsPreserved(rel, preserve);
    public static HashSet<string> UserPreserve(string manifest) => ReadUserPreserve(manifest);
    public static readonly string[] BuilderUserPreserve = [PRESERVE];
    public static readonly string[] InstallerAppIds = [ISSIDS];
    public static readonly string[] UpdaterAppIds = [UPDIDS];
'''.replace('REPO',repo).replace('CROOT',croot).replace('MARKER',marker).replace('PRESERVE',', '.join('"%s"' % v for v in preserve)).replace('ISSIDS',', '.join('"%s"' % v for v in iss_ids)).replace('UPDIDS',', '.join('"%s"' % v for v in updater_ids))
(out/'Production.cs').write_text(wrapper+'\n'.join(methods)+'\n}\n'+
    source[source.index('record Release('):],encoding='utf-8')
(out/'Program.cs').write_bytes((here/'Cases.cs').read_bytes())
(out/'Checks.csproj').write_text('''<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework>
  <ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable><UseAppHost>false</UseAppHost>
  </PropertyGroup>
  <ItemGroup><Compile Include="CHOICES" Link="ComponentChoices.cs" /><Compile Include="GPUS" Link="GpuSupport.cs" /></ItemGroup>
</Project>
'''.replace('CHOICES',str(here.parents[1]/'AnimeJaNaiUpdater/ComponentChoices.cs')).replace('GPUS',str(here.parents[1]/'AnimeJaNaiUpdater/GpuSupport.cs')),encoding='utf-8')
print(out/'Checks.csproj')
