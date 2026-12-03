// components.json and the TensorRT component as one choice: pure logic (plus a file read), so
// tests/UpdaterGpu and tests/updater-regressions can check it. The same rules as VideoJaNai's updater
// (VideoJaNai.Core/ComponentChoices.cs) and the other JaNai apps.
using System.Text.Json;

// The updater's components.json at the install root: "installed" (pack -> version), written once the
// updater's hardware setup ran, and "declined" (components the user turned down: "tensorrt"). A file
// without "installed" (only a decline, written before any setup) records no packs: they are still
// inferred from disk, and the setup still counts as not run.
public static class ComponentsFile
{
    public const string FileName = "components.json";

    public static string PathIn(string root) => Path.Join(root, FileName);

    // The file's text, or null when it's missing or can't be read.
    public static string? TryRead(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // The packs it records, or null when it records none (no file, unreadable, or a decline only).
    public static Dictionary<string, string>? ReadInstalled(string? json)
    {
        if (json is null)
        {
            return null;
        }
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("installed", out var installed) || installed.ValueKind != JsonValueKind.Object)
            {
                return null;
            }
            var packs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var e in installed.EnumerateObject())
            {
                packs[e.Name] = e.Value.ValueKind == JsonValueKind.String ? e.Value.GetString() ?? "" : "";
            }
            return packs;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static HashSet<string> ReadDeclined(string? json)
    {
        var declined = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (json is null)
        {
            return declined;
        }
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("declined", out var d) && d.ValueKind == JsonValueKind.Array)
            {
                foreach (var e in d.EnumerateArray())
                {
                    if (e.ValueKind == JsonValueKind.String && e.GetString() is { Length: > 0 } name)
                    {
                        declined.Add(name);
                    }
                }
            }
        }
        catch (JsonException)
        {
            // an unreadable file declines nothing
        }
        return declined;
    }

    // Whether the updater's hardware setup ran on this tree (the file records the packs).
    public static bool SetupRan(string root) => ReadInstalled(TryRead(PathIn(root))) is not null;

    public static bool TensorRtDeclined(string root) => ReadDeclined(TryRead(PathIn(root))).Contains(TensorRtChoice.Alias);

    // The file's text: installed null leaves "installed" out (nothing recorded yet).
    public static string Write(IReadOnlyDictionary<string, string>? installed, IEnumerable<string> declined)
    {
        // written by hand: an absent "installed" (nothing recorded yet) is part of the format
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            if (installed is not null)
            {
                w.WriteStartObject("installed");
                foreach (var (name, version) in installed)
                {
                    w.WriteString(name, version);
                }
                w.WriteEndObject();
            }
            w.WriteStartArray("declined");
            foreach (var name in declined.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase))
            {
                w.WriteStringValue(name);
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }

    // The file's new text after a change to TensorRT's mark, or null when there's nothing to write
    // (no change, or taking back a mark on a tree without a file). Its "installed" stays as it is: a
    // tree without one gets the mark alone, so its packs are still inferred from disk.
    public static string? WithTensorRtChange(string? json, bool? change) =>
        change is null || (json is null && change == false)
            ? null
            : Write(ReadInstalled(json), WithTensorRt(ReadDeclined(json), change));

    // The declined marks with a change to TensorRT's (true: declined, false: taken back, null: none).
    public static HashSet<string> WithTensorRt(IEnumerable<string> declined, bool? change)
    {
        var result = new HashSet<string>(declined, StringComparer.OrdinalIgnoreCase);
        if (change == true)
        {
            result.Add(TensorRtChoice.Alias);
        }
        else if (change == false)
        {
            result.Remove(TensorRtChoice.Alias);
        }
        return result;
    }
}

// The TensorRT component as one choice for the updater: "tensorrt" in --include, --exclude and
// --decline stands for its packs (every trt-* pack: the runtime and the builder packs), and the
// declined mark keeps --auto (and the Manager's setup) from installing them. The built-in CUDA kernels
// run without it on GeForce RTX 30 and newer; RTX 20 / GTX 16 series GPUs need it for CUDA, and turning
// it down there means DirectML on Windows.
public static class TensorRtChoice
{
    public const string Alias = "tensorrt";

