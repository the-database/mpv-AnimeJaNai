// The updater's TensorRT GPU rules (GpuSupport): which NVIDIA GPUs count, the packs they get, and
// what the CUDA backend can do on each; and the TensorRT choice (ComponentChoices.cs).

int failures = 0;
void Check(bool ok, string what)
{
    Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {what}");
    if (!ok)
    {
        failures++;
    }
}
void Same(IEnumerable<string> got, IEnumerable<string> want, string what) =>
    Check(got.SequenceEqual(want), $"{what}: [{string.Join(", ", got)}]");

NvidiaGpu Gpu(string name, int major, int minor) => new(name, major, minor, name.ToLowerInvariant());
var gtx1080 = Gpu("GTX 1080", 6, 1);
var v100 = Gpu("Tesla V100", 7, 0);
var gtx1660 = Gpu("GTX 1660", 7, 5);
var rtx3080 = Gpu("RTX 3080", 8, 6);
var rtx5090 = Gpu("RTX 5090", 12, 0);
var future = Gpu("Future", 13, 0);
string[] packs = ["trt-runtime", "trt-sm75", "trt-sm86", "trt-sm120", "trt-ptx", "rife"];

Check(GpuSupport.TrtMinComputeCapability == (7, 5), "the threshold is compute capability 7.5");
Check(!GpuSupport.TensorRtCapable(6, 1) && !GpuSupport.TensorRtCapable(7, 0) && !GpuSupport.TensorRtCapable(7, 2),
    "Pascal, Volta and Xavier are too old");
Check(GpuSupport.TensorRtCapable(7, 5) && GpuSupport.TensorRtCapable(8, 0) && GpuSupport.TensorRtCapable(12, 0),
    "Turing and newer are supported");

// a PC with only pre-Turing NVIDIA GPUs is a PC without an NVIDIA GPU: no TensorRT packs (DirectML)
Check(GpuSupport.Summary([gtx1080]) == (false, "", ""), "GTX 1080 alone: no NVIDIA GPU for TensorRT");
Check(GpuSupport.Summary([gtx1080, v100]) == (false, "", ""), "GTX 1080 + V100: none either");
Same(GpuSupport.RecommendedPacks(packs, [gtx1080]), [], "GTX 1080 alone: no packs, not trt-ptx");
Same(GpuSupport.RecommendedPacks(packs, [v100]), [], "V100 alone: no packs");
Same(GpuSupport.TooOld([gtx1080, rtx3080]).Select(g => g.Name), ["GTX 1080"], "the old GPU of a mixed pair");

// a mixed system ignores only the old GPU
Check(GpuSupport.Summary([gtx1080, rtx3080]) == (true, "sm86", "RTX 3080"), "GTX 1080 + RTX 3080: the RTX 3080");
Same(GpuSupport.RecommendedPacks(packs, [gtx1080, rtx3080]), ["trt-runtime", "trt-sm86"], "GTX 1080 + RTX 3080 packs");
Same(GpuSupport.Capable([gtx1080, rtx3080]).Select(g => g.Name), ["RTX 3080"], "the TensorRT GPU list");

// supported GPUs keep their packs; trt-ptx stays the fallback for generations newer than the packs
Same(GpuSupport.RecommendedPacks(packs, [gtx1660]), ["trt-runtime", "trt-sm75"], "GTX 1660 (7.5)");
Same(GpuSupport.RecommendedPacks(packs, [rtx5090, rtx3080, rtx3080]), ["trt-runtime", "trt-sm120", "trt-sm86"],
    "RTX 5090 + two RTX 3080");
Same(GpuSupport.RecommendedPacks(packs, [future]), ["trt-runtime", "trt-ptx"], "a newer GPU than the packs: trt-ptx");
Check(GpuSupport.Summary([rtx5090, rtx3080]) == (true, "sm120, sm86", "RTX 5090 + RTX 3080"), "the summary format");
Same(GpuSupport.RecommendedPacks(packs, []), [], "no NVIDIA GPU: no packs");

// NVML without a compute capability: treated as before (supported, sm00 -> trt-ptx)
var unknown = new NvidiaGpu("Unknown", 0, 0, "u", ComputeKnown: false);
Same(GpuSupport.RecommendedPacks(packs, [unknown]), ["trt-runtime", "trt-ptx"], "unknown compute capability");

Check(GpuSupport.TooOldMessage([gtx1080]) ==
      "TensorRT needs an NVIDIA GeForce RTX 20 / GTX 16 series or newer GPU (compute capability 7.5+); " +
      "GTX 1080 (compute 6.1) is too old for it", "the message names the GPU and its compute capability");
