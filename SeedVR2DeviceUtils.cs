using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using FreneticUtilities.FreneticExtensions;
using FreneticUtilities.FreneticToolkit;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;
using SwarmUI.Backends;
using SwarmUI.Builtin_ComfyUIBackend;
using SwarmUI.Core;
using SwarmUI.Text2Image;
using SwarmUI.Utils;

namespace SeedVR2Upscaler;

/// <summary>Helper utilities for SeedVR2 device option discovery and selection.</summary>
public static class SeedVR2DeviceUtils
{
    /// <summary>Builds the list of possible offload devices, for the parameter's dropdown. Core calls this for every parameter list request,
    /// and to validate the parameter whenever it is set.</summary>
    /// <param name="session">The session that asks. Not used, all users have the same devices.</param>
    public static List<string> GetSeedVR2OffloadDeviceValues(Session session)
    {
        return [.. GetAllOffloadDevices().Select(v => $"{v}///{v}")];
    }

    /// <summary>Gets every offload device that is valid on any running backend, or that is detected locally.</summary>
    private static List<string> GetAllOffloadDevices()
    {
        return [.. BuildLocalSeedVR2DeviceList().Concat(GetSeedVR2Backends().SelectMany(b => GetNodeDevices(b, "offload_device"))).Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>GPU VRAM of backends in GiB, as a boxed double. Keyed by <see cref="ComfyUIAPIAbstractBackend.RawObjectInfo"/>, as a backend gets a new instance of that whenever it (re)starts.</summary>
    private static readonly ConditionalWeakTable<JObject, object> BackendVramCache = new();

    /// <summary>Gets the running ComfyUI backends that have the SeedVR2 nodes.</summary>
    private static ComfyUIAPIAbstractBackend[] GetSeedVR2Backends()
    {
        return [.. ComfyUIBackendExtension.RunningComfyBackends.Where(b => b.RawObjectInfo?.ContainsKey("SeedVR2LoadDiTModel") ?? false)];
    }

    /// <summary>Finds the backend that will run the workflow that is currently being generated, or null if that is unclear.</summary>
    /// <remarks>Core does not tell a workflow generator which backend it is for, so this is only known if exactly one running backend has the
    /// SeedVR2 nodes. Which backends are in use right now says nothing reliable: eg a workflow preview does not claim a backend at all.</remarks>
    private static ComfyUIAPIAbstractBackend FindCurrentBackend()
    {
        ComfyUIAPIAbstractBackend[] backends = GetSeedVR2Backends();
        return backends.Length == 1 ? backends[0] : null;
    }

    /// <summary>Gets the options that a device input of the SeedVR2 model loader node has on a backend, or an empty list if they can't be read.</summary>
    /// <param name="backend">The backend, must have the SeedVR2 nodes.</param>
    /// <param name="input">The ID of the node input, "device" or "offload_device".</param>
    private static List<string> GetNodeDevices(ComfyUIAPIAbstractBackend backend, string input)
    {
        JToken inputs = backend.RawObjectInfo?["SeedVR2LoadDiTModel"]?["input"];
        // Either '["COMBO", { "options": ["a", "b"] }]', or the older '[["a", "b"], { ... }]'
        if ((inputs?["required"]?[input] ?? inputs?["optional"]?[input]) is not JArray spec || spec.Count == 0)
        {
            return [];
        }
        JArray options = spec[0] as JArray ?? (spec.Count > 1 ? (spec[1] as JObject)?["options"] as JArray : null);
        return options is null ? [] : [.. options.Select(o => $"{o}")];
    }

    /// <summary>Asks the backend that will run the current workflow for the total VRAM of its GPU, in GiB.
    /// Returns null if it's unclear which backend that is, if it does not reply, or if it has no CUDA/ROCm GPU.</summary>
    public static double? GetBackendVramGiB()
    {
        ComfyUIAPIAbstractBackend backend = FindCurrentBackend();
        if (backend?.RawObjectInfo is not JObject cacheKey)
        {
            return null;
        }
        if (BackendVramCache.TryGetValue(cacheKey, out object cached))
        {
            return (double)cached;
        }
        try
        {
            using CancellationTokenSource cancel = Utilities.TimedCancel(TimeSpan.FromSeconds(5));
            JObject stats = backend.SendGet<JObject>("system_stats", cancel.Token).Result;
            if (stats["devices"] is not JArray { Count: > 0 } devices)
            {
                return null;
            }
            // ComfyUI lists its own default device first, but the SeedVR2 loaders get GetPrimaryComputeDevice(), which may be another GPU
            // (eg ComfyUI's '--default-device 1' keeps 'cuda:0' visible). So read the VRAM of the device that the model will actually be on.
            string computeDevice = GetPrimaryComputeDevice();
            JToken device = devices.FirstOrDefault(d => $"{d["type"]}:{d["index"]}" == computeDevice || $"{d["name"]}".StartsWith($"{computeDevice} "));
            // No fallback to the first entry if nothing matches: older ComfyUI versions only list their default device, which may be another GPU.
            // Other types are ignored as they don't have dedicated VRAM, eg "mps" reports system RAM.
            if (device is null || $"{device["type"]}" != "cuda")
            {
                return null;
            }
            double vramGiB = device.Value<long>("vram_total") / (1024.0 * 1024.0 * 1024.0);
            if (vramGiB <= 0)
            {
                return null;
            }
            Logs.Debug($"SeedVR2 Auto: Backend {backend.BackendData.ID} has GPU '{device["name"]}' with {vramGiB:F1} GiB VRAM");
            BackendVramCache.AddOrUpdate(cacheKey, vramGiB);
            return vramGiB;
        }
        catch (Exception ex)
        {
            Logs.Debug($"SeedVR2 Auto: Could not read the VRAM of backend {backend.BackendData.ID}: {ex.ReadableString()}");
            return null;
        }
    }

    /// <summary>Caches what a probe of the local GPUs found, as probes start external programs. A final result is kept until SwarmUI is restarted,
    /// as GPUs don't change while it runs. After a failure, the probe is tried again on the first call that is at least a minute later.</summary>
    /// <typeparam name="T">Type of the result.</typeparam>
    /// <param name="probe">Gets the result, and whether that is final. If not, it is what callers get until the next try.</param>
    private class ProbeCache<T>(Func<(T Result, bool IsFinal)> probe)
    {
        /// <summary>Held while probing, so that simultaneous callers wait for one probe rather than each start their own.</summary>
        private readonly LockObject ProbeLock = new();

        /// <summary>The latest result.</summary>
        private T Result;

        /// <summary>Whether <see cref="Result"/> is final.</summary>
        private bool IsFinal;

        /// <summary><see cref="Environment.TickCount64"/> value from which on a failed probe may be tried again.</summary>
        private long RetryAt;

        /// <summary>Gets the cached result, or probes if there is none.</summary>
        public T Get()
        {
            lock (ProbeLock)
            {
                if (!IsFinal && Environment.TickCount64 >= RetryAt)
                {
                    (Result, IsFinal) = probe();
                    RetryAt = Environment.TickCount64 + 60_000;
                }
                return Result;
            }
        }
    }

    /// <summary>Cache for <see cref="GetNvidiaGpus"/>. Finding none isn't final, as the result is the same if nvidia-smi can't reach the driver.</summary>
    private static readonly ProbeCache<NvidiaUtil.NvidiaInfo[]> NvidiaGpus = new(() => NvidiaUtil.QueryNvidia() is { Length: > 0 } gpus ? (gpus, true) : ([], false));

    /// <summary>Cached number of AMD GPUs.</summary>
    private static readonly ProbeCache<int> AmdGpuCount = new(ProbeAmdGpuCount);

    /// <summary>Cache for <see cref="DetectAmdVramGiB"/>.</summary>
    private static readonly ProbeCache<double?> AmdVramGiB = new(ProbeAmdVramGiB);

    /// <summary>Gets the NVIDIA GPUs of this machine, or an empty array if there are none. Unlike <see cref="NvidiaUtil.QueryNvidia"/>, which
    /// runs nvidia-smi again if its last result is over a second old, this keeps the first result. So only use what doesn't change, ie the
    /// number of GPUs, their names and their total memory.</summary>
    public static NvidiaUtil.NvidiaInfo[] GetNvidiaGpus()
    {
        return NvidiaGpus.Get();
    }

    /// <summary>Gets the VRAM of the largest AMD GPU of this machine in GiB, or null if there is none or it can't be read.</summary>
    public static double? DetectAmdVramGiB()
    {
        return AmdVramGiB.Get();
    }

    /// <summary>How running a GPU query tool ended.</summary>
    private enum ToolResult
    {
        /// <summary>The tool ran and reported success.</summary>
        Success,

        /// <summary>The tool is not installed.</summary>
        NotInstalled,

        /// <summary>The tool could not be started, reported an error, or took too long.</summary>
        Failed
    }

    /// <summary>Runs a GPU query tool, for at most 5 seconds.</summary>
    /// <param name="exe">Name or path of the program.</param>
    /// <param name="args">Command line arguments.</param>
    /// <param name="lines">The lines that the tool printed, or an empty array if it did not succeed.</param>
    private static ToolResult RunGpuTool(string exe, string args, out string[] lines)
    {
        lines = [];
        long deadline = Environment.TickCount64 + 5000;
        int remainingMs() => (int)Math.Max(0, deadline - Environment.TickCount64);
        Process process;
        try
        {
            process = Process.Start(new ProcessStartInfo(exe, args)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            });
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 2) // ENOENT on Linux, ERROR_FILE_NOT_FOUND on Windows
        {
            return ToolResult.NotInstalled;
        }
        catch
        {
            return ToolResult.Failed;
        }
        using (process)
        {
            // Read both streams at the same time, as the process blocks if either pipe is full.
            Task<string> stdout = process.StandardOutput.ReadToEndAsync();
            Task<string> stderr = process.StandardError.ReadToEndAsync();
            try
            {
                if (Task.WaitAll([stdout, stderr], remainingMs()) && process.WaitForExit(remainingMs()) && process.ExitCode == 0)
                {
                    lines = stdout.Result.Split('\n');
                    return ToolResult.Success;
                }
            }
            catch
            {
                // Handled like any other failure below.
            }
            KillProcess(process);
            try
            {
                Task.WaitAll([stdout, stderr], 1000);
            }
            catch
            {
                // Only waited for so that their exceptions count as observed.
            }
            return ToolResult.Failed;
        }
    }

    /// <summary>Kills a process and its children if it's still running.</summary>
    /// <param name="process">The process to kill.</param>
    private static void KillProcess(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(2000); // Not indefinitely, as a process that is stuck in a driver call may not end
            }
        }
        catch
        {
            // It may have exited between the check and the kill.
        }
    }

    /// <summary>Finds hipInfo, a tool of the AMD HIP SDK. On Windows this is next to the python.exe that a ComfyUI backend uses, if it's there.
    /// Otherwise returns the plain name, to have it looked up in PATH.</summary>
    private static string FindHipInfoPath()
    {
        if (!OperatingSystem.IsWindows())
        {
            return "hipInfo";
        }
        foreach (BackendHandler.BackendData backendData in Program.Backends.AllBackends.Values)
        {
            if (backendData?.AbstractBackend is not ComfyUISelfStartBackend { Settings.StartScript: { Length: > 0 } script })
            {
                continue;
            }
            try
            {
                // This is how core finds the python.exe to launch the backend with.
                ProcessStartInfo python = new() { FileName = "python" };
                NetworkBackendUtils.ConfigurePythonExeFor(script, "hipInfo-finder", python, out _, out _);
                string pythonDir = Path.GetDirectoryName(python.FileName);
                if (!string.IsNullOrEmpty(pythonDir) && File.Exists(Path.Combine(pythonDir, "hipInfo.exe")))
                {
                    return Path.Combine(pythonDir, "hipInfo.exe");
                }
            }
            catch
            {
                // Try the next backend.
            }
        }
        return "hipInfo";
    }

    /// <summary>Counts the AMD GPUs with rocm-smi, or with hipInfo if that isn't installed (eg on Windows). The count is final unless a tool failed.</summary>
    private static (int, bool) ProbeAmdGpuCount()
    {
        ToolResult result = RunGpuTool("rocm-smi", "--showid --csv", out string[] lines);
        if (result == ToolResult.Success)
        {
            return (lines.Skip(1).Count(line => !string.IsNullOrWhiteSpace(line)), true); // The first line is the CSV header
        }
        if (result == ToolResult.NotInstalled)
        {
            result = RunGpuTool(FindHipInfoPath(), "", out lines);
        }
        // hipInfo prints a line like "device#                           0" for each GPU
        return (lines.Count(line => line.TrimStart().StartsWith("device#", StringComparison.OrdinalIgnoreCase)), result != ToolResult.Failed);
    }

    /// <summary>Gets the VRAM of the largest AMD GPU with hipInfo on Windows, or with rocm-smi elsewhere. The result is null if no size was found.
    /// That is never final: the tool may have failed, or it may be installed later (hipInfo also comes with a ComfyUI backend, which can be added at any time).</summary>
    private static (double?, bool) ProbeAmdVramGiB()
    {
        bool isWindows = OperatingSystem.IsWindows();
        _ = isWindows ? RunGpuTool(FindHipInfoPath(), "", out string[] lines) : RunGpuTool("rocm-smi", "--showmeminfo vram --csv", out lines);
        double vramGiB = lines.Select(line => isWindows ? ParseHipInfoVramGiB(line) : ParseRocmSmiVramGiB(line)).DefaultIfEmpty(0).Max();
        return vramGiB > 0 ? (vramGiB, true) : (null, false);
    }

    /// <summary>Reads the total VRAM of a GPU from a line of hipInfo's output, eg "memInfo.total: 19.98 GB" or "totalGlobalMem: 19.98 GB".
    /// Returns 0 for any other line.</summary>
    /// <param name="line">The line of output.</param>
    private static double ParseHipInfoVramGiB(string line)
    {
        string[] parts = line.Split([' ', '\t', '\r'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || !(parts[0].StartsWith("memInfo.total:", StringComparison.OrdinalIgnoreCase) || parts[0].StartsWith("totalGlobalMem:", StringComparison.OrdinalIgnoreCase)))
        {
            return 0;
        }
        int unit = Array.FindIndex(parts, part => part.Equals("GB", StringComparison.OrdinalIgnoreCase));
        return unit > 0 && double.TryParse(parts[unit - 1].TrimEnd(',', ':', ';'), NumberStyles.Any, CultureInfo.InvariantCulture, out double gib) ? gib : 0;
    }

    /// <summary>Reads the total VRAM of a GPU in GiB from a line of rocm-smi's CSV output, which has the number of bytes in the second column.
    /// Returns 0 for any other line, eg the header.</summary>
    /// <param name="line">The line of output.</param>
    private static double ParseRocmSmiVramGiB(string line)
    {
        string[] parts = line.Split(',');
        return parts.Length >= 2 && long.TryParse(parts[1].Trim(), out long bytes) ? bytes / (1024.0 * 1024.0 * 1024.0) : 0;
    }

    /// <summary>Builds the list of offload devices that the SeedVR2 nodes would have on this machine, like get_device_list() in their
    /// memory_manager.py: "none", "cpu" unless the only GPU is an Apple one, and all GPUs. AMD GPUs are only looked for if there is no NVIDIA GPU.
    /// PyTorch names both "cuda:X".</summary>
    public static List<string> BuildLocalSeedVR2DeviceList()
    {
        int gpus = GetNvidiaGpus().Length;
        if (gpus == 0)
        {
            gpus = AmdGpuCount.Get();
        }
        // The nodes ask PyTorch whether "mps" is available, which can't be done here. It is on practically any Mac.
        bool hasMps = OperatingSystem.IsMacOS();
        List<string> devices = ["none"];
        if (gpus > 0 || !hasMps)
        {
            devices.Add("cpu");
        }
        devices.AddRange(Enumerable.Range(0, gpus).Select(i => $"cuda:{i}"));
        if (hasMps)
        {
            devices.Add("mps");
        }
        return devices;
    }

    /// <summary>
    /// Resolves an offload device string to send to SeedVR2 ComfyUI nodes.
    /// The param is toggleable: if the user did not enable it, a reasonable device is selected automatically.
    /// </summary>
    /// <param name="g">The relevant workflow generator.</param>
    /// <param name="offloadParam">The parameter with the user's choice of device.</param>
    /// <param name="requireNotNone">If true, the device can't be "none".</param>
    /// <param name="requireNotNoneReason">What <paramref name="requireNotNone"/> is needed for, for the error message.</param>
    /// <param name="forBlockSwap">If true, the device can't be the one the model runs on, as the nodes reject that when Block Swap is used.</param>
    public static string ResolveSeedVR2OffloadDevice(WorkflowGenerator g, T2IRegisteredParam<string> offloadParam, bool requireNotNone, string requireNotNoneReason, bool forBlockSwap = false)
    {
        // The backend's own list is exact. If it's not available, accept anything that may be valid.
        List<string> allowedList = FindCurrentBackend() is ComfyUIAPIAbstractBackend backend ? GetNodeDevices(backend, "offload_device") : [];
        if (allowedList.Count == 0)
        {
            allowedList = GetAllOffloadDevices();
        }
        HashSet<string> allowed = new(allowedList, StringComparer.OrdinalIgnoreCase);

        string resolved;
        if (g.UserInput.TryGet(offloadParam, out string chosen))
        {
            resolved = chosen.Before("///").Trim();
        }
        else
        {
            // Param not enabled (or not present): choose a sane device automatically.
            // If a non-"none" value is required, prefer cpu when available, otherwise first non-none.
            if (requireNotNone)
            {
                if (allowed.Contains("cpu"))
                {
                    resolved = "cpu";
                }
                else
                {
                    resolved = allowedList.FirstOrDefault(v => !v.Equals("none", StringComparison.OrdinalIgnoreCase)) ?? "none";
                }
            }
            else
            {
                resolved = "none";
            }
        }

        if (!allowed.Contains(resolved))
        {
            string valid = allowed.OrderBy(v => v, StringComparer.OrdinalIgnoreCase).JoinString(", ");
            throw new SwarmUserErrorException($"SeedVR2: Invalid VAE offload device '{resolved}'. Valid values are: {valid}.");
        }

        if (requireNotNone && resolved.Equals("none", StringComparison.OrdinalIgnoreCase))
        {
            throw new SwarmUserErrorException($"SeedVR2: {requireNotNoneReason} requires 'SeedVR2 VAE Offload Device' to be set (for example 'cpu').");
        }

        // On Apple devices ("mps") the nodes just ignore Block Swap. Caching alone works with any device, the model then stays in VRAM.
        if (forBlockSwap && !resolved.Equals("mps", StringComparison.OrdinalIgnoreCase) && resolved.Equals(GetPrimaryComputeDevice(), StringComparison.OrdinalIgnoreCase))
        {
            throw new SwarmUserErrorException($"SeedVR2: Block Swap moves parts of the model away from '{resolved}', the device it runs on, so 'SeedVR2 VAE Offload Device' can't be '{resolved}' too. "
                + "Choose another device (for example 'cpu'), or enable 'SeedVR2 Block Swap' and set it to 0 (presets and Auto may use Block Swap by default).");
        }

        return resolved;
    }

    /// <summary>
    /// Returns the primary compute device for SeedVR2 model loading.
    /// Prefers CUDA GPUs (NVIDIA or AMD ROCm, both exposed as cuda:X), then MPS on macOS.
    /// </summary>
    public static string GetPrimaryComputeDevice()
    {
        List<string> devices = FindCurrentBackend() is ComfyUIAPIAbstractBackend backend ? GetNodeDevices(backend, "device") : [];
        if (devices.Count == 0)
        {
            devices = BuildLocalSeedVR2DeviceList();
        }
        string cuda = devices.FirstOrDefault(d => d.StartsWith("cuda:", StringComparison.OrdinalIgnoreCase));
        if (cuda is not null)
        {
            return cuda;
        }
        if (devices.Contains("mps"))
        {
            return "mps";
        }
        // The nodes can't run on "cpu", and don't even load if the backend has no GPU. So there is one, it's just not detectable from here.
        return "cuda:0";
    }
}