    public static bool Group(string pack) => pack.StartsWith("trt-", StringComparison.OrdinalIgnoreCase);

    static bool IsAlias(string name) => name.Equals(Alias, StringComparison.OrdinalIgnoreCase);

    // Declined counts while TensorRT's runtime isn't installed: once it is, its packs stay current.
    public static bool Declined(IEnumerable<string> declined, IReadOnlyDictionary<string, string> installed) =>
        declined.Any(IsAlias) && !installed.ContainsKey("trt-runtime");

    // TensorRT is off: its runtime isn't installed, and the user turned it down or it's off by default
    // here (offByDefault: an NVIDIA GPU runs the built-in CUDA kernels, compute capability 8.0+, GeForce
    // RTX 30 and newer, which run every default model). An install that has it keeps it current.
    public static bool Off(IEnumerable<string> declined, IReadOnlyDictionary<string, string> installed, bool offByDefault) =>
        (declined.Any(IsAlias) || offByDefault) && !installed.ContainsKey("trt-runtime");

    // A pack of the group that --auto leaves out while TensorRT is Off: every one not installed.
    public static bool PackOff(string pack, IEnumerable<string> declined, IReadOnlyDictionary<string, string> installed, bool offByDefault) =>
        Group(pack) && Off(declined, installed, offByDefault) && !installed.ContainsKey(pack);

    // A pack of the group that the mark leaves out: every one not installed while TensorRT is declined
    // (the whole group, not only the runtime). The --components --json "declined" per pack.
    public static bool PackDeclined(string pack, IEnumerable<string> declined, IReadOnlyDictionary<string, string> installed) =>
        Group(pack) && Declined(declined, installed) && !installed.ContainsKey(pack);

    // --auto's --include / --exclude with the alias expanded and the declined mark applied:
    // include tensorrt takes the TensorRT packs this hardware needs (rec); exclude tensorrt leaves
    // out every TensorRT pack (installed ones are kept, just not updated); declined, or off by default
    // (Off), leaves out the ones that aren't installed.
    public static (HashSet<string> Include, HashSet<string> Exclude) AutoChoices(
        IEnumerable<string> autoInclude, IEnumerable<string> autoExclude, IEnumerable<string> published,
        IEnumerable<string> rec, IReadOnlyDictionary<string, string> installed, IEnumerable<string> declined,
        bool offByDefault = false)
    {
        var include = new HashSet<string>(autoInclude.Where(n => !IsAlias(n)), StringComparer.OrdinalIgnoreCase);
        var exclude = new HashSet<string>(autoExclude.Where(n => !IsAlias(n)), StringComparer.OrdinalIgnoreCase);
        if (autoInclude.Any(IsAlias))
        {
            include.UnionWith(rec.Where(Group));
        }
        if (autoExclude.Any(IsAlias))
        {
            exclude.UnionWith(published.Where(Group));
            include.ExceptWith(exclude);
        }
        else if (Off(declined, installed, offByDefault))
        {
            exclude.UnionWith(published.Where(n => Group(n) && !installed.ContainsKey(n) && !include.Contains(n)));
        }
        return (include, exclude);
    }

    // The change an --auto run makes to the mark: --exclude tensorrt declines it, --include of it
    // (or of a TensorRT pack) takes that back.
    public static bool? AutoChange(IEnumerable<string> autoInclude, IEnumerable<string> autoExclude) =>
        autoExclude.Any(IsAlias) ? true
        : autoInclude.Any(n => IsAlias(n) || Group(n)) ? false
        : null;

    // --install of a pack: a TensorRT pack takes a decline back.
    public static bool? InstallChange(string pack) => Group(pack) ? false : null;

    // --remove of a pack: removing TensorRT's runtime declines it, so an update doesn't bring it back.
    public static bool? RemoveChange(string pack) =>
        pack.Equals("trt-runtime", StringComparison.OrdinalIgnoreCase) ? true : null;
}