Check(GpuSupport.TooOldMessage([gtx1080, v100]).EndsWith("GTX 1080 (compute 6.1) + Tesla V100 (compute 7.0) are too old for it"),
    "the message for two GPUs");

// The CUDA backend: 7.5+ with TensorRT, 8.0+ on the built-in kernels alone
var rtx2080 = Gpu("RTX 2080", 7, 5);
Check(GpuSupport.CudaMinCompute(true, true) == (7, 5) && GpuSupport.CudaMinCompute(false, true) == (8, 0) &&
      GpuSupport.CudaMinCompute(false, false) is null, "the CUDA minimum follows what is installed");
Check(GpuSupport.StateOf(rtx3080, enginesInstalled: true, nativeAvailable: true) == CudaState.Full, "RTX 3080 with TensorRT: Full");
Check(GpuSupport.StateOf(rtx3080, false, true) == CudaState.NativeOnly, "RTX 3080 without TensorRT: NativeOnly");
Check(GpuSupport.StateOf(rtx3080, false, false) == CudaState.NeedsTensorRt, "RTX 3080 without TensorRT or aji_cuda: NeedsTensorRt");
Check(GpuSupport.StateOf(rtx2080, true, true) == CudaState.Full, "RTX 2080 with TensorRT: Full");
Check(GpuSupport.StateOf(rtx2080, false, true) == CudaState.NeedsTensorRt, "RTX 2080 without TensorRT: NeedsTensorRt");
Check(GpuSupport.StateOf(gtx1080, true, true) == CudaState.TooOld, "GTX 1080: TooOld");
Check(GpuSupport.StateOf(unknown, true, true) == CudaState.Full && GpuSupport.StateOf(unknown, false, true) == CudaState.NeedsTensorRt,
    "unknown compute capability: Full with TensorRT, NeedsTensorRt without");
Check(GpuSupport.NativeGpu([rtx2080, rtx3080]) && !GpuSupport.NativeGpu([rtx2080, gtx1080]) && !GpuSupport.NativeGpu([unknown]),
    "an RTX 30+ GPU makes TensorRT optional rather than required");
Check(GpuSupport.StateOf(rtx5090, false, true) == CudaState.NativeOnly && GpuSupport.StateOf(Gpu("A100", 8, 0), false, true) == CudaState.NativeOnly,
    "8.0 and 12.0 run the built-in kernels");

// TensorRT as one choice: the "tensorrt" alias, the declined mark, what changes it
string[] published = ["trt-runtime", "trt-sm75", "trt-sm86", "trt-ptx", "rife"];
string[] rec = ["trt-runtime", "trt-sm86"];
Dictionary<string, string> Inst(params string[] p) => p.ToDictionary(n => n, _ => "1");
string Sorted(IEnumerable<string> s) => string.Join(",", s.Order());
var (inc, exc) = TensorRtChoice.AutoChoices(["tensorrt", "rife"], [], published, rec, Inst(), []);
Check(Sorted(inc) == "rife,trt-runtime,trt-sm86" && exc.Count == 0, $"--include tensorrt takes the packs this GPU needs: {Sorted(inc)}");
(inc, exc) = TensorRtChoice.AutoChoices([], ["tensorrt"], published, rec, Inst("trt-runtime", "trt-sm86", "rife"), []);
Check(Sorted(exc) == "trt-ptx,trt-runtime,trt-sm75,trt-sm86" && inc.Count == 0,
    $"--exclude tensorrt leaves out every TensorRT pack, installed ones too: {Sorted(exc)}");
(inc, exc) = TensorRtChoice.AutoChoices([], [], published, rec, Inst("rife"), ["tensorrt"]);
Check(Sorted(exc) == "trt-ptx,trt-runtime,trt-sm75,trt-sm86", $"declined leaves out the whole group: {Sorted(exc)}");
(inc, exc) = TensorRtChoice.AutoChoices([], [], published, rec, Inst("trt-runtime"), ["tensorrt"]);
Check(exc.Count == 0, "declined with TensorRT installed: its packs stay current");
(inc, exc) = TensorRtChoice.AutoChoices(["trt-sm86"], [], published, rec, Inst(), ["tensorrt"]);
Check(inc.Contains("trt-sm86") && !exc.Contains("trt-sm86"), "an included pack wins over a decline");
Check(TensorRtChoice.PackDeclined("trt-sm86", ["tensorrt"], Inst("rife")) && TensorRtChoice.PackDeclined("trt-runtime", ["TensorRT"], Inst()) &&
      !TensorRtChoice.PackDeclined("rife", ["tensorrt"], Inst()) && !TensorRtChoice.PackDeclined("trt-sm86", ["tensorrt"], Inst("trt-runtime")) &&
      !TensorRtChoice.PackDeclined("trt-sm86", [], Inst()), "per pack: every TensorRT pack while the runtime isn't installed");
