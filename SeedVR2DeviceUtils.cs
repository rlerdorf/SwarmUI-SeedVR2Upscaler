using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using FreneticUtilities.FreneticExtensions;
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
    /// <summary>Builds a list of possible offload devices.</summary>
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
    /// <remarks>Core does not tell a workflow generator which backend it is for, but it does claim the backend before generating the workflow.
    /// So this is only unclear if several backends have the SeedVR2 nodes, and more than one of those is in use right now.</remarks>
    private static ComfyUIAPIAbstractBackend FindCurrentBackend()
    {
        ComfyUIAPIAbstractBackend[] backends = GetSeedVR2Backends();
        if (backends.Length > 1)
        {
            backends = [.. backends.Where(b => b.BackendData.Usages > 0)];
        }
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
            // Fall back to the first entry only if it's clear that there is no other GPU it could be confused with.
            device ??= devices.Count == 1 ? devices[0] : null;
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

    /// <summary>
    /// Lock protecting <see cref="_rocmCache"/> and <see cref="_amdVramCache"/>.
    /// A lock (rather than Lazy) is used so transient failures can be retried on the next call.
    /// </summary>
    private static readonly object _rocmProbeLock = new();

    /// <summary>
    /// Cached ROCm GPU count. Null means not yet probed or last probe was transient (will retry after backoff).
    /// Set to a non-null value only on definitive results: rocm-smi not installed, or successful probe.
    /// </summary>
    private static int? _rocmCache = null;

    /// <summary>
    /// Environment.TickCount64 value after which a transient failure may be retried.
    /// Zero means no backoff is active.
    /// </summary>
    private static long _rocmRetryAfter = 0;

    /// <summary>
    /// Cached AMD VRAM amount in GiB. Null means not yet probed or last probe was transient.
    /// </summary>
    private static double? _amdVramCache = null;

    /// <summary>
    /// Environment.TickCount64 value after which a transient AMD VRAM failure may be retried.
    /// </summary>
    private static long _amdVramRetryAfter = 0;

    /// <summary>
    /// Attempts to count AMD GPUs. Tries rocm-smi first (Linux); if rocm-smi is not installed,
    /// falls back to hipInfo.exe (Windows HIP SDK). Returns 0 only if both tools are unavailable
    /// or all probes fail. On ROCm/HIP systems, AMD GPUs are exposed to PyTorch as cuda:X devices.
    /// Definitive results are cached permanently; transient failures apply a 60s backoff before retry.
    /// </summary>
    private static int CountRocmGpus()
    {
        lock (_rocmProbeLock)
        {
            if (_rocmCache.HasValue)
            {
                return _rocmCache.Value;
            }
            if (_rocmRetryAfter != 0 && Environment.TickCount64 < _rocmRetryAfter)
            {
                return 0; // backoff active — skip probe and return 0
            }
            (int count, bool permanent) = ProbeRocmGpuCount();
            if (permanent)
            {
                _rocmCache = count;
            }
            else
            {
                _rocmRetryAfter = Environment.TickCount64 + 60_000; // retry in 60s
            }
            return count;
        }
    }

    /// <summary>
    /// Runs rocm-smi to count AMD GPUs. Returns (count, permanent) where permanent=true means
    /// the result is definitive and should be cached; permanent=false means a transient failure
    /// occurred and the caller should retry next time. If rocm-smi is not installed (ENOENT),
    /// delegates to <see cref="ProbeHipInfoGpuCount"/> as a fallback before returning.
    /// </summary>
    private static (int Count, bool Permanent) ProbeRocmGpuCount()
    {
        const int BudgetMs = 5000;
        Stopwatch sw = Stopwatch.StartNew();
        Process p = null;
        Task<string> stdoutTask = null;
        Task stderrTask = null;
        bool definitive = false;
        try
        {
            ProcessStartInfo psi = new("rocm-smi", "--showid --csv")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            // Catch process-launch failures separately to distinguish "not installed" (permanent)
            // from other launch errors like permission denied or transient env issues (transient).
            // Win32Exception with NativeErrorCode 2 = ENOENT/ERROR_FILE_NOT_FOUND = not installed.
            try { p = Process.Start(psi); }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 2) { return ProbeHipInfoGpuCount(); }  // rocm-smi absent — try hipInfo fallback
            catch { return (0, false); }                                                                  // other launch error — transient
            if (p is null)
            {
                return (0, true);
            }
            // Drain stdout and stderr concurrently to prevent pipe buffer deadlocks.
            // Each wait uses the remaining fraction of the overall 5s budget.
            stdoutTask = p.StandardOutput.ReadToEndAsync();
            stderrTask = p.StandardError.ReadToEndAsync();
            int ioRemaining = BudgetMs - (int)sw.ElapsedMilliseconds;
            if (ioRemaining <= 0 || !Task.WhenAll(stdoutTask, stderrTask).Wait(ioRemaining))
            {
                return (0, false); // transient timeout — finally kills and observes tasks
            }
            int exitRemaining = BudgetMs - (int)sw.ElapsedMilliseconds;
            if (exitRemaining <= 0 || !p.WaitForExit(exitRemaining))
            {
                return (0, false); // transient timeout — finally kills
            }
            if (p.ExitCode != 0)
            {
                return (0, false); // unexpected exit code — treat as transient
            }
            int count = 0;
            bool firstLine = true;
            foreach (string line in stdoutTask.Result.Split('\n'))
            {
                if (firstLine) { firstLine = false; continue; } // skip header
                if (!string.IsNullOrWhiteSpace(line))
                {
                    count++;
                }
            }
            definitive = true;
            return (count, true); // clean result (including 0 GPUs) — cache permanently
        }
        catch
        {
            return (0, false); // unexpected exception — treat as transient
        }
        finally
        {
            if (!definitive && p is not null)
            {
                // Ensure the process is terminated on every non-success path, including exceptions.
                // Disposing Process does not kill the child — explicit kill is required.
                KillProcess(p);
                // Observe in-flight read tasks so their exceptions don't go unobserved.
                try { Task.WhenAll(stdoutTask ?? Task.CompletedTask, stderrTask ?? Task.CompletedTask).Wait(1000); } catch { }
            }
            p?.Dispose();
        }
    }

    /// <summary>
    /// On Windows, attempts to locate hipInfo.exe alongside the ComfyUI Python executable.
    /// hipInfo.exe ships with the AMD HIP SDK and is placed in the same Scripts folder as python.exe.
    /// Uses NetworkBackendUtils.ConfigurePythonExeFor (the same logic SwarmUI uses) to resolve
    /// the Python executable path, then checks for hipInfo.exe next to it.
    /// Falls back to a plain "hipInfo" PATH lookup if not found.
    /// </summary>
    private static string FindHipInfoPath()
    {
        if (!OperatingSystem.IsWindows())
        {
            return "hipInfo"; // Linux/macOS: rely on PATH
        }
        foreach (var backendData in Program.Backends.AllBackends.Values)
        {
            if (backendData?.AbstractBackend is not ComfyUISelfStartBackend backend)
            {
                continue;
            }
            string script = backend.Settings?.StartScript;
            if (string.IsNullOrEmpty(script))
            {
                continue;
            }
            try
            {
                // Let SwarmUI's own resolver find python.exe — hipInfo.exe sits next to it.
                ProcessStartInfo probe = new() { FileName = "python" };
                NetworkBackendUtils.ConfigurePythonExeFor(script, "hipInfo-finder", probe, out _, out _);
                string pythonDir = Path.GetDirectoryName(probe.FileName);
                if (!string.IsNullOrEmpty(pythonDir))
                {
                    string hipInfoPath = Path.Combine(pythonDir, "hipInfo.exe");
                    if (File.Exists(hipInfoPath))
                    {
                        return hipInfoPath;
                    }
                }
            }
            catch
            {
                // ignore — try next backend or fall back to PATH
            }
        }
        return "hipInfo"; // fall back to PATH
    }

    /// <summary>
    /// Fallback GPU probe using hipInfo.exe, which ships with the AMD HIP SDK for Windows.
    /// Run with no arguments; counts output lines starting with "device#", one per GPU.
    /// Example output line: "device#                           0"
    /// Returns (count, permanent) using the same semantics as <see cref="ProbeRocmGpuCount"/>.
    /// </summary>
    private static (int Count, bool Permanent) ProbeHipInfoGpuCount()
    {
        const int BudgetMs = 5000;
        Stopwatch sw = Stopwatch.StartNew();
        Process p = null;
        Task<string> stdoutTask = null;
        Task stderrTask = null;
        bool definitive = false;
        try
        {
            string hipInfoExe = FindHipInfoPath();
            ProcessStartInfo psi = new(hipInfoExe)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            try { p = Process.Start(psi); }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 2) { return (0, true); }  // hipInfo not installed — permanent
            catch { return (0, false); }                                                      // other launch error — transient
            if (p is null)
            {
                return (0, true);
            }
            stdoutTask = p.StandardOutput.ReadToEndAsync();
            stderrTask = p.StandardError.ReadToEndAsync();
            int ioRemaining = BudgetMs - (int)sw.ElapsedMilliseconds;
            if (ioRemaining <= 0 || !Task.WhenAll(stdoutTask, stderrTask).Wait(ioRemaining))
            {
                return (0, false); // transient timeout
            }
            int exitRemaining = BudgetMs - (int)sw.ElapsedMilliseconds;
            if (exitRemaining <= 0 || !p.WaitForExit(exitRemaining))
            {
                return (0, false); // transient timeout
            }
            if (p.ExitCode != 0)
            {
                return (0, false); // unexpected exit code — transient
            }
            int count = 0;
            foreach (string line in stdoutTask.Result.Split('\n'))
            {
                if (line.TrimStart().StartsWith("device#", StringComparison.OrdinalIgnoreCase))
                {
                    count++;
                }
            }
            definitive = true;
            return (count, true);
        }
        catch
        {
            return (0, false);
        }
        finally
        {
            if (!definitive && p is not null)
            {
                KillProcess(p);
                try { Task.WhenAll(stdoutTask ?? Task.CompletedTask, stderrTask ?? Task.CompletedTask).Wait(1000); } catch { }
            }
            p?.Dispose();
        }
    }

    /// <summary>
    /// Attempts to detect AMD GPU VRAM in GiB using hipInfo.exe (Windows HIP SDK) or rocm-smi (Linux).
    /// Returns null if AMD tools are unavailable or detection fails.
    /// Result is cached after successful detection; transient failures apply a 60s backoff.
    /// </summary>
    public static double? DetectAmdVramGiB()
    {
        lock (_rocmProbeLock)
        {
            if (_amdVramCache.HasValue)
            {
                return _amdVramCache.Value;
            }
            if (_amdVramRetryAfter != 0 && Environment.TickCount64 < _amdVramRetryAfter)
            {
                return null; // backoff active
            }

            double? result = OperatingSystem.IsWindows()
                ? ProbeHipInfoVramGiB()
                : ProbeRocmSmiVramGiB();

            if (result.HasValue)
            {
                _amdVramCache = result;
            }
            else
            {
                _amdVramRetryAfter = Environment.TickCount64 + 60_000; // retry in 60s
            }
            return result;
        }
    }

    /// <summary>
    /// Windows: queries hipInfo.exe for total GPU memory.
    /// Parses lines of the form "memInfo.total: 19.98 GB" or "totalGlobalMem: 19.98 GB".
    /// Returns the largest value found across all devices, or null on failure.
    /// </summary>
    private static double? ProbeHipInfoVramGiB()
    {
        const int BudgetMs = 5000;
        Stopwatch sw = Stopwatch.StartNew();
        Process p = null;
        Task<string> stdoutTask = null;
        Task stderrTask = null;
        bool definitive = false;
        try
        {
            string hipInfoExe = FindHipInfoPath();
            ProcessStartInfo psi = new(hipInfoExe)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            try { p = Process.Start(psi); }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 2) { return null; } // hipInfo not installed — permanent
            catch { return null; }                                                      // other launch error — transient
            if (p is null)
            {
                return null;
            }
            // Drain stdout and stderr concurrently to prevent pipe buffer deadlocks.
            stdoutTask = p.StandardOutput.ReadToEndAsync();
            stderrTask = p.StandardError.ReadToEndAsync();
            int ioRemaining = BudgetMs - (int)sw.ElapsedMilliseconds;
            if (ioRemaining <= 0 || !Task.WhenAll(stdoutTask, stderrTask).Wait(ioRemaining))
            {
                return null; // transient timeout
            }
            int exitRemaining = BudgetMs - (int)sw.ElapsedMilliseconds;
            if (exitRemaining <= 0 || !p.WaitForExit(exitRemaining))
            {
                return null; // transient timeout
            }
            if (p.ExitCode != 0)
            {
                return null;
            }
            double maxVram = 0;
            foreach (string line in stdoutTask.Result.Split('\n'))
            {
                string trimmed = line.Trim();
                if (!trimmed.StartsWith("memInfo.total:", StringComparison.OrdinalIgnoreCase) &&
                    !trimmed.StartsWith("totalGlobalMem:", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                string[] parts = trimmed.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                for (int i = 0; i < parts.Length; i++)
                {
                    if (parts[i].Equals("GB", StringComparison.OrdinalIgnoreCase) && i > 0)
                    {
                        string numberStr = parts[i - 1].TrimEnd(',', ':', ';');
                        if (double.TryParse(numberStr, System.Globalization.NumberStyles.Any,
                            System.Globalization.CultureInfo.InvariantCulture, out double gib) && gib > maxVram)
                        {
                            maxVram = gib;
                        }
                        break;
                    }
                }
            }
            definitive = true;
            return maxVram > 0 ? maxVram : null;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (!definitive && p is not null)
            {
                KillProcess(p);
                try { Task.WhenAll(stdoutTask ?? Task.CompletedTask, stderrTask ?? Task.CompletedTask).Wait(1000); } catch { }
            }
            p?.Dispose();
        }
    }

    /// <summary>
    /// Linux: queries rocm-smi for total VRAM across all AMD GPUs.
    /// Returns the largest value found, or null if rocm-smi is unavailable or the probe fails.
    /// </summary>
    private static double? ProbeRocmSmiVramGiB()
    {
        const int BudgetMs = 5000;
        Stopwatch sw = Stopwatch.StartNew();
        Process p = null;
        Task<string> stdoutTask = null;
        Task stderrTask = null;
        bool definitive = false;
        try
        {
            ProcessStartInfo psi = new("rocm-smi", "--showmeminfo vram --csv")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            try { p = Process.Start(psi); }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 2) { return null; } // rocm-smi not installed — permanent
            catch { return null; }
            if (p is null)
            {
                return null;
            }
            stdoutTask = p.StandardOutput.ReadToEndAsync();
            stderrTask = p.StandardError.ReadToEndAsync();
            int ioRemaining = BudgetMs - (int)sw.ElapsedMilliseconds;
            if (ioRemaining <= 0 || !Task.WhenAll(stdoutTask, stderrTask).Wait(ioRemaining))
            {
                return null;
            }
            int exitRemaining = BudgetMs - (int)sw.ElapsedMilliseconds;
            if (exitRemaining <= 0 || !p.WaitForExit(exitRemaining))
            {
                return null;
            }
            if (p.ExitCode != 0)
            {
                return null;
            }
            double maxVram = 0;
            bool firstLine = true;
            foreach (string line in stdoutTask.Result.Split('\n'))
            {
                if (firstLine) { firstLine = false; continue; } // skip header
                string[] parts = line.Split(',');
                if (parts.Length >= 2 && long.TryParse(parts[1].Trim(), out long bytes))
                {
                    double gib = bytes / (1024.0 * 1024.0 * 1024.0);
                    if (gib > maxVram)
                    {
                        maxVram = gib;
                    }
                }
            }
            definitive = true;
            return maxVram > 0 ? maxVram : null;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (!definitive && p is not null)
            {
                KillProcess(p);
                try { Task.WhenAll(stdoutTask ?? Task.CompletedTask, stderrTask ?? Task.CompletedTask).Wait(1000); } catch { }
            }
            p?.Dispose();
        }
    }

    /// <summary>
    /// Kills a process safely, ignoring errors if it has already exited.
    /// Uses a bounded wait after kill to avoid blocking indefinitely on processes
    /// stuck in uninterruptible sleep.
    /// </summary>
    private static void KillProcess(Process p)
    {
        try
        {
            if (!p.HasExited)
            {
                p.Kill(entireProcessTree: true);
                p.WaitForExit(2000); // bounded — process may linger in uninterruptible sleep
            }
        }
        catch
        {
            // ignore — process may have exited between HasExited check and Kill
        }
    }

    /// <summary>
    /// Local replica of SeedVR2's python get_device_list() behavior (memory_manager.get_device_list).
    /// Detects NVIDIA GPUs (via nvidia-smi), or AMD ROCm GPUs (via rocm-smi) when no NVIDIA GPUs are present,
    /// or Apple MPS on macOS. Mixed NVIDIA+AMD systems will only list NVIDIA devices.
    /// </summary>
    public static List<string> BuildLocalSeedVR2DeviceList()
    {
        List<string> devs = [];
        bool hasCuda = false;
        bool hasMps = false;

        // CUDA: enumerate NVIDIA GPUs
        try
        {
            NvidiaUtil.NvidiaInfo[] gpus = NvidiaUtil.QueryNvidia();
            if (gpus is not null && gpus.Length > 0)
            {
                hasCuda = true;
                for (int i = 0; i < gpus.Length; i++)
                {
                    devs.Add($"cuda:{i}");
                }
            }
        }
        catch
        {
            // ignore
        }

        // ROCm: enumerate AMD GPUs (exposed as cuda:X in PyTorch)
        // Only check if no NVIDIA GPUs were found (mixed setups are extremely rare)
        if (!hasCuda)
        {
            int rocmCount = CountRocmGpus();
            if (rocmCount > 0)
            {
                hasCuda = true;
                for (int i = 0; i < rocmCount; i++)
                {
                    devs.Add($"cuda:{i}");
                }
            }
        }

        // MPS: best-effort detection (python checks torch.backends.mps.is_available()).
        // SwarmUI doesn't have torch, so we approximate: macOS => potentially mps.
        // This only affects the optional "cpu exclusion" behavior when MPS-only.
        try
        {
            if (OperatingSystem.IsMacOS())
            {
                hasMps = true;
                devs.Add("mps");
            }
        }
        catch
        {
            // ignore
        }

        List<string> result = [];
        result.Add("none");
        // Mirror python logic: include cpu only if (has_cuda OR not has_mps)
        if (hasCuda || !hasMps)
        {
            result.Add("cpu");
        }
        result.AddRange(devs);
        return result.Count > 0 ? result : [];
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

    /// <summary>Back-compat wrapper for old call sites.</summary>
    public static string ResolveSeedVR2VAEOffloadDevice(WorkflowGenerator g, T2IRegisteredParam<string> offloadParam, bool tiledVAE, bool cacheModel)
    {
        // VAE caching requires offload_device != none.
        return ResolveSeedVR2OffloadDevice(g, offloadParam, requireNotNone: cacheModel, requireNotNoneReason: "'SeedVR2 Cache Model'");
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