// off by default on a GPU that runs the built-in CUDA kernels (RTX 30 and newer): left out until installed
// or asked for; an installed one stays current
(inc, exc) = TensorRtChoice.AutoChoices([], [], published, rec, Inst("rife"), [], offByDefault: true);
Check(Sorted(exc) == "trt-ptx,trt-runtime,trt-sm75,trt-sm86", $"off by default leaves out the whole group: {Sorted(exc)}");
(inc, exc) = TensorRtChoice.AutoChoices([], [], published, rec, Inst("rife"), [], offByDefault: false);
Check(exc.Count == 0, "required (RTX 20 / GTX 16 series): nothing left out");
(inc, exc) = TensorRtChoice.AutoChoices([], [], published, rec, Inst("trt-runtime", "trt-sm86"), [], offByDefault: true);
Check(exc.Count == 0, "off by default with TensorRT installed: its packs stay current");
(inc, exc) = TensorRtChoice.AutoChoices(["tensorrt"], [], published, rec, Inst(), [], offByDefault: true);
Check(Sorted(inc) == "trt-runtime,trt-sm86" && !exc.Overlaps(inc), $"--include tensorrt installs it where it's off by default: {Sorted(inc)}");
Check(TensorRtChoice.Off([], Inst(), true) && !TensorRtChoice.Off([], Inst("trt-runtime"), true) && !TensorRtChoice.Off([], Inst(), false) &&
      TensorRtChoice.Off(["tensorrt"], Inst(), false) && TensorRtChoice.PackOff("trt-sm86", [], Inst("rife"), true) &&
      !TensorRtChoice.PackOff("rife", [], Inst(), true) && !TensorRtChoice.PackOff("trt-sm86", [], Inst("trt-sm86"), true),
    "Off / PackOff: declined or off by default, until the runtime (or the pack) is installed");
Check(TensorRtChoice.AutoChange([], ["tensorrt"]) == true && TensorRtChoice.AutoChange(["tensorrt"], []) == false &&
      TensorRtChoice.AutoChange(["trt-sm86"], []) == false && TensorRtChoice.AutoChange(["rife"], ["rife"]) is null,
    "--auto: --exclude tensorrt declines, --include takes it back");
Check(TensorRtChoice.InstallChange("trt-ptx") == false && TensorRtChoice.InstallChange("rife") is null &&
      TensorRtChoice.RemoveChange("trt-runtime") == true && TensorRtChoice.RemoveChange("trt-sm86") is null,
    "--install of a TensorRT pack takes a decline back; --remove trt-runtime declines");

// components.json: the mark alone records no packs; a change keeps the record
var text = ComponentsFile.Write(Inst("rife", "trt-runtime"), ["tensorrt"]);
Check(Sorted(ComponentsFile.ReadInstalled(text)!.Keys) == "rife,trt-runtime" && ComponentsFile.ReadDeclined(text).Contains("tensorrt"),
    "components.json reads back");
var markOnly = ComponentsFile.WithTensorRtChange(null, true)!;
Check(ComponentsFile.ReadInstalled(markOnly) is null && !markOnly.Contains("installed") && ComponentsFile.ReadDeclined(markOnly).Contains("tensorrt"),
    "a decline on a folder without components.json writes the mark alone");
Check(ComponentsFile.WithTensorRtChange(null, false) is null && ComponentsFile.WithTensorRtChange(text, null) is null,
    "nothing to write: no change, or taking back a mark without a file");
var back = ComponentsFile.WithTensorRtChange(ComponentsFile.Write(Inst("rife"), ["tensorrt"]), false)!;
Check(Sorted(ComponentsFile.ReadInstalled(back)!.Keys) == "rife" && ComponentsFile.ReadDeclined(back).Count == 0,
    "taking a decline back keeps the record");
Check(ComponentsFile.ReadDeclined("{\"installed\":{\"rife\":\"1\"}}").Count == 0 && ComponentsFile.ReadInstalled("not json") is null &&
      ComponentsFile.ReadDeclined("not json").Count == 0, "older and unreadable files");

Console.WriteLine(failures == 0 ? "all passed" : $"{failures} failed");
return failures == 0 ? 0 : 1;
