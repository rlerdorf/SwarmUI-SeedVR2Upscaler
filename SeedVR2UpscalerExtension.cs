using System.Collections.Concurrent;
using System.IO;
using System.Runtime.CompilerServices;
using System.Linq;
using System.Text.RegularExpressions;
using FreneticUtilities.FreneticExtensions;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;
using SwarmUI.Builtin_ComfyUIBackend;
using SwarmUI.Core;
using SwarmUI.Media;
using SwarmUI.Text2Image;
using ImageMagick;
using SwarmUI.Utils;
using Image = SwarmUI.Utils.Image;

namespace SeedVR2Upscaler;

/// <summary>Extension for SeedVR2 video/image upscaling integration.</summary>
public class SeedVR2UpscalerExtension : Extension
{
    /// <summary>Registered parameter for SeedVR2 model / preset selection.</summary>
    public static T2IRegisteredParam<string> SeedVR2Model;

    /// <summary>Registered parameter for SeedVR2 upscale factor (applied after the normal workflow output).</summary>
    public static T2IRegisteredParam<double> SeedVR2UpscaleBy;

    /// <summary>Registered parameter for SeedVR2 target resolution (shortest edge).</summary>
    public static T2IRegisteredParam<int> SeedVR2Resolution;

    /// <summary>Registered parameter for SeedVR2 block swap count.</summary>
    public static T2IRegisteredParam<int> SeedVR2BlockSwap;

    /// <summary>Registered parameter for SeedVR2 color correction method.</summary>
    public static T2IRegisteredParam<string> SeedVR2ColorCorrection;

    /// <summary>Registered parameter for SeedVR2 2-step mode (downscale before upscale).</summary>
    public static T2IRegisteredParam<bool> SeedVR2TwoStepMode;

    /// <summary>Registered parameter for SeedVR2 pre-downscale factor.</summary>
    public static T2IRegisteredParam<double> SeedVR2PreDownscale;

    /// <summary>Registered parameter for SeedVR2 tiled VAE mode.</summary>
    public static T2IRegisteredParam<bool> SeedVR2TiledVAE;

    /// <summary>Registered parameter for SeedVR2 latent noise scale.</summary>
    public static T2IRegisteredParam<double> SeedVR2LatentNoiseScale;

    /// <summary>Registered parameter for SeedVR2 input noise scale.</summary>
    public static T2IRegisteredParam<double> SeedVR2InputNoiseScale;

    /// <summary>Registered parameter for SeedVR2 model caching.</summary>
    public static T2IRegisteredParam<bool> SeedVR2CacheModel;

    /// <summary>Registered parameter for SeedVR2 VAE offload device (required when model caching is enabled).</summary>
    public static T2IRegisteredParam<string> SeedVR2VAEOffloadDevice;

    /// <summary>Registered parameter for SeedVR2 DiT attention backend selection.</summary>
    public static T2IRegisteredParam<string> SeedVR2AttentionMode;

    /// <summary>Registered parameter for SeedVR2 video batch size.</summary>
    public static T2IRegisteredParam<int> SeedVR2VideoBatchSize;

    /// <summary>Registered parameter for SeedVR2 temporal overlap for video.</summary>
    public static T2IRegisteredParam<int> SeedVR2TemporalOverlap;

    /// <summary>Registered parameter for SeedVR2 uniform batch size mode.</summary>
    public static T2IRegisteredParam<bool> SeedVR2UniformBatchSize;

    /// <summary>Registered parameter for SeedVR2 image tile size (applies to both width and height).</summary>
    public static T2IRegisteredParam<int> SeedVR2ImageTileSize;

    /// <summary>Registered parameter for SeedVR2 image tile mask blur.</summary>
    public static T2IRegisteredParam<int> SeedVR2ImageMaskBlur;

    /// <summary>Registered parameter for SeedVR2 image tile overlap.</summary>
    public static T2IRegisteredParam<int> SeedVR2ImageTileOverlap;

    /// <summary>Registered parameter for SeedVR2 image tile upscale resolution.</summary>
    public static T2IRegisteredParam<int> SeedVR2ImageTileUpscaleResolution;

    /// <summary>Registered parameter for SeedVR2 image tiling strategy.</summary>
    public static T2IRegisteredParam<string> SeedVR2ImageTilingStrategy;

    /// <summary>Registered parameter for SeedVR2 image anti-aliasing strength.</summary>
    public static T2IRegisteredParam<double> SeedVR2ImageAntiAliasingStrength;

    /// <summary>Registered parameter for SeedVR2 image blending method.</summary>
    public static T2IRegisteredParam<string> SeedVR2ImageBlendingMethod;

    /// <summary>Registered parameter for enabling torch.compile() on the DiT model.</summary>
    public static T2IRegisteredParam<bool> SeedVR2TorchCompile;

    /// <summary>Internal marker parameter indicating the image-upscaler subgroup is enabled.</summary>
    public static T2IRegisteredParam<bool> SeedVR2UseImageUpscalerNode;

    /// <summary>Registered parameter for upscaling an existing video. Requests give this as a path or data URL,
    /// <see cref="PrepareFileUpscaleInput"/> then replaces that with the loaded <see cref="MediaFile"/>.</summary>
    public static T2IRegisteredParam<string> SeedVR2VideoFile;

    /// <summary>Registered parameter for upscaling an existing image. Requests give this as a path or data URL,
    /// <see cref="PrepareFileUpscaleInput"/> then replaces that with the loaded <see cref="MediaFile"/>.</summary>
    public static T2IRegisteredParam<string> SeedVR2ImageFile;

    /// <summary>Registered parameter for which pipeline stage SeedVR2 upscaling runs at in multi-stage (T2I→I2V) workflows.</summary>
    public static T2IRegisteredParam<string> SeedVR2UpscaleStage;

    /// <summary>Registered parameter for which EXIF tags of an existing image are copied to its upscale.</summary>
    public static T2IRegisteredParam<string> SeedVR2SourceExifMode;

    /// <summary>Parameter group for SeedVR2 settings.</summary>
    public static T2IParamGroup SeedVR2Group;

    /// <summary>Subgroup for optional SeedVR2 image-upscaler node settings.</summary>
    public static T2IParamGroup SeedVR2ImageUpscalerGroup;

    /// <summary>Model filename mapping from UI selection to actual model files.</summary>
    public static readonly Dictionary<string, string> DiTModelMap = new()
    {
        ["seedvr2-3b-q4"] = "seedvr2_ema_3b-Q4_K_M.gguf",
        ["seedvr2-3b-q8"] = "seedvr2_ema_3b-Q8_0.gguf",
        ["seedvr2-3b-fp8"] = "seedvr2_ema_3b_fp8_e4m3fn.safetensors",
        ["seedvr2-3b-fp16"] = "seedvr2_ema_3b_fp16.safetensors",
        ["seedvr2-7b-q4"] = "seedvr2_ema_7b-Q4_K_M.gguf",
        ["seedvr2-7b-fp8"] = "seedvr2_ema_7b_fp8_e4m3fn_mixed_block35_fp16.safetensors",
        ["seedvr2-7b-fp16"] = "seedvr2_ema_7b_fp16.safetensors",
        ["seedvr2-7b-sharp-q4"] = "seedvr2_ema_7b_sharp-Q4_K_M.gguf",
        ["seedvr2-7b-sharp-fp8"] = "seedvr2_ema_7b_sharp_fp8_e4m3fn_mixed_block35_fp16.safetensors",
        ["seedvr2-7b-sharp-fp16"] = "seedvr2_ema_7b_sharp_fp16.safetensors",
    };

    /// <summary>Quality preset configurations: (modelKey, blockSwap, tiledVAE).</summary>
    public static readonly Dictionary<string, (string ModelKey, int BlockSwap, bool TiledVAE)> QualityPresets = new()
    {
        ["seedvr2-preset-fast"] = ("seedvr2-3b-q4", 20, true),
        ["seedvr2-preset-balanced"] = ("seedvr2-3b-fp8", 12, false),
        ["seedvr2-preset-quality"] = ("seedvr2-7b-fp8", 16, true),
        ["seedvr2-preset-max"] = ("seedvr2-7b-sharp-fp16", 0, false),
    };

    /// <summary>Supported model file extensions for discovery.</summary>
    private static readonly string[] SupportedModelExtensions = [".safetensors", ".gguf"];

    /// <summary>Temporary storage for source EXIF profiles, keyed by <see cref="GetPendingKey"/>. Avoids serialization into image metadata.</summary>
    private static readonly ConcurrentDictionary<string, (byte[] Exif, long ExpiresAt)> PendingSourceExif = new();

    /// <summary>Temporary storage for a source image's global CIELAB statistics, used to re-harmonize tiled
    /// SeedVR2 upscales (which have per-tile color correction disabled - see
    /// <see cref="SeedVR2ImageUpscaler.CreateNode"/>) with a single global correction pass in
    /// <see cref="HandleSeedVR2PostGeneration"/>. Keyed by "{userId}:{requestId}" rather than the bare
    /// request ID, since <see cref="User.GetNextRequestId"/> is a per-user counter and bare IDs collide
    /// across different users.</summary>
    private static readonly ConcurrentDictionary<string, (SeedVR2ColorMatch.LabStats Stats, long ExpiresAt)> PendingColorMatch = new();

    /// <summary>How long a <see cref="PendingColorMatch"/> or <see cref="PendingSourceExif"/> entry stays valid before being
    /// treated as abandoned (eg a request that errored before its PostBatchEvent fired), in milliseconds.</summary>
    private const long PendingEntryTimeoutMs = 30 * 60 * 1000;

    /// <summary>How long <see cref="WaitForSavedFile"/> waits for core to write an output to disk, in milliseconds.</summary>
    private const long SavedFileTimeoutMs = 5000;

    /// <summary>Tracks workflow generators where the pre-video image upscale (priority 6) actually ran, so priority 15 can skip.</summary>
    private static readonly ConditionalWeakTable<WorkflowGenerator, object> PreVideoUpscaleRan = new();

    /// <summary>Tracks workflow generators that <see cref="IsNativeSeedVREnabled"/> already logged its warning for, as it's checked at priority 6 and again at 15.</summary>
    private static readonly ConditionalWeakTable<WorkflowGenerator, object> NativeSeedVRWarned = new();

    /// <summary>Builds the <see cref="PendingColorMatch"/> and <see cref="PendingSourceExif"/> key for a given input, or null if it has no user session.</summary>
    /// <param name="input">The user input to key on.</param>
    private static string GetPendingKey(T2IParamInput input)
    {
        string userId = input?.SourceSession?.User?.UserID;
        return userId is null ? null : $"{userId}:{input.UserRequestId}";
    }

    /// <summary>Drops abandoned entries from a pending-data map, eg from generations that errored before PostBatchEvent fired.</summary>
    /// <param name="pending">The map to prune, either <see cref="PendingColorMatch"/> or <see cref="PendingSourceExif"/>.</param>
    /// <param name="label">Name of the map's feature, for logging.</param>
    private static void PruneStalePending<T>(ConcurrentDictionary<string, (T Data, long ExpiresAt)> pending, string label)
    {
        long now = Environment.TickCount64;
        foreach (KeyValuePair<string, (T Data, long ExpiresAt)> entry in pending)
        {
            if (entry.Value.ExpiresAt < now)
            {
                pending.TryRemove(entry.Key, out _);
                Logs.Debug($"SeedVR2 {label}: Pruned stale entry {entry.Key}");
            }
        }
    }

    /// <summary>Gets the SwarmUI model directory path for SeedVR2 models.</summary>
    public static string GetSeedVR2ModelDirectory()
    {
        return Path.Combine(Program.ServerSettings.Paths.ActualModelRoot, "seedvr2");
    }

    /// <summary>Scans the seedvr2 model directory and adds any new model files to DiTModelMap.</summary>
    public static void ScanForDiscoveredModels()
    {
        string modelDir = GetSeedVR2ModelDirectory();

        if (!Directory.Exists(modelDir))
        {
            Directory.CreateDirectory(modelDir);
            Logs.Info($"SeedVR2: Created model directory at {modelDir}");
            return;
        }

        HashSet<string> knownFiles = new(DiTModelMap.Values, StringComparer.OrdinalIgnoreCase);
        var discoveredCount = 0;

        foreach (string file in Directory.GetFiles(modelDir))
        {
            string fileName = Path.GetFileName(file);

            if (!SupportedModelExtensions.Contains(Path.GetExtension(file).ToLowerInvariant()) || knownFiles.Contains(fileName))
            {
                continue;
            }

            // Use filename as both key and value for discovered models
            DiTModelMap[fileName] = fileName;
            discoveredCount++;
        }

        if (discoveredCount > 0)
        {
            Logs.Info($"SeedVR2: Discovered {discoveredCount} additional model(s) in {modelDir}");
        }
    }

    /// <summary>Gets the list of model dropdown values, including discovered models.</summary>
    public static List<string> GetModelDropdownValues()
    {
        List<string> values =
        [
            // Presets (auto-configure settings)
            "seedvr2-auto///Auto (VRAM-based)",
            "seedvr2-preset-fast///Preset: Fast (3B Q4)",
            "seedvr2-preset-balanced///Preset: Balanced (3B FP8)",
            "seedvr2-preset-quality///Preset: Quality (7B FP8)",
            "seedvr2-preset-max///Preset: Max Quality (7B Sharp FP16)",
            // 3B Models - Faster, lower VRAM
            "seedvr2-3b-fp16///3B FP16 (Best quality, ~16GB)",
            "seedvr2-3b-fp8///3B FP8 (Good quality, ~12GB)",
            "seedvr2-3b-q8///3B GGUF Q8 (Good quality, ~10GB)",
            "seedvr2-3b-q4///3B GGUF Q4 (Acceptable quality, ~8GB)",
            // 7B Models - Higher quality, higher VRAM
            "seedvr2-7b-fp16///7B FP16 (Best quality, ~28GB)",
            "seedvr2-7b-fp8///7B FP8 Mixed (Good quality, ~20GB)",
            "seedvr2-7b-q4///7B GGUF Q4 (Acceptable quality, ~12GB)",
            // 7B Sharp Models - Enhanced detail
            "seedvr2-7b-sharp-fp16///7B Sharp FP16 (Best detail, ~28GB)",
            "seedvr2-7b-sharp-fp8///7B Sharp FP8 Mixed (Good detail, ~20GB)",
            "seedvr2-7b-sharp-q4///7B Sharp GGUF Q4 (Acceptable detail, ~12GB)",
        ];

        // Add discovered models (where key == value, meaning user-added files)
        HashSet<string> staticKeys = new(values.Select(v => v.Before("///")));
        foreach (var kvp in DiTModelMap.Where(kvp => kvp.Key == kvp.Value && !staticKeys.Contains(kvp.Key)))
        {
            string displayName = Path.GetFileNameWithoutExtension(kvp.Key);
            values.Add($"{kvp.Key}///{displayName} (User Model)");
        }

        return values;
    }

    /// <summary>How many different seeds the SeedVR2 nodes can run, ie the highest is one less. Their limit is 2^32-1, but they also seed with
    /// 'seed + 1,000,000' internally (for the VAE), which must not exceed that limit either.</summary>
    private const long NodeSeedCount = (1L << 32) - 1_000_000;

    /// <summary>Gets the user's seed for use in a SeedVR2 node. SwarmUI allows any 64-bit seed, so ones that are too large for the nodes are wrapped around.</summary>
    private static long GetNodeSeed(WorkflowGenerator g)
    {
        long seed = g.UserInput.Get(T2IParamTypes.Seed, 42) % NodeSeedCount;
        return seed < 0 ? seed + NodeSeedCount : seed;
    }

    /// <summary>Resolves a model key to the actual model filename.</summary>
    public static string ResolveModelFilename(string modelKey)
    {
        return DiTModelMap.TryGetValue(modelKey, out string ditModel) ? ditModel : modelKey;
    }

    /// <summary>Returns true if a model file is a 7B model, false if it's a 3B one. Same check as in the ComfyUI node (case-sensitive too), so for
    /// user-added files this is always the size that the node loads the file as.</summary>
    /// <param name="modelFilename">The actual filename, from <see cref="ResolveModelFilename"/>.</param>
    private static bool Is7BModel(string modelFilename)
    {
        return modelFilename.Contains("7b");
    }

    /// <inheritdoc/>
    public override void OnPreInit()
    {
        Logs.Info("SeedVR2 Upscaler Extension loading...");
    }

    /// <inheritdoc/>
    public override void OnInit()
    {
        // Register feature mapping for node detection
        ComfyUIBackendExtension.NodeToFeatureMap["SeedVR2VideoUpscaler"] = "seedvr2_upscaler";
        ComfyUIBackendExtension.NodeToFeatureMap["SeedVR2ImageUpscaler"] = "seedvr2_image_upscaler";
        ComfyUIBackendExtension.NodeToFeatureMap["SeedVR2LoadDiTModel"] = "seedvr2_upscaler";
        ComfyUIBackendExtension.NodeToFeatureMap["SeedVR2LoadVAEModel"] = "seedvr2_upscaler";
        ComfyUIBackendExtension.NodeToFeatureMap["SeedVR2TorchCompileSettings"] = "seedvr2_upscaler";

        // Register KJNodes feature for VRAM cleanup support
        ComfyUIBackendExtension.NodeToFeatureMap["VRAM_Debug"] = "kjnodes";

        // Register "seedvr2" folder path so ComfyUI can find models in SwarmUI's model directory
        if (!ComfyUISelfStartBackend.FoldersToForwardInComfyPath.Contains("seedvr2"))
        {
            ComfyUISelfStartBackend.FoldersToForwardInComfyPath.Add("seedvr2");
        }

        ScanForDiscoveredModels();

        // Register installable feature for the SeedVR2 ComfyUI node
        InstallableFeatures.RegisterInstallableFeature(new("SeedVR2 Video Upscaler", "seedvr2_upscaler", "https://github.com/numz/ComfyUI-SeedVR2_VideoUpscaler", "numz", "This will install the SeedVR2 Video Upscaler ComfyUI node by numz.\nDo you wish to install?"));
        InstallableFeatures.RegisterInstallableFeature(new("SeedVR2 Image Upscaler", "seedvr2_image_upscaler", "https://github.com/jtreminio/ComfyUI-SeedVR2_ImageUpscaler", "jtreminio", "This will install the SeedVR2 Image Upscaler ComfyUI node by jtreminio.\nDo you wish to install?"));

        // Add the JS file for the install button
        ScriptFiles.Add("assets/seedvr2_install.js");

        SeedVR2Group = new("SeedVR2 Upscaler", Toggles: true, Open: false, IsAdvanced: false,
            Description: "Implements <a class=\"translate\" href=\"https://github.com/numz/ComfyUI-SeedVR2_VideoUpscaler\">https://github.com/numz/ComfyUI-SeedVR2_VideoUpscaler</a>\n" +
            "IMAGE UPSCALING: Enable this group and set 'SeedVR2 Upscale By' to your desired scale.\n" +
            "VIDEO GENERATION: Video mode uses the video-specific SeedVR2 options (batch size, overlap, etc.) and routes to the video upscaler node.\n" +
            "EXISTING MEDIA: Select an image/video in history and click 'SeedVR2 Upscale'.");

        SeedVR2ImageUpscalerGroup = new("SeedVR2 Image Upscaler Node", Toggles: true, Open: false, IsAdvanced: true, Parent: SeedVR2Group,
            Description: "Image-specific SeedVR2 upscaling with tiling.\nThis is SLOWER but allows you to generate images larger than you normally can.");

        SeedVR2UseImageUpscalerNode = T2IParamTypes.Register<bool>(new(
            "SeedVR2 Use Image Upscaler Node",
            "Internal marker for the SeedVR2 Image Upscaler subgroup toggle state.",
            "true",
            FeatureFlag: "seedvr2_image_upscaler",
            Group: SeedVR2ImageUpscalerGroup,
            VisibleNormally: false,
            HideFromMetadata: true,
            DoNotPreview: true,
            OrderPriority: 0
        ));

        SeedVR2Model = T2IParamTypes.Register<string>(new(
            "SeedVR2 Preset Model",
            "Which SeedVR2 model to use.\n" +
            "Presets auto-configure Block Swap and Tiled VAE for typical VRAM constraints.\n" +
            "Auto detects your GPU VRAM and selects an appropriate configuration.\n" +
            "Individual models let you choose exactly which model file to use.\n" +
            "User models can be added to Models/seedvr2/ and will appear automatically.",
            "seedvr2-auto",
            GetValues: _ => GetModelDropdownValues(),
            Group: SeedVR2Group,
            OrderPriority: 0
        ));

        SeedVR2UpscaleBy = T2IParamTypes.Register<double>(new(
            "SeedVR2 Upscale By",
            "How much to upscale the final decoded image by before/while running SeedVR2.\n" +
            "1.0 keeps the same size (detail enhancement pass).\n" +
            "The slider UI is capped at 4.0, but you can type a higher value if desired.\n" +
            "Ignored if 'SeedVR2 Resolution' is set.",
            "1",
            IgnoreIf: "1",
            Min: 1, Max: 16, ViewMax: 4, Step: 0.25,
            ViewType: ParamViewType.SLIDER,
            Group: SeedVR2Group,
            OrderPriority: 1
        ));

        SeedVR2Resolution = T2IParamTypes.Register<int>(new(
            "SeedVR2 Resolution",
            "Target resolution for the shortest edge of the output image.\n" +
            "Set to 0 to use 'Upscale By' factor instead.\n" +
            "Example: 1080 will upscale so the shortest edge is 1080 pixels.",
            "0",
            IgnoreIf: "0",
            Min: 0, Max: 8192, ViewMax: 4096, Step: 8,
            ViewType: ParamViewType.SLIDER,
            Toggleable: true,
            Group: SeedVR2Group,
            OrderPriority: 1.5
        ));

        SeedVR2BlockSwap = T2IParamTypes.Register<int>(new(
            "SeedVR2 Block Swap",
            "Number of transformer blocks to swap to CPU for VRAM optimization.\n0 = disabled, higher = more VRAM savings but slower.\n3B model max: 32, 7B model max: 36.\nNote: Presets auto-configure this value.",
            "0", Min: 0, Max: 36, Step: 1,
            Toggleable: true, IsAdvanced: true,
            FeatureFlag: "seedvr2_upscaler",
            Group: SeedVR2Group,
            OrderPriority: 2
        ));

        SeedVR2ColorCorrection = T2IParamTypes.Register<string>(new(
            "SeedVR2 Color Correction",
            "Color correction method for SeedVR2 upscaling.\nNone uses SeedVR2's native output. Other options adjust colors to match the original image.\n" +
            "Note: when the tiled image upscaler subgroup is enabled, per-tile correction is disabled (it causes\n" +
            "discolored seams at tile boundaries) and any non-'none' value instead applies one global CIELAB\n" +
            "chroma match against the source after upscaling. This only applies to existing-image upscales;\n" +
            "in-generation upscales have no source reference available and get no correction.",
            "lab",
            GetValues: _ => ["none", "lab", "wavelet", "wavelet_adaptive", "hsv", "adain"],
            Toggleable: true, IsAdvanced: true,
            FeatureFlag: "seedvr2_upscaler",
            Group: SeedVR2Group,
            OrderPriority: 3
        ));

        SeedVR2TwoStepMode = T2IParamTypes.Register<bool>(new(
            "SeedVR2 2-Step Mode",
            "Enable 2-step upscaling: downscales the image first, then upscales with SeedVR2.\nThis can reduce artifacts by giving SeedVR2 a cleaner input to work with.",
            "true",
            IsAdvanced: true,
            FeatureFlag: "seedvr2_upscaler",
            Group: SeedVR2Group,
            OrderPriority: 4
        ));

        SeedVR2PreDownscale = T2IParamTypes.Register<double>(new(
            "SeedVR2 2-Step Pre-Downscale",
            "Factor to downscale the image before SeedVR2 upscaling (when 2-step mode is enabled).\n0.5 means halve the resolution before upscaling.",
            "0.5", Min: 0.25, Max: 0.9, Step: 0.05,
            Toggleable: true, IsAdvanced: true,
            FeatureFlag: "seedvr2_upscaler",
            Group: SeedVR2Group,
            OrderPriority: 5
        ));

        SeedVR2TiledVAE = T2IParamTypes.Register<bool>(new(
            "SeedVR2 Tiled VAE",
            "Enable tiled VAE encoding/decoding for large images.\nReduces VRAM usage but may be slightly slower.\nNote: Presets auto-configure this value.",
            "false",
            IsAdvanced: true,
            Toggleable: true,
            FeatureFlag: "seedvr2_upscaler",
            Group: SeedVR2Group,
            OrderPriority: 6
        ));

        SeedVR2LatentNoiseScale = T2IParamTypes.Register<double>(new(
            "SeedVR2 Latent Noise",
            "Amount of noise to add in the latent space during upscaling.\nCan enhance detail generation. 0 = no noise.",
            "0.0", Min: 0.0, Max: 1.0, Step: 0.05,
            Toggleable: true, IsAdvanced: true,
            FeatureFlag: "seedvr2_upscaler",
            Group: SeedVR2Group,
            OrderPriority: 9
        ));

        SeedVR2InputNoiseScale = T2IParamTypes.Register<double>(new(
            "SeedVR2 Input Noise",
            "Amount of noise to add to the input image before encoding.\n" +
            "Higher values = more creative freedom, lower faithfulness to original.\n" +
            "Can help reduce certain artifacts. 0 = no noise (default).",
            "0.0", Min: 0.0, Max: 1.0, Step: 0.05,
            Toggleable: true, IsAdvanced: true,
            FeatureFlag: "seedvr2_upscaler",
            Group: SeedVR2Group,
            OrderPriority: 9.1
        ));

        SeedVR2CacheModel = T2IParamTypes.Register<bool>(new(
            "SeedVR2 Cache Model",
            "Keep SeedVR2 models loaded in VRAM between generations.\nFaster for batch processing but uses more VRAM.",
            "false",
            IsAdvanced: true,
            FeatureFlag: "seedvr2_upscaler",
            Group: SeedVR2Group,
            OrderPriority: 10
        ));

        SeedVR2AttentionMode = T2IParamTypes.Register<string>(new(
            "SeedVR2 Attention Mode",
            "Attention computation backend for the SeedVR2 DiT model.\n" +
            "sdpa is recommended - stable and works everywhere.\n" +
            "Flash/Sage options require extra Python packages and compatible GPUs.",
            "sdpa",
            IgnoreIf: "sdpa",
            GetValues: _ => [
                "sdpa///sdpa (Default / Most compatible)",
                "flash_attn_2///flash_attn_2 (Flash Attention 2)",
                "flash_attn_3///flash_attn_3 (Flash Attention 3)",
                "sageattn_2///sageattn_2 (SageAttention 2)",
                "sageattn_3///sageattn_3 (SageAttention 3)"
            ],
            IsAdvanced: true,
            FeatureFlag: "seedvr2_upscaler",
            Group: SeedVR2Group,
            OrderPriority: 10.05
        ));

        SeedVR2TorchCompile = T2IParamTypes.Register<bool>(new(
            "SeedVR2 Torch Compile",
            "Enable torch.compile() for the DiT model.\n" +
            "Speeds up repeat runs after an initial compilation delay.\n" +
            "Requires Cache Model to be enabled so the compiled model persists between runs.\n" +
            "Requires a torch.compile-capable backend such as CUDA/ROCm and PyTorch 2.0+.",
            "false",
            IsAdvanced: true,
            FeatureFlag: "seedvr2_upscaler",
            Group: SeedVR2Group,
            DependNonDefault: SeedVR2CacheModel.Type.ID,
            OrderPriority: 10.15
        ));

        SeedVR2VAEOffloadDevice = T2IParamTypes.Register<string>(new(
            "SeedVR2 VAE Offload Device",
            "Controls the 'offload_device' used by BOTH SeedVR2 model loader nodes (DiT + VAE).\n" +
            "This affects where models are stored when not actively processing.\n" +
            "Required for caching and for DiT BlockSwap: must not be 'none'. For BlockSwap, it also can't be the GPU that the model runs on.\n" +
            "If you leave this setting disabled, SwarmUI will pick a reasonable device automatically when required.\n" +
            "Lists the devices of the running backends and of this machine. Common values include: cpu, cuda:0, cuda:1, mps.",
            "none",
            IgnoreIf: "none",
            GetValues: SeedVR2DeviceUtils.GetSeedVR2OffloadDeviceValues,
            IsAdvanced: true,
            FeatureFlag: "seedvr2_upscaler",
            Group: SeedVR2Group,
            DependNonDefault: SeedVR2CacheModel.Type.ID,
            Toggleable: true,
            OrderPriority: 10.1
        ));

        // Video-specific parameters
        SeedVR2VideoBatchSize = T2IParamTypes.Register<int>(new(
            "SeedVR2 Video Batch Size",
            "Number of frames to process in each batch for video upscaling.\nLower = less VRAM, higher = faster processing.\nRecommended: 17-33 for most GPUs.",
            "33", Min: 1, Max: 64, Step: 1,
            Toggleable: true, IsAdvanced: true,
            FeatureFlag: "seedvr2_upscaler",
            Group: SeedVR2Group,
            OrderPriority: 11
        ));

        SeedVR2TemporalOverlap = T2IParamTypes.Register<int>(new(
            "SeedVR2 Temporal Overlap",
            "Number of overlapping frames between batches for temporal consistency.\nHigher = smoother transitions but slower.",
            "3", Min: 0, Max: 16, Step: 1,
            Toggleable: true, IsAdvanced: true,
            FeatureFlag: "seedvr2_upscaler",
            Group: SeedVR2Group,
            OrderPriority: 12
        ));

        SeedVR2UniformBatchSize = T2IParamTypes.Register<bool>(new(
            "SeedVR2 Uniform Batch Size",
            "Use uniform batch sizes for all video chunks.\nEnable for more consistent results.",
            "true",
            IsAdvanced: true,
            FeatureFlag: "seedvr2_upscaler",
            Group: SeedVR2Group,
            OrderPriority: 13
        ));

        SeedVR2UpscaleStage = T2IParamTypes.Register<string>(new(
            "SeedVR2 Upscale Stage",
            "Controls when SeedVR2 upscaling runs in multi-stage pipelines (e.g. Text-to-Image → Image-to-Video).\n" +
            "'After Video' (default): upscale the final video frames after generation.\n" +
            "'Before Video': upscale the intermediate image before it is fed to the video model.\n" +
            "Only relevant when a Video Model is selected. For image-only or video-only workflows this setting has no effect.",
            "after_video",
            GetValues: _ => [
                "after_video///After Video (Default)",
                "before_video///Before Video"
            ],
            IsAdvanced: true,
            FeatureFlag: "seedvr2_upscaler",
            Group: SeedVR2Group,
            OrderPriority: 13.5
        ));

        SeedVR2SourceExifMode = T2IParamTypes.Register<string>(new(
            "SeedVR2 Source EXIF",
            "Which EXIF tags (camera, exposure, date, ...) to copy from the source when upscaling an existing image.\n" +
            "'All' copies everything that still applies to the upscaled image, including GPS position and serial numbers.\n" +
            "'No Private Data' leaves out GPS data, and tags that can identify a person or device: names, copyright, serial numbers, unique IDs, " +
            "and maker notes. Descriptions and keywords are kept.\n" +
            "'None' copies nothing.\n" +
            "Only outputs in JPG format can have these tags.",
            "all",
            IgnoreIf: "all",
            GetValues: _ => [
                "all///All (Default)",
                "no_private///No Private Data (GPS, names, serial numbers)",
                "none///None"
            ],
            IsAdvanced: true,
            FeatureFlag: "seedvr2_upscaler",
            Group: SeedVR2Group,
            OrderPriority: 14
        ));

        // Image-specific parameters (used by SeedVR2 image upscaler nodes)
        (SeedVR2ImageTileSize,
            SeedVR2ImageMaskBlur,
            SeedVR2ImageTileOverlap,
            SeedVR2ImageTileUpscaleResolution,
            SeedVR2ImageTilingStrategy,
            SeedVR2ImageAntiAliasingStrength,
            SeedVR2ImageBlendingMethod) = SeedVR2ImageUpscaler.RegisterParams(SeedVR2ImageUpscalerGroup);

        // Hidden parameters - used internally by the SeedVR2 Upscale button in output history
        // VisibleNormally: false hides them from the UI, but the frontend still submits them as "" with every generation,
        // so IgnoreIf: "" is needed to drop them (otherwise they'd add the 'seedvr2_upscaler' backend requirement).
        // The value is a source file for one single request, so keep it out of metadata, 'Reuse Parameters', and saved UI state.
        // ImageAlwaysB64 matters once PrepareFileUpscaleInput has loaded the file: it stops core from uploading or resizing the image as if it was an init image.
        SeedVR2VideoFile = T2IParamTypes.Register<string>(new(
            "SeedVR2 Video File",
            "Internal parameter for video file upscaling.",
            "",
            IgnoreIf: "",
            FeatureFlag: "seedvr2_upscaler",
            ChangeWeight: 2,
            VisibleNormally: false,
            HideFromMetadata: true,
            Nonreusable: true,
            DoNotSave: true,
            ImageAlwaysB64: true
        ));

        SeedVR2ImageFile = T2IParamTypes.Register<string>(new(
            "SeedVR2 Image File",
            "Internal parameter for image file upscaling.",
            "",
            IgnoreIf: "",
            FeatureFlag: "seedvr2_upscaler",
            ChangeWeight: 2,
            VisibleNormally: false,
            HideFromMetadata: true,
            Nonreusable: true,
            DoNotSave: true,
            ImageAlwaysB64: true
        ));

        // Loads the source of a file upscale, and drops everything unrelated to it from the request
        T2IParamInput.LateSpecialParameterHandlers.Add(PrepareFileUpscaleInput);

        // Add workflow generation steps
        // Priority -20 and -19: Image and video file upscaling. Each creates the entire workflow and skips all further steps, so these
        // must be below core's first step (-16, its own standalone SeedVR mode), which is followed by the base model loader (-15).
        WorkflowGenerator.AddStep(GenerateSeedVR2ImageFileWorkflow, -20);
        WorkflowGenerator.AddStep(GenerateSeedVR2VideoFileWorkflow, -19);
        // Priority 6: For images only - after VAEDecode (1) and Segmentation/FaceRefine (5), before SaveImage (10)
        // This ensures face refinement happens at original resolution, then SeedVR2 upscales the result
        WorkflowGenerator.AddStep(GenerateSeedVR2Workflow, 6);
        // Priority 15: For video generation - after Image To Video (11) and Extend Video (12), before the final save (100)
        WorkflowGenerator.AddStep(GenerateSeedVR2VideoGenerationWorkflow, 15);

        // Register event handlers for EXIF metadata preservation
        T2IEngine.PostGenerateEvent += HandleSeedVR2PostGeneration;
        T2IEngine.PostBatchEvent += HandleSeedVR2PostBatch;

        Logs.Info("SeedVR2 Upscaler Extension loaded successfully.");
    }

    /// <inheritdoc/>
    public override void OnShutdown()
    {
        T2IEngine.PostGenerateEvent -= HandleSeedVR2PostGeneration;
        T2IEngine.PostBatchEvent -= HandleSeedVR2PostBatch;
        T2IParamInput.LateSpecialParameterHandlers.Remove(PrepareFileUpscaleInput);
        PendingColorMatch.Clear();
        PendingSourceExif.Clear();
    }

    /// <summary>Detects available GPU VRAM and returns the best model configuration.</summary>
	/// <returns>Tuple of (modelKey, blockSwap, tiledVAE) based on detected VRAM.</returns>
	public static (string ModelKey, int BlockSwap, bool TiledVAE) DetectVRAMAndSelectModel()
	{
		try
		{
			// The backend may be on another machine, or use a GPU other than the largest one, so prefer what it reports itself
			double? backendVram = SeedVR2DeviceUtils.GetBackendVramGiB();
			if (backendVram.HasValue)
			{
				Logs.Info($"SeedVR2 Auto: The backend has a GPU with {backendVram.Value:F1} GiB VRAM");
				return SelectModelByVram(backendVram.Value);
			}

			// Otherwise use what is detected locally, NVIDIA first
			NvidiaUtil.NvidiaInfo[] gpus = NvidiaUtil.QueryNvidia();
			if (gpus is not null && gpus.Length > 0)
			{
				// Use the GPU with most VRAM
				NvidiaUtil.NvidiaInfo bestGpu = gpus.OrderByDescending(g => g.TotalMemory.InBytes).First();
				double vramGiB = bestGpu.TotalMemory.GiB;

				Logs.Info($"SeedVR2 Auto: Detected NVIDIA GPU '{bestGpu.GPUName}' with {vramGiB:F1} GiB VRAM");
				return SelectModelByVram(vramGiB);
			}

			// If no NVIDIA GPUs found, try AMD/ROCm
			double? amdVram = SeedVR2DeviceUtils.DetectAmdVramGiB();
			if (amdVram.HasValue)
			{
				double vramGiB = amdVram.Value;
				Logs.Info($"SeedVR2 Auto: Detected AMD GPU with {vramGiB:F1} GiB VRAM");
				return SelectModelByVram(vramGiB);
			}

			// If both failed, fall back to default
			Logs.Warning("SeedVR2 Auto: Could not detect GPU VRAM (no NVIDIA or AMD GPUs found), defaulting to 3B FP8");
			return ("seedvr2-3b-fp8", 16, true);
		}
		catch (Exception ex)
		{
			Logs.Warning($"SeedVR2 Auto: Error detecting VRAM: {ex.Message}, defaulting to 3B FP8");
			return ("seedvr2-3b-fp8", 16, true);
		}
	}

	/// <summary>Selects model configuration based on VRAM amount. Shared logic for NVIDIA and AMD.</summary>
	private static (string ModelKey, int BlockSwap, bool TiledVAE) SelectModelByVram(double vramGiB)
	{
		// Cards report slightly less than their advertised size (eg 23.99 GiB on a 24GB card), so compare the nearest whole GiB.
		double nominalGiB = Math.Round(vramGiB);
		// Select model based on VRAM thresholds
		// Note: These are conservative estimates accounting for base model already loaded
		if (nominalGiB >= 24)
		{
			// 24GB+: Can run 7B Sharp FP16 without block swap
			Logs.Info("SeedVR2 Auto: Selected 7B Sharp FP16 (max quality)");
			return ("seedvr2-7b-sharp-fp16", 0, false);
		}
		else if (nominalGiB >= 20)
		{
			// 20-24GB: 7B FP8 with light block swap
			Logs.Info("SeedVR2 Auto: Selected 7B FP8 with block swap 8");
			return ("seedvr2-7b-fp8", 8, false);
		}
		else if (nominalGiB >= 16)
		{
			// 16-20GB: 7B Q4 or 3B FP16 with block swap
			Logs.Info("SeedVR2 Auto: Selected 7B Q4 with block swap 16");
			return ("seedvr2-7b-q4", 16, true);
		}
		else if (nominalGiB >= 12)
		{
			// 12-16GB: 3B FP8 with moderate block swap
			Logs.Info("SeedVR2 Auto: Selected 3B FP8 with block swap 12");
			return ("seedvr2-3b-fp8", 12, true);
		}
		else if (nominalGiB >= 8)
		{
			// 8-12GB: 3B Q4 with heavy block swap
			Logs.Info("SeedVR2 Auto: Selected 3B Q4 with block swap 20");
			return ("seedvr2-3b-q4", 20, true);
		}
		else
		{
			// <8GB: 3B Q4 with maximum block swap, tiled VAE
			Logs.Warning($"SeedVR2 Auto: Low VRAM ({vramGiB:F1} GiB) - using 3B Q4 with maximum optimization");
			return ("seedvr2-3b-q4", 28, true);
		}
	}

    /// <summary>Returns true if the current generation request is producing video output.</summary>
    private static bool IsSeedVR2VideoGenerationRequest(WorkflowGenerator g)
    {
        if (g.IsVideoModel())
        {
            return true;
        }
        if (g.UserInput.TryGet(T2IParamTypes.VideoModel, out _))
        {
            return true;
        }
        if (g.UserInput.Get(T2IParamTypes.Prompt, "").Contains("<extend:"))
        {
            return true;
        }
        return false;
    }

    /// <summary>Returns true if core's own SeedVR step (priority 40) will run for this request, in which case this extension must not upscale the
    /// same media before it. Logs a warning about that, once per workflow.</summary>
    private static bool IsNativeSeedVREnabled(WorkflowGenerator g)
    {
        if (!g.UserInput.TryGet(ComfyUIBackendExtension.SeedVRModel, out T2IModel nativeModel) || nativeModel is null)
        {
            return false;
        }
        if (NativeSeedVRWarned.TryAdd(g, g))
        {
            Logs.Warning("SeedVR2: SwarmUI's native 'SeedVR' group and the 'SeedVR2 Upscaler' group are both enabled. The native one will be used, and the SeedVR2 Upscaler extension's upscale was skipped.");
        }
        return true;
    }

    /// <summary>Returns true when the optional image-upscaler subgroup is enabled and the node is available.</summary>
    private static bool ShouldUseSeedVR2ImageUpscalerNode(WorkflowGenerator g)
    {
        if (!(g.UserInput.TryGet(SeedVR2UseImageUpscalerNode, out bool useImageUpscalerNode) && useImageUpscalerNode))
        {
            return false;
        }

        if (SeedVR2ImageUpscaler.IsAvailable(g))
        {
            return true;
        }

        Logs.Warning("SeedVR2: Image upscaler subgroup enabled, but SeedVR2ImageUpscaler node is unavailable. Falling back to SeedVR2VideoUpscaler.");
        return false;
    }

    /// <summary>Gets the media data for the output of a SeedVR2 upscaler node. Everything the source tracks other than its size
    /// (data type, FPS, attached audio, ...) is retained, as core needs it to choose and build the final save node.</summary>
    /// <param name="source">The media that was given to the upscaler.</param>
    /// <param name="upscalerNode">The ID of the upscaler node.</param>
    /// <param name="resolution">The target resolution given to the upscaler (shortest edge).</param>
    /// <param name="fallbackWidth">Width to presume for the source if it isn't tracked. Only the aspect ratio matters.</param>
    /// <param name="fallbackHeight">Height to presume for the source if it isn't tracked. Only the aspect ratio matters.</param>
    private static WGNodeData GetUpscaledMedia(WGNodeData source, string upscalerNode, int resolution, int fallbackWidth, int fallbackHeight)
    {
        (int width, int height) = source.Width.HasValue && source.Height.HasValue ? (source.Width.Value, source.Height.Value) : (fallbackWidth, fallbackHeight);
        int shortestEdge = Math.Max(1, Math.Min(width, height));
        WGNodeData result = source.WithPath([upscalerNode, 0]);
        // SeedVR2VideoUpscaler rounds both sides down to an even number.
        result.Width = (int)((long)width * resolution / shortestEdge) / 2 * 2;
        result.Height = (int)((long)height * resolution / shortestEdge) / 2 * 2;
        return result;
    }

    /// <summary>Gets the size of the media that is about to be upscaled. If core doesn't track it, it's presumed from the requested image size.</summary>
    private static (int Width, int Height) GetCurrentMediaSize(WorkflowGenerator g)
    {
        if (g.CurrentMedia.Width is int width && g.CurrentMedia.Height is int height && width > 0 && height > 0)
        {
            return (width, height);
        }
        double refinerUpscale = g.UserInput.Get(T2IParamTypes.RefinerUpscale, 1.0);
        return ((int)Math.Round(g.UserInput.GetImageWidth() * refinerUpscale), (int)Math.Round(g.UserInput.GetImageHeight() * refinerUpscale));
    }

    /// <summary>Generates the SeedVR2 workflow nodes for image upscaling only.</summary>
    /// <remarks>
    /// Runs at priority 6: after VAEDecode (1) and Segmentation/FaceRefine (5), before SaveImage (10).
    /// Only applies to still images, ie does nothing if the current media is video or audio.
    /// For video generation upscaling, see GenerateSeedVR2VideoGenerationWorkflow at priority 15.
    /// </remarks>
    public static void GenerateSeedVR2Workflow(WorkflowGenerator g)
    {
        // For multi-stage pipelines (T2I→I2V), check whether the user wants upscaling before or after video.
        // "before_video" means we upscale the image here at priority 6 before the I2V step at priority 11.
        // "after_video" (default) defers to GenerateSeedVR2VideoGenerationWorkflow at priority 15.
        if (IsSeedVR2VideoGenerationRequest(g))
        {
            string stage = g.UserInput.Get(SeedVR2UpscaleStage, "after_video").Before("///");
            if (stage != "before_video")
            {
                return;
            }
        }

        // Only activate if the group toggle is enabled
        if (!g.UserInput.TryGet(SeedVR2Model, out string modelChoice))
        {
            return;
        }

        if (IsNativeSeedVREnabled(g))
        {
            return;
        }

        // Verify feature is available
        if (!g.Features.Contains("seedvr2_upscaler"))
        {
            throw new SwarmUserErrorException("SeedVR2 upscaler selected, but SeedVR2 nodes are not installed in ComfyUI. Please install the ComfyUI-SeedVR2_VideoUpscaler custom node.");
        }

        // Ensure we have an image to upscale. Video frames (eg from a direct text-to-video model) are left for
        // GenerateSeedVR2VideoGenerationWorkflow at priority 15, and audio has nothing to upscale.
        if (g.CurrentMedia is null || g.CurrentMedia.DataType != WGNodeData.DT_IMAGE)
        {
            return;
        }

        // Determine model variant and settings from selection
        string modelKey = modelChoice.Before("///");
        int blockSwap;
        bool tiledVAE;
        bool isPresetOrAuto = false;

        if (modelKey == "seedvr2-auto")
        {
            // Auto mode: detect VRAM and select best configuration
            (modelKey, blockSwap, tiledVAE) = DetectVRAMAndSelectModel();
            isPresetOrAuto = true;
        }
        else if (QualityPresets.TryGetValue(modelKey, out var preset))
        {
            // Quality preset: use predefined configuration
            modelKey = preset.ModelKey;
            blockSwap = preset.BlockSwap;
            tiledVAE = preset.TiledVAE;
            isPresetOrAuto = true;
            Logs.Info($"SeedVR2: Using preset with model={modelKey}, blockSwap={blockSwap}, tiledVAE={tiledVAE}");
        }
        else
        {
            // Manual selection: use user's parameter values
            blockSwap = g.UserInput.Get(SeedVR2BlockSwap, 0);
            tiledVAE = g.UserInput.Get(SeedVR2TiledVAE, false);
        }

        // Allow user to override preset settings if they explicitly set the parameters
        if (isPresetOrAuto)
        {
            // Only override if user explicitly enabled the parameter (Toggleable parameters)
            if (g.UserInput.TryGet(SeedVR2BlockSwap, out int userBlockSwap))
            {
                blockSwap = userBlockSwap;
            }
            if (g.UserInput.TryGet(SeedVR2TiledVAE, out bool userTiledVAE))
            {
                tiledVAE = userTiledVAE;
            }
        }

        // Get the actual model filename
        string ditModel = ResolveModelFilename(modelKey);

        // Calculate target resolution based on upscale factor
        double seedvrUpscaleBy = g.UserInput.Get(SeedVR2UpscaleBy, 1.0);
        (int baseWidth, int baseHeight) = GetCurrentMediaSize(g);
        // Check if user specified a direct resolution target
        int resolution;
        bool directResolutionMode = g.UserInput.TryGet(SeedVR2Resolution, out int userResolution) && userResolution > 0;
        if (directResolutionMode)
        {
            resolution = userResolution;
        }
        else
        {
            int targetWidth = (int)Math.Round(baseWidth * seedvrUpscaleBy);
            int targetHeight = (int)Math.Round(baseHeight * seedvrUpscaleBy);
            // SeedVR2 uses the shortest edge as the resolution target
            resolution = Math.Min(targetWidth, targetHeight);
        }

        // Get other optional parameters
        string colorCorrection = g.UserInput.Get(SeedVR2ColorCorrection, "none");
        bool twoStepMode = g.UserInput.Get(SeedVR2TwoStepMode, false);
        double preDownscale = g.UserInput.Get(SeedVR2PreDownscale, 0.5);
        double latentNoiseScale = g.UserInput.Get(SeedVR2LatentNoiseScale, 0.0);
        bool cacheModel = g.UserInput.Get(SeedVR2CacheModel, false);
        string attentionMode = g.UserInput.Get(SeedVR2AttentionMode, "sdpa").Before("///");
        bool ditNeedsOffload = cacheModel || blockSwap > 0;
        string ditOffloadDevice = SeedVR2DeviceUtils.ResolveSeedVR2OffloadDevice(g, SeedVR2VAEOffloadDevice, requireNotNone: ditNeedsOffload, requireNotNoneReason: "DiT caching / Block Swap", forBlockSwap: blockSwap > 0);
        string vaeOffloadDevice = SeedVR2DeviceUtils.ResolveSeedVR2OffloadDevice(g, SeedVR2VAEOffloadDevice, requireNotNone: cacheModel, requireNotNoneReason: "VAE caching");

        // Determine if using 3B or 7B model and cap block swap accordingly
        bool is7BModel = Is7BModel(ditModel);
        int maxBlocks = is7BModel ? 36 : 32;
        if (blockSwap > maxBlocks)
        {
            Logs.Warning($"SeedVR2: Block swap {blockSwap} exceeds max {maxBlocks} for {(is7BModel ? "7B" : "3B")} model, capping");
            blockSwap = maxBlocks;
        }

        string modeInfo = twoStepMode ? $" [2-Step: downscale {preDownscale}x first]" : "";
        string configInfo = $"model={ditModel}, upscale={seedvrUpscaleBy:0.###}, blockSwap={blockSwap}, tiledVAE={tiledVAE}";
        Logs.Info($"SeedVR2: Upscaling {baseWidth}x{baseHeight} -> resolution={resolution}{modeInfo} ({configInfo})");

        // Create SeedVR2LoadDiTModel node
        JObject ditLoaderInputs = new JObject()
        {
            ["model"] = ditModel,
            ["device"] = SeedVR2DeviceUtils.GetPrimaryComputeDevice(),
            ["blocks_to_swap"] = blockSwap,
            ["swap_io_components"] = blockSwap > 0,  // Also swap I/O components if using block swap
            ["offload_device"] = ditOffloadDevice,
            ["cache_model"] = cacheModel,
            ["attention_mode"] = attentionMode
        };
        if (cacheModel && g.UserInput.Get(SeedVR2TorchCompile, false))
        {
            string compileNode = g.CreateNode("SeedVR2TorchCompileSettings", new JObject()
            {
                ["backend"] = "inductor",
                ["mode"] = "default",
                ["fullgraph"] = false,
                ["dynamic"] = false,
                ["dynamo_cache_size_limit"] = 64,
                ["dynamo_recompile_limit"] = 128
            });
            ditLoaderInputs["torch_compile_args"] = new JArray() { compileNode, 0 };
        }

        // Add VRAM cleanup node to unload main generation model before SeedVR2
        // This frees up VRAM from the Flux model so SeedVR2 has enough room
        if (g.Features.Contains("kjnodes"))
        {
            string vramCleanupNode = g.CreateNode("VRAM_Debug", new JObject()
            {
                ["empty_cache"] = true,
                ["gc_collect"] = true,
                ["unload_all_models"] = true,
                ["image_pass"] = g.CurrentMedia.Path  // Pass through the image to maintain workflow connection
            });
            // Update CurrentMedia to use the passthrough from VRAM_Debug
            g.CurrentMedia = g.CurrentMedia.WithPath([vramCleanupNode, 1]);  // output index 1 is image_pass
        }

        string ditLoaderNode = g.CreateNode("SeedVR2LoadDiTModel", ditLoaderInputs);

        // Create SeedVR2LoadVAEModel node with optional tiling
        JObject vaeLoaderInputs = new JObject()
        {
            ["model"] = "ema_vae_fp16.safetensors",
            ["device"] = SeedVR2DeviceUtils.GetPrimaryComputeDevice(),
            ["encode_tiled"] = tiledVAE,
            ["decode_tiled"] = tiledVAE,
            ["offload_device"] = vaeOffloadDevice,
            ["cache_model"] = cacheModel
        };
        if (tiledVAE)
        {
            vaeLoaderInputs["encode_tile_size"] = 1024;
            vaeLoaderInputs["encode_tile_overlap"] = 128;
            vaeLoaderInputs["decode_tile_size"] = 1024;
            vaeLoaderInputs["decode_tile_overlap"] = 128;
        }
        string vaeLoaderNode = g.CreateNode("SeedVR2LoadVAEModel", vaeLoaderInputs);

        // Get seed from user input
        long seed = GetNodeSeed(g);

        // 2-Step Mode: Downscale the image first before feeding to SeedVR2
        JArray imageInputForUpscaler = g.CurrentMedia.Path;
        if (twoStepMode)
        {
            string downscaleNode = g.CreateNode("ImageScaleBy", new JObject()
            {
                ["image"] = g.CurrentMedia.Path,
                ["upscale_method"] = "lanczos",
                ["scale_by"] = preDownscale
            });
            imageInputForUpscaler = new JArray() { downscaleNode, 0 };
        }

        string upscalerNode;
        if (ShouldUseSeedVR2ImageUpscalerNode(g))
        {
            if (colorCorrection != "none")
            {
                // No global color-harmonization pass is possible here: the pre-upscale image only exists
                // inside ComfyUI (it was never decoded into C#), so there's no source reference to match
                // against. Per-tile correction stays disabled regardless (see SeedVR2ImageUpscaler.CreateNode)
                // to avoid tile-seam smearing; see color-stitching.md.
                Logs.Info($"SeedVR2: Tiled image upscaler ignores color correction '{colorCorrection}' for in-generation upscales - no source image reference is available in this workflow.");
            }
            // The tiled node fails if it gets more than one image. ComfyUI runs a node once per entry if the input is a list,
            // so split the batch into a list of single images, then merge the results back into one batch (4096 is the most this node allows).
            bool isBatch = g.UserInput.Get(T2IParamTypes.BatchSize, 1) > 1;
            if (isBatch)
            {
                string splitNode = g.CreateNode("RebatchImages", new JObject()
                {
                    ["images"] = imageInputForUpscaler,
                    ["batch_size"] = 1
                });
                imageInputForUpscaler = new JArray() { splitNode, 0 };
            }
            upscalerNode = SeedVR2ImageUpscaler.CreateNode(g, imageInputForUpscaler, ditLoaderNode, vaeLoaderNode, seed, resolution, vaeOffloadDevice);
            if (isBatch)
            {
                upscalerNode = g.CreateNode("RebatchImages", new JObject()
                {
                    ["images"] = new JArray() { upscalerNode, 0 },
                    ["batch_size"] = 4096
                });
            }
        }
        else
        {
            JObject upscalerInputs = new JObject()
            {
                ["image"] = imageInputForUpscaler,
                ["dit"] = new JArray() { ditLoaderNode, 0 },
                ["vae"] = new JArray() { vaeLoaderNode, 0 },
                ["seed"] = seed,
                ["resolution"] = resolution,
                ["max_resolution"] = 0,
                ["batch_size"] = 1,
                ["uniform_batch_size"] = false,
                ["temporal_overlap"] = 0,
                ["prepend_frames"] = 0,
                ["color_correction"] = colorCorrection,
                ["input_noise_scale"] = g.UserInput.Get(SeedVR2InputNoiseScale, 0.0),
                ["latent_noise_scale"] = g.UserInput.Get(SeedVR2LatentNoiseScale, 0.0),
                ["offload_device"] = vaeOffloadDevice,
                ["enable_debug"] = false
            };
            upscalerNode = g.CreateNode("SeedVR2VideoUpscaler", upscalerInputs);
        }

        // Update final image output to point to upscaler output
        g.CurrentMedia = GetUpscaledMedia(g.CurrentMedia, upscalerNode, resolution, baseWidth, baseHeight);

        // Mark that the pre-video upscale ran so priority 15 can skip
        if (IsSeedVR2VideoGenerationRequest(g))
        {
            PreVideoUpscaleRan.Add(g, g);
        }
    }

    /// <summary>Loads a user-specified source media file into memory. Accepts only the forms the frontend sends: a <c>data:</c> URL,
    /// or an <c>Output/...</c> or <c>View/{user}/...</c> web path. Paths resolve the same way as in <see cref="WebServer.ViewOutput"/>,
    /// ie they are limited to output folders the user is allowed to view. User-facing errors do not contain server file paths.</summary>
    /// <param name="input">The user input the source came from. Its session's user determines file access.</param>
    /// <param name="source">The user-specified source.</param>
    /// <param name="label">Prefix for error messages, eg "SeedVR2 Image File".</param>
    /// <returns>The file, and its real path on disk (null for a data URL).</returns>
    private static (MediaFile File, string Path) LoadSourceMedia(T2IParamInput input, string source, string label)
    {
        if (source.StartsWith("data:"))
        {
            try
            {
                ImageFile parsed = ImageFile.FromDataString(source);
                return (parsed.Type.MetaType.CreateNew(parsed.RawData, parsed.Type), null);
            }
            catch (Exception ex)
            {
                throw new SwarmUserErrorException($"{label}: Could not parse data URL: {ex.Message}");
            }
        }
        User user = input.SourceSession?.User;
        string origSource = source;
        source = Uri.UnescapeDataString(source).Replace('\\', '/');
        bool isExact = source.StartsWith("View/");
        if (user is null || (!isExact && !source.StartsWith("Output/")))
        {
            throw new SwarmUserErrorException($"{label}: The source must be a data URL, or an 'Output/...' or 'View/...' path from your image history.");
        }
        string path = source.After('/');
        string root = WebServer.GetUserOutputRoot("");
        if (Program.ServerSettings.Paths.AppendUserNameToOutputPath)
        {
            string forUser = user.UserID;
            if (isExact)
            {
                (forUser, path) = path.BeforeAndAfter('/');
                if (forUser != user.UserID && !user.HasPermission(Permissions.ViewOthersOutputs))
                {
                    throw new SwarmUserErrorException($"{label}: You do not have permission to use other users' outputs.");
                }
            }
            root = WebServer.GetUserOutputRoot(forUser);
        }
        (path, string consoleError, string userError) = WebServer.CheckFilePath(root, path);
        if (consoleError is not null)
        {
            Logs.Error(consoleError);
            throw new SwarmUserErrorException($"{label}: {userError}");
        }
        path = UserImageHistoryHelper.GetRealPathFor(user, path, root: root);
        MediaType type = MediaType.GetByExtension(path.AfterLast('.').ToLowerFast()) ?? throw new SwarmUserErrorException($"{label}: Unrecognized file type.");
        try
        {
            // Outputs from the last few seconds might not be written to disk yet.
            byte[] data = Session.StillSavingFiles.TryGetValue(System.IO.Path.GetFullPath(path), out Task<byte[]> pending) ? pending.Result : null;
            MediaFile file = type.MetaType.CreateNew(data ?? System.IO.File.ReadAllBytes(path), type);
            file.SourceFilePath = origSource;
            return (file, path);
        }
        catch (Exception ex)
        {
            Logs.Debug($"{label}: Failed to read '{path}': {ex.ReadableString()}");
            throw new SwarmUserErrorException(ex is FileNotFoundException or DirectoryNotFoundException ? $"{label}: File not found." : $"{label}: Could not read the file.");
        }
    }

    /// <summary>Gets the pixel dimensions of a video by decoding its first frame with ffmpeg. The file's rotation flag is applied,
    /// so this matches the frames ComfyUI loads.</summary>
    /// <param name="video">The video to measure.</param>
    /// <returns>The width and height, or null if ffmpeg is missing or cannot decode the video.</returns>
    private static (int Width, int Height)? GetVideoResolution(MediaFile video)
    {
        if (string.IsNullOrWhiteSpace(Utilities.FfmegLocation.Value))
        {
            return null;
        }
        // TempDir is null if the TMPDIR environment variable was set at launch.
        // No file extension: for data URLs it comes from the user, and ffmpeg detects the format from the content anyway.
        string tempFile = System.IO.Path.Combine(Program.TempDir ?? System.IO.Path.GetTempPath(), $"swarm-seedvr2-probe-{Guid.NewGuid():N}");
        try
        {
            System.IO.File.WriteAllBytes(tempFile, video.RawData);
            string report;
            UserImageHistoryHelper.FfmpegLock.Wait();
            try
            {
                // The 'framecrc' format prints a "#dimensions 0: {width}x{height}" header line for the decoded frame.
                report = Utilities.QuickRunProcess(Utilities.FfmegLocation.Value, ["-v", "error", "-i", tempFile, "-map", "0:v:0", "-frames:v", "1", "-f", "framecrc", "-"]).Result;
            }
            finally
            {
                UserImageHistoryHelper.FfmpegLock.Release();
            }
            Match match = Regex.Match(report, @"#dimensions 0: (\d+)x(\d+)");
            if (match.Success)
            {
                return (int.Parse(match.Groups[1].Value), int.Parse(match.Groups[2].Value));
            }
            Logs.Debug($"SeedVR2 Video File: ffmpeg did not report video dimensions: {report}");
        }
        catch (Exception ex)
        {
            Logs.Debug($"SeedVR2 Video File: Could not read video dimensions: {ex.ReadableString()}");
        }
        finally
        {
            if (System.IO.File.Exists(tempFile))
            {
                System.IO.File.Delete(tempFile);
            }
        }
        return null;
    }

    /// <summary>Prepares a request to upscale an existing file: loads the source, removes everything unrelated to the upscale from the input,
    /// and sets up the output to inherit the source's metadata. Does nothing for any other type of request.</summary>
    /// <remarks>
    /// One of <see cref="T2IParamInput.LateSpecialParameterHandlers"/>, which run just before a backend is selected.
    /// The source is stored in the input as a <see cref="MediaFile"/>, so it is only loaded once, and a remote SwarmUI backend (which cannot
    /// read local files) gets sent its content: <see cref="T2IParamInput.ToJSON"/> writes media as data URLs.
    /// </remarks>
    /// <param name="input">The user input to modify.</param>
    private static void PrepareFileUpscaleInput(T2IParamInput input)
    {
        T2IParamType param = input.ContainsRaw(SeedVR2ImageFile.Type) ? SeedVR2ImageFile.Type : SeedVR2VideoFile.Type;
        // If it's not a string, this already ran for the input, eg because the first backend redirected the request to another one.
        if (input.GetRaw(param) is not string source)
        {
            return;
        }
        string label = param.Name;
        (MediaFile media, string path) = LoadSourceMedia(input, source, label);
        bool isVideo = media.Type.MetaType == MediaMetaType.Video;
        if (media.Type.MetaType == MediaMetaType.Animation)
        {
            // These types (gif, webp) can also hold a still image.
            try
            {
                isVideo = ((ImageFile)media).ToMagickFrames.Count > 1;
            }
            catch (Exception ex)
            {
                throw new SwarmUserErrorException($"{label}: Could not read the image: {ex.Message}");
            }
        }
        else if (!isVideo && media.Type.MetaType != MediaMetaType.Image)
        {
            throw new SwarmUserErrorException($"{label}: The source must be an image or a video, not '{media.Type.MimeType}'.");
        }
        // No base model is involved, so a leftover model, LoRA, etc. must not affect which backend is used, or make it load anything.
        Dictionary<string, object> values = input.InternalSet.ValuesInput;
        foreach (string key in values.Keys.ToArray())
        {
            if (!IsFileUpscaleParam(key, input) && key is not ("prompt" or "negativeprompt" or "seed"))
            {
                values.Remove(key);
            }
        }
        if (!isVideo)
        {
            input.Remove(T2IParamTypes.VideoFormat);
        }
        input.RequiredFlags = [.. values.Keys.SelectMany(key => (T2IParamTypes.GetType(key, input).FeatureFlag ?? "").SplitFast(',')).Where(flag => flag != "")];
        input.Remove(SeedVR2ImageFile);
        input.Remove(SeedVR2VideoFile);
        values[isVideo ? SeedVR2VideoFile.Type.ID : SeedVR2ImageFile.Type.ID] = media;
        input.ExtraMeta.Remove("used_embeddings");
        input.ExtraMeta.Remove("prompted_loras");
        input.ExtraMeta.Remove(SourceMetadataKey, out object suppliedMetadata);
        if (!isVideo)
        {
            CaptureSourceExif(input, (ImageFile)media, label);
        }
        try
        {
            string sidecar = path is null ? null : $"{path.BeforeLast('.')}.swarm.json";
            string metadata = System.IO.File.Exists(sidecar) ? System.IO.File.ReadAllText(sidecar) : media.GetMetadata();
            // For a JPG without SwarmUI metadata, core returns the EXIF camera model instead.
            if (metadata is not null && !metadata.TrimStart().StartsWith('{'))
            {
                metadata = null;
            }
            InheritSourceMetadata(input, string.IsNullOrWhiteSpace(metadata) ? suppliedMetadata as string : metadata);
        }
        catch (Exception ex)
        {
            Logs.Debug($"{label}: Could not use the source's metadata: {ex.ReadableString()}");
        }
    }

    /// <summary>Stores the EXIF tags of a source image that <see cref="SeedVR2SourceExifMode"/> allows in <see cref="PendingSourceExif"/>,
    /// for <see cref="HandleSeedVR2PostBatch"/> to write into the saved output.</summary>
    /// <remarks>Called from <see cref="PrepareFileUpscaleInput"/> rather than the workflow step, because with a remote SwarmUI backend the workflow
    /// is built on the remote server, while the output is saved by this one. Kept in a static map (not ExtraMeta) so it stays out of the metadata.</remarks>
    /// <param name="input">The user input of the request.</param>
    /// <param name="sourceImage">The source image.</param>
    /// <param name="label">Name of the source parameter, for logging.</param>
    private static void CaptureSourceExif(T2IParamInput input, ImageFile sourceImage, string label)
    {
        PruneStalePending(PendingSourceExif, "EXIF");
        string mode = input.Get(SeedVR2SourceExifMode, "all");
        if (mode == "none")
        {
            return;
        }
        string pendingKey = GetPendingKey(input);
        if (pendingKey is null)
        {
            Logs.Debug("SeedVR2 EXIF: No user session available, skipping EXIF preservation.");
            return;
        }
        try
        {
            // This is a copy, so it can be modified without affecting the shared image.
            IExifProfile sourceExif = sourceImage.ToMagick.GetExifProfile();
            byte[] exifBytes = sourceExif is null ? null : SeedVR2SourceExif.Filter(sourceExif, keepPrivate: mode == "all");
            if (exifBytes is null)
            {
                Logs.Info($"SeedVR2 EXIF: No EXIF data to copy found in the source of {label}");
                return;
            }
            PendingSourceExif[pendingKey] = (exifBytes, Environment.TickCount64 + PendingEntryTimeoutMs);
            Logs.Info($"SeedVR2 EXIF: Captured {sourceExif.Values.Count} tags from the source of {label} (request {pendingKey})");
        }
        catch (Exception ex)
        {
            Logs.Debug($"SeedVR2 EXIF: Could not extract EXIF from the source of {label}: {ex.Message}");
        }
    }

    /// <summary>Generates SeedVR2 workflow for upscaling existing image files.</summary>
    /// <remarks>
    /// Runs at priority -20, before all of core's steps. When SeedVR2ImageFile is set, creates a complete
    /// image upscaling workflow that loads, upscales, and saves the image.
    /// </remarks>
    public static void GenerateSeedVR2ImageFileWorkflow(WorkflowGenerator g)
    {
        // Only activate if there is a source image (loaded by PrepareFileUpscaleInput)
        if (g.UserInput.GetRaw(SeedVR2ImageFile.Type) is not ImageFile sourceImage)
        {
            return;
        }

        string sourceDesc = sourceImage.SourceFilePath is null ? "data URL image" : $"'{sourceImage.SourceFilePath}'";
        Logs.Info($"SeedVR2 Image File Mode: Processing {sourceDesc}");

        // Verify feature is available
        if (!g.Features.Contains("seedvr2_upscaler"))
        {
            throw new SwarmUserErrorException("SeedVR2 Image File upscaling requires SeedVR2 nodes. Please install the ComfyUI-SeedVR2_VideoUpscaler custom node.");
        }

        // The image is always embedded as base64 (see below) rather than referencing a host file path,
        // so this backend feature (and unrestricted custom nodes) is required.
        if (!g.Features.Contains("comfy_loadimage_b64") || WorkflowGenerator.RestrictCustomNodes)
        {
            throw new SwarmUserErrorException("SeedVR2 Image File upscaling requires SwarmUI's ComfyUI backend nodes (comfy_loadimage_b64) and cannot run with restricted custom nodes.");
        }

        // Get image dimensions to calculate upscaled resolution
        int origWidth = 0, origHeight = 0;
        try
        {
            (origWidth, origHeight) = sourceImage.GetResolution();
            Logs.Info($"SeedVR2 Image File: Source dimensions {origWidth}x{origHeight}");
        }
        catch (Exception ex)
        {
            if (sourceImage.SourceFilePath is null)
            {
                throw new SwarmUserErrorException($"SeedVR2 Image File: Could not parse data URL: {ex.Message}");
            }
            Logs.Warning($"SeedVR2 Image File: Could not read image dimensions: {ex.Message}");
        }

        // Determine model variant and settings from SeedVR2Model parameter
        string modelChoice = g.UserInput.Get(SeedVR2Model, "seedvr2-preset-balanced");
        string modelKey = modelChoice.Before("///");
        if (string.IsNullOrEmpty(modelKey))
        {
            modelKey = "seedvr2-preset-balanced";
        }

        int blockSwap;
        bool tiledVAE;
        bool isPresetOrAuto = false;

        if (modelKey == "seedvr2-auto")
        {
            (modelKey, blockSwap, tiledVAE) = DetectVRAMAndSelectModel();
            isPresetOrAuto = true;
        }
        else if (QualityPresets.TryGetValue(modelKey, out var preset))
        {
            modelKey = preset.ModelKey;
            blockSwap = preset.BlockSwap;
            tiledVAE = preset.TiledVAE;
            isPresetOrAuto = true;
        }
        else
        {
            blockSwap = g.UserInput.Get(SeedVR2BlockSwap, 0);
            tiledVAE = g.UserInput.Get(SeedVR2TiledVAE, false);
        }

        // Allow user overrides
        if (isPresetOrAuto)
        {
            if (g.UserInput.TryGet(SeedVR2BlockSwap, out int userBlockSwap))
            {
                blockSwap = userBlockSwap;
            }
            if (g.UserInput.TryGet(SeedVR2TiledVAE, out bool userTiledVAE))
            {
                tiledVAE = userTiledVAE;
            }
        }

        // Get actual model filename
        string ditModel = ResolveModelFilename(modelKey);

        // Calculate target resolution based on upscale factor or direct resolution setting
        double seedvrUpscaleBy = g.UserInput.Get(SeedVR2UpscaleBy, 1.0);
        int resolution;
        // Check if user specified a direct resolution target
        bool directResolutionMode = g.UserInput.TryGet(SeedVR2Resolution, out int userResolution) && userResolution > 0;
        if (directResolutionMode)
        {
            resolution = userResolution;
        }
        else if (origWidth > 0 && origHeight > 0)
        {
            int targetWidth = (int)Math.Round(origWidth * seedvrUpscaleBy);
            int targetHeight = (int)Math.Round(origHeight * seedvrUpscaleBy);
            resolution = Math.Min(targetWidth, targetHeight);
        }
        else
        {
            // Fallback if we couldn't read dimensions
            resolution = (int)(1024 * seedvrUpscaleBy);
        }

        // Get other parameters
        string colorCorrection = g.UserInput.Get(SeedVR2ColorCorrection, "none");
        double latentNoiseScale = g.UserInput.Get(SeedVR2LatentNoiseScale, 0.0);
        bool cacheModel = g.UserInput.Get(SeedVR2CacheModel, false);
        bool twoStepMode = g.UserInput.Get(SeedVR2TwoStepMode, false);
        double preDownscale = g.UserInput.Get(SeedVR2PreDownscale, 0.5);
        string attentionMode = g.UserInput.Get(SeedVR2AttentionMode, "sdpa").Before("///");
        bool ditNeedsOffload = cacheModel || blockSwap > 0;
        string ditOffloadDevice = SeedVR2DeviceUtils.ResolveSeedVR2OffloadDevice(g, SeedVR2VAEOffloadDevice, requireNotNone: ditNeedsOffload, requireNotNoneReason: "DiT caching / Block Swap", forBlockSwap: blockSwap > 0);
        string vaeOffloadDevice = SeedVR2DeviceUtils.ResolveSeedVR2OffloadDevice(g, SeedVR2VAEOffloadDevice, requireNotNone: cacheModel, requireNotNoneReason: "VAE caching");

        // Cap block swap for model type
        bool is7BModel = Is7BModel(ditModel);
        int maxBlocks = is7BModel ? 36 : 32;
        if (blockSwap > maxBlocks)
        {
            blockSwap = maxBlocks;
        }

        Logs.Info($"SeedVR2 Image File: model={ditModel}, blockSwap={blockSwap}, upscaleBy={seedvrUpscaleBy}, resolution={resolution}");

        // === Create workflow nodes ===

        // 1. Load the image - embedded as base64 via SwarmUI's LoadImage helper (SwarmLoadImageB64), as ComfyUI's
        //    own LoadImage is sandboxed to its input/ directory, and a remote ComfyUI can't read host files at all.
        WGNodeData loadedImage = g.LoadImage(sourceImage, "${seedvr2_source_image}", false, width: origWidth, height: origHeight);

        // 2. Add VRAM cleanup node to unload any existing models before SeedVR2
        // This frees up VRAM so SeedVR2 has enough room to load its models
        JArray loadedImageOutput = loadedImage.Path;
        if (g.Features.Contains("kjnodes"))
        {
            string vramCleanupNode = g.CreateNode("VRAM_Debug", new JObject()
            {
                ["empty_cache"] = true,
                ["gc_collect"] = true,
                ["unload_all_models"] = true,
                ["image_pass"] = loadedImageOutput
            });
            loadedImageOutput = new JArray() { vramCleanupNode, 1 };  // output index 1 is image_pass
        }

        // 3. SeedVR2LoadDiTModel - load the upscaler model
        JObject ditLoaderInputs = new JObject()
        {
            ["model"] = ditModel,
            ["device"] = SeedVR2DeviceUtils.GetPrimaryComputeDevice(),
            ["blocks_to_swap"] = blockSwap,
            ["swap_io_components"] = blockSwap > 0,
            ["offload_device"] = ditOffloadDevice,
            ["cache_model"] = cacheModel,
            ["attention_mode"] = attentionMode
        };
        if (cacheModel && g.UserInput.Get(SeedVR2TorchCompile, false))
        {
            string compileNode = g.CreateNode("SeedVR2TorchCompileSettings", new JObject()
            {
                ["backend"] = "inductor",
                ["mode"] = "default",
                ["fullgraph"] = false,
                ["dynamic"] = false,
                ["dynamo_cache_size_limit"] = 64,
                ["dynamo_recompile_limit"] = 128
            });
            ditLoaderInputs["torch_compile_args"] = new JArray() { compileNode, 0 };
        }
        string ditLoaderNode = g.CreateNode("SeedVR2LoadDiTModel", ditLoaderInputs);

        // 4. SeedVR2LoadVAEModel - load VAE with optional tiling
        JObject vaeLoaderInputs = new JObject()
        {
            ["model"] = "ema_vae_fp16.safetensors",
            ["device"] = SeedVR2DeviceUtils.GetPrimaryComputeDevice(),
            ["encode_tiled"] = tiledVAE,
            ["decode_tiled"] = tiledVAE,
            ["offload_device"] = vaeOffloadDevice,
            ["cache_model"] = cacheModel
        };
        if (tiledVAE)
        {
            vaeLoaderInputs["encode_tile_size"] = 1024;
            vaeLoaderInputs["encode_tile_overlap"] = 128;
            vaeLoaderInputs["decode_tile_size"] = 1024;
            vaeLoaderInputs["decode_tile_overlap"] = 128;
        }
        string vaeLoaderNode = g.CreateNode("SeedVR2LoadVAEModel", vaeLoaderInputs);

        // 5. Get seed from user input
        long seed = GetNodeSeed(g);

        // 6. Optional 2-Step Mode: Downscale the image first
        JArray imageInputForUpscaler = loadedImageOutput;
        if (twoStepMode)
        {
            string downscaleNode = g.CreateNode("ImageScaleBy", new JObject()
            {
                ["image"] = imageInputForUpscaler,
                ["upscale_method"] = "lanczos",
                ["scale_by"] = preDownscale
            });
            imageInputForUpscaler = new JArray() { downscaleNode, 0 };
        }

        // 6. Upscale the image (optional image node when subgroup is enabled, otherwise SeedVR2VideoUpscaler fallback)
        bool usingImageUpscalerNode = ShouldUseSeedVR2ImageUpscalerNode(g);
        string upscalerNode;
        if (usingImageUpscalerNode)
        {
            upscalerNode = SeedVR2ImageUpscaler.CreateNode(g, imageInputForUpscaler, ditLoaderNode, vaeLoaderNode, seed, resolution, vaeOffloadDevice);
        }
        else
        {
            JObject upscalerInputs = new JObject()
            {
                ["image"] = imageInputForUpscaler,
                ["dit"] = new JArray() { ditLoaderNode, 0 },
                ["vae"] = new JArray() { vaeLoaderNode, 0 },
                ["seed"] = seed,
                ["resolution"] = resolution,
                ["max_resolution"] = 0,
                ["batch_size"] = 1,  // Single image
                ["uniform_batch_size"] = false,
                ["temporal_overlap"] = 0,
                ["prepend_frames"] = 0,
                ["color_correction"] = colorCorrection,
                ["input_noise_scale"] = g.UserInput.Get(SeedVR2InputNoiseScale, 0.0),
                ["latent_noise_scale"] = g.UserInput.Get(SeedVR2LatentNoiseScale, 0.0),
                ["offload_device"] = vaeOffloadDevice,
                ["enable_debug"] = false
            };
            upscalerNode = g.CreateNode("SeedVR2VideoUpscaler", upscalerInputs);
        }

        // 7. Set CurrentMedia. LoadImage calls anything in an animation-capable format (eg webp) a video, but this is a still image.
        g.CurrentMedia = GetUpscaledMedia(loadedImage, upscalerNode, resolution, origWidth, origHeight);
        g.CurrentMedia.DataType = WGNodeData.DT_IMAGE;

        // 8. Source EXIF is captured in PrepareFileUpscaleInput, as the server that saves the output isn't always the one that builds the workflow.
        PruneStalePending(PendingColorMatch, "ColorMatch");
        string pendingKey = GetPendingKey(g.UserInput);

        // 8b. Stash the source image's global CIELAB statistics so the tiled upscaler's output can be
        // re-harmonized once, globally, in HandleSeedVR2PostGeneration. The tiled node's own per-tile
        // correction is disabled (see SeedVR2ImageUpscaler.CreateNode) because grading each tile against
        // only its own local crop makes neighboring tiles disagree and smear at the seam - see color-stitching.md.
        if (usingImageUpscalerNode && colorCorrection != "none")
        {
            if (pendingKey is null)
            {
                Logs.Debug("SeedVR2 ColorMatch: No user session available, skipping global color harmonization.");
            }
            else
            {
                try
                {
                    SeedVR2ColorMatch.LabStats stats = SeedVR2ColorMatch.ComputeLabStats(sourceImage.ToMagick);
                    PendingColorMatch[pendingKey] = (stats, Environment.TickCount64 + PendingEntryTimeoutMs);
                    Logs.Info($"SeedVR2 ColorMatch: Captured source stats for {pendingKey} (a={stats.AMean:0.##}±{stats.AStd:0.##}, b={stats.BMean:0.##}±{stats.BStd:0.##})");
                }
                catch (Exception ex)
                {
                    Logs.Warning($"SeedVR2 ColorMatch: Could not compute source color statistics: {ex.Message}");
                }
            }
        }

        // 9. Save here rather than leaving it to core's final save step, as all of core's steps are skipped ("9" is that save's reserved ID)
        g.CurrentMedia.SaveOutput(g.CurrentVae, null, "9");

        // Mark workflow as complete - skip all other generation steps
        g.SkipFurtherSteps = true;

        Logs.Info($"SeedVR2 Image File: Complete workflow created - loading {sourceDesc}, upscaling {seedvrUpscaleBy}x to resolution {resolution}");
    }

    /// <summary>Generates SeedVR2 workflow for upscaling existing video files.</summary>
    /// <remarks>
    /// Runs at priority -19, before all of core's steps. When SeedVR2VideoFile is set, creates a complete
    /// video upscaling workflow that loads, upscales, and saves the video. Also handles animated images, eg gif.
    /// </remarks>
    public static void GenerateSeedVR2VideoFileWorkflow(WorkflowGenerator g)
    {
        // Only activate if there is a source video (loaded by PrepareFileUpscaleInput)
        if (g.UserInput.GetRaw(SeedVR2VideoFile.Type) is not MediaFile sourceVideo)
        {
            return;
        }
        ImageFile sourceAnimation = sourceVideo as ImageFile;

        string sourceDesc = sourceVideo.SourceFilePath is null ? "data URL video" : $"'{sourceVideo.SourceFilePath}'";
        Logs.Info($"SeedVR2 Video File Mode: Processing video {sourceDesc}");

        // Verify feature is available
        if (!g.Features.Contains("seedvr2_upscaler"))
        {
            throw new SwarmUserErrorException("SeedVR2 Video File upscaling requires SeedVR2 nodes. Please install the ComfyUI-SeedVR2_VideoUpscaler custom node.");
        }

        // The video is always embedded as base64 (see below) rather than referencing a host file path,
        // so this backend feature (and unrestricted custom nodes) is required.
        if (!g.Features.Contains("comfy_loadimage_b64") || WorkflowGenerator.RestrictCustomNodes)
        {
            throw new SwarmUserErrorException("SeedVR2 Video File upscaling requires SwarmUI's ComfyUI backend nodes (comfy_loadimage_b64) and cannot run with restricted custom nodes.");
        }

        // Get video parameters
        int videoBatchSize = g.UserInput.Get(SeedVR2VideoBatchSize, 33);
        int temporalOverlap = g.UserInput.Get(SeedVR2TemporalOverlap, 3);
        bool uniformBatchSize = g.UserInput.Get(SeedVR2UniformBatchSize, true);

        Logs.Info($"SeedVR2 Video File: batch_size={videoBatchSize}, temporal_overlap={temporalOverlap}, uniform_batch={uniformBatchSize}");

        // Determine model variant and settings from SeedVR2Model parameter
        string modelChoice = g.UserInput.Get(SeedVR2Model, "seedvr2-preset-balanced");
        string modelKey = modelChoice.Before("///");
        if (string.IsNullOrEmpty(modelKey))
        {
            modelKey = "seedvr2-preset-balanced";  // Default to balanced preset for video file mode
        }

        int blockSwap;
        bool tiledVAE;
        bool isPresetOrAuto = false;

        if (modelKey == "seedvr2-auto")
        {
            (modelKey, blockSwap, tiledVAE) = DetectVRAMAndSelectModel();
            isPresetOrAuto = true;
        }
        else if (QualityPresets.TryGetValue(modelKey, out var preset))
        {
            modelKey = preset.ModelKey;
            blockSwap = preset.BlockSwap;
            tiledVAE = preset.TiledVAE;
            isPresetOrAuto = true;
        }
        else
        {
            blockSwap = g.UserInput.Get(SeedVR2BlockSwap, 32);  // Default to 32 for video
            tiledVAE = g.UserInput.Get(SeedVR2TiledVAE, true);  // Default to tiled for video
        }

        // Allow user overrides
        if (isPresetOrAuto)
        {
            if (g.UserInput.TryGet(SeedVR2BlockSwap, out int userBlockSwap))
            {
                blockSwap = userBlockSwap;
            }
            if (g.UserInput.TryGet(SeedVR2TiledVAE, out bool userTiledVAE))
            {
                tiledVAE = userTiledVAE;
            }
        }

        string ditModel = ResolveModelFilename(modelKey);

        // Calculate target resolution based on upscale factor or direct resolution setting
        double seedvrUpscaleBy = g.UserInput.Get(SeedVR2UpscaleBy, 1.0);
        // Check if user specified a direct resolution target
        int resolution;
        if (g.UserInput.TryGet(SeedVR2Resolution, out int userResolution) && userResolution > 0)
        {
            resolution = userResolution;
        }
        else
        {
            (int origWidth, int origHeight) = sourceAnimation?.GetResolution() ?? GetVideoResolution(sourceVideo)
                ?? throw new SwarmUserErrorException("SeedVR2 Video File: Could not read the video's dimensions (this needs a working ffmpeg install). Set 'SeedVR2 Resolution' to choose the output size directly.");
            Logs.Info($"SeedVR2 Video File: Source dimensions {origWidth}x{origHeight}");
            int targetWidth = (int)Math.Round(origWidth * seedvrUpscaleBy);
            int targetHeight = (int)Math.Round(origHeight * seedvrUpscaleBy);
            // SeedVR2 uses the shortest edge as the resolution target
            resolution = Math.Min(targetWidth, targetHeight);
        }

        // Get other parameters
        string colorCorrection = g.UserInput.Get(SeedVR2ColorCorrection, "none");
        double latentNoiseScale = g.UserInput.Get(SeedVR2LatentNoiseScale, 0.0);
        bool cacheModel = g.UserInput.Get(SeedVR2CacheModel, false);
        string attentionMode = g.UserInput.Get(SeedVR2AttentionMode, "sdpa").Before("///");
        bool ditNeedsOffload = cacheModel || blockSwap > 0;
        string ditOffloadDevice = SeedVR2DeviceUtils.ResolveSeedVR2OffloadDevice(g, SeedVR2VAEOffloadDevice, requireNotNone: ditNeedsOffload, requireNotNoneReason: "DiT caching / Block Swap", forBlockSwap: blockSwap > 0);
        string vaeOffloadDevice = SeedVR2DeviceUtils.ResolveSeedVR2OffloadDevice(g, SeedVR2VAEOffloadDevice, requireNotNone: cacheModel, requireNotNoneReason: "VAE caching");

        // Cap block swap for model type
        bool is7BModel = Is7BModel(ditModel);
        int maxBlocks = is7BModel ? 36 : 32;
        if (blockSwap > maxBlocks)
        {
            blockSwap = maxBlocks;
        }

        Logs.Info($"SeedVR2 Video File: model={ditModel}, blockSwap={blockSwap}, upscaleBy={seedvrUpscaleBy}, resolution={resolution}, colorCorrection={colorCorrection}");

        // === Create workflow nodes ===

        // 1. Load the video - embedded as base64 via SwarmUI's helpers, as ComfyUI's own LoadVideo is sandboxed to its
        //    input/ directory, and a remote ComfyUI can't read host files at all. The result tracks the source's fps and audio.
        WGNodeData videoData;
        if (sourceAnimation is not null)
        {
            videoData = g.LoadImage(sourceAnimation, "${seedvr2_source_video}", false);
            // Same as core's standalone SeedVR step. If the frame delays are missing, the save node falls back to core's default fps.
            MagickImageCollection frames = sourceAnimation.ToMagickFrames;
            if (frames.All(f => f.AnimationDelay > 0 && f.AnimationTicksPerSecond > 0))
            {
                videoData.FPS = 1 / frames.Average(f => (double)f.AnimationDelay / f.AnimationTicksPerSecond);
            }
        }
        else
        {
            videoData = g.LoadVideo((VideoFile)sourceVideo, "${seedvr2_source_video}", false);
        }
        JArray loadedVideoFrames = videoData.Path;

        // 2. Add VRAM cleanup node to unload any existing models before SeedVR2
        // This frees up VRAM so SeedVR2 has enough room to load its models
        if (g.Features.Contains("kjnodes"))
        {
            string vramCleanupNode = g.CreateNode("VRAM_Debug", new JObject()
            {
                ["empty_cache"] = true,
                ["gc_collect"] = true,
                ["unload_all_models"] = true,
                ["image_pass"] = loadedVideoFrames
            });
            loadedVideoFrames = new JArray() { vramCleanupNode, 1 };  // output index 1 is image_pass
        }

        // 3. SeedVR2LoadDiTModel - load the upscaler model
        JObject ditLoaderInputs = new JObject()
        {
            ["model"] = ditModel,
            ["device"] = SeedVR2DeviceUtils.GetPrimaryComputeDevice(),
            ["blocks_to_swap"] = blockSwap,
            ["swap_io_components"] = blockSwap > 0,
            ["offload_device"] = ditOffloadDevice,
            ["cache_model"] = cacheModel,
            ["attention_mode"] = attentionMode
        };
        if (cacheModel && g.UserInput.Get(SeedVR2TorchCompile, false))
        {
            string compileNode = g.CreateNode("SeedVR2TorchCompileSettings", new JObject()
            {
                ["backend"] = "inductor",
                ["mode"] = "default",
                ["fullgraph"] = false,
                ["dynamic"] = false,
                ["dynamo_cache_size_limit"] = 64,
                ["dynamo_recompile_limit"] = 128
            });
            ditLoaderInputs["torch_compile_args"] = new JArray() { compileNode, 0 };
        }
        string ditLoaderNode = g.CreateNode("SeedVR2LoadDiTModel", ditLoaderInputs);

        // 4. SeedVR2LoadVAEModel - load VAE with optional tiling
        JObject vaeLoaderInputs = new JObject()
        {
            ["model"] = "ema_vae_fp16.safetensors",
            ["device"] = SeedVR2DeviceUtils.GetPrimaryComputeDevice(),
            ["encode_tiled"] = tiledVAE,
            ["decode_tiled"] = tiledVAE,
            ["offload_device"] = vaeOffloadDevice,
            ["cache_model"] = cacheModel
        };
        if (tiledVAE)
        {
            vaeLoaderInputs["encode_tile_size"] = 1024;
            vaeLoaderInputs["encode_tile_overlap"] = 128;
            vaeLoaderInputs["decode_tile_size"] = 1024;
            vaeLoaderInputs["decode_tile_overlap"] = 128;
        }
        string vaeLoaderNode = g.CreateNode("SeedVR2LoadVAEModel", vaeLoaderInputs);

        // 5. Get seed from user input
        long seed = GetNodeSeed(g);

        // 6. SeedVR2VideoUpscaler - upscale the video frames
        JObject upscalerInputs = new JObject()
        {
            ["image"] = loadedVideoFrames,  // frames output (via VRAM cleanup if available)
            ["dit"] = new JArray() { ditLoaderNode, 0 },
            ["vae"] = new JArray() { vaeLoaderNode, 0 },
            ["seed"] = seed,
            ["resolution"] = resolution,
            ["max_resolution"] = 0,  // No limit
            ["batch_size"] = videoBatchSize,
            ["uniform_batch_size"] = uniformBatchSize,
            ["temporal_overlap"] = temporalOverlap,
            ["prepend_frames"] = 0,
            ["color_correction"] = colorCorrection,
            ["input_noise_scale"] = g.UserInput.Get(SeedVR2InputNoiseScale, 0.0),
            ["latent_noise_scale"] = latentNoiseScale,
            ["offload_device"] = "cpu",
            ["enable_debug"] = false
        };
        string upscalerNode = g.CreateNode("SeedVR2VideoUpscaler", upscalerInputs);

        // 7. Save here rather than leaving it to core's final save step, as all of core's steps are skipped ("9" is that save's reserved ID).
        //    SaveOutput applies the user's Video Format, and the fps and audio that are tracked in the media data.
        g.CurrentMedia = videoData.WithPath([upscalerNode, 0]);
        g.CurrentMedia.SaveOutput(g.CurrentVae, null, "9");

        // Mark workflow as complete - skip all other generation steps
        g.SkipFurtherSteps = true;

        Logs.Info($"SeedVR2 Video File: Complete workflow created - loading {sourceDesc}, upscaling {seedvrUpscaleBy}x to resolution {resolution}");
    }

    /// <summary>Generates SeedVR2 workflow for upscaling video generation output.</summary>
    /// <remarks>
    /// Runs at priority 15: after Image To Video (11) and Extend Video (12).
    /// Only replaces <see cref="WorkflowGenerator.CurrentMedia"/>, core then saves that as the final output at priority 100.
    /// </remarks>
    public static void GenerateSeedVR2VideoGenerationWorkflow(WorkflowGenerator g)
    {
        // Only activate for generation requests that produce video output. The media type check covers video
        // without a video model, eg an animated init image, which GenerateSeedVR2Workflow at priority 6 skips.
        if (!IsSeedVR2VideoGenerationRequest(g) && g.CurrentMedia?.DataType != WGNodeData.DT_VIDEO)
        {
            return;
        }

        // Only activate if the SeedVR2 group toggle is enabled
        if (!g.UserInput.TryGet(SeedVR2Model, out string modelChoice))
        {
            return;
        }

        if (IsNativeSeedVREnabled(g))
        {
            return;
        }

        // Skip if the priority-6 step already upscaled the intermediate image for this generator.
        // This is more reliable than inferring from model type, since some models may or may
        // not have a decodable image at priority 6 depending on pipeline configuration.
        string stage = g.UserInput.Get(SeedVR2UpscaleStage, "after_video").Before("///");
        if (stage == "before_video" && PreVideoUpscaleRan.TryGetValue(g, out _))
        {
            return;
        }

        // Verify feature is available
        if (!g.Features.Contains("seedvr2_upscaler"))
        {
            throw new SwarmUserErrorException("SeedVR2 upscaler selected for video, but SeedVR2 nodes are not installed in ComfyUI. Please install the ComfyUI-SeedVR2_VideoUpscaler custom node.");
        }

        // Ensure we have video frames to upscale
        if (g.CurrentMedia is null)
        {
            Logs.Warning("SeedVR2 Video: No CurrentMedia available to upscale");
            return;
        }

        // Determine model variant and settings from selection
        string modelKey = modelChoice.Before("///");
        int blockSwap;
        bool tiledVAE;
        bool isPresetOrAuto = false;

        if (modelKey == "seedvr2-auto")
        {
            (modelKey, blockSwap, tiledVAE) = DetectVRAMAndSelectModel();
            isPresetOrAuto = true;
        }
        else if (QualityPresets.TryGetValue(modelKey, out var preset))
        {
            modelKey = preset.ModelKey;
            blockSwap = preset.BlockSwap;
            tiledVAE = preset.TiledVAE;
            isPresetOrAuto = true;
            Logs.Info($"SeedVR2 Video: Using preset with model={modelKey}, blockSwap={blockSwap}, tiledVAE={tiledVAE}");
        }
        else
        {
            blockSwap = g.UserInput.Get(SeedVR2BlockSwap, 0);
            tiledVAE = g.UserInput.Get(SeedVR2TiledVAE, false);
        }

        // Allow user to override preset settings
        if (isPresetOrAuto)
        {
            if (g.UserInput.TryGet(SeedVR2BlockSwap, out int userBlockSwap))
            {
                blockSwap = userBlockSwap;
            }
            if (g.UserInput.TryGet(SeedVR2TiledVAE, out bool userTiledVAE))
            {
                tiledVAE = userTiledVAE;
            }
        }

        // Get the actual model filename
        string ditModel = ResolveModelFilename(modelKey);

        // Calculate target resolution based on upscale factor
        double seedvrUpscaleBy = g.UserInput.Get(SeedVR2UpscaleBy, 1.0);
        (int baseWidth, int baseHeight) = GetCurrentMediaSize(g);
        // Check if user specified a direct resolution target
        int resolution;
        if (g.UserInput.TryGet(SeedVR2Resolution, out int userResolution) && userResolution > 0)
        {
            resolution = userResolution;
        }
        else
        {
            int targetWidth = (int)Math.Round(baseWidth * seedvrUpscaleBy);
            int targetHeight = (int)Math.Round(baseHeight * seedvrUpscaleBy);
            resolution = Math.Min(targetWidth, targetHeight);
        }

        // Get video-specific parameters
        int temporalOverlap = g.UserInput.Get(SeedVR2TemporalOverlap, 3);
        bool uniformBatchSize = g.UserInput.Get(SeedVR2UniformBatchSize, true);

        // Get other parameters
        string colorCorrection = g.UserInput.Get(SeedVR2ColorCorrection, "none");
        double latentNoiseScale = g.UserInput.Get(SeedVR2LatentNoiseScale, 0.0);
        bool cacheModel = g.UserInput.Get(SeedVR2CacheModel, false);
        string attentionMode = g.UserInput.Get(SeedVR2AttentionMode, "sdpa").Before("///");
        bool ditNeedsOffload = cacheModel || blockSwap > 0;
        string ditOffloadDevice = SeedVR2DeviceUtils.ResolveSeedVR2OffloadDevice(g, SeedVR2VAEOffloadDevice, requireNotNone: ditNeedsOffload, requireNotNoneReason: "DiT caching / Block Swap", forBlockSwap: blockSwap > 0);
        string vaeOffloadDevice = SeedVR2DeviceUtils.ResolveSeedVR2OffloadDevice(g, SeedVR2VAEOffloadDevice, requireNotNone: cacheModel, requireNotNoneReason: "VAE caching");

        // Cap block swap for model type
        bool is7BModel = Is7BModel(ditModel);
        int maxBlocks = is7BModel ? 36 : 32;
        if (blockSwap > maxBlocks)
        {
            Logs.Warning($"SeedVR2 Video: Block swap {blockSwap} exceeds max {maxBlocks} for {(is7BModel ? "7B" : "3B")} model, capping");
            blockSwap = maxBlocks;
        }

        int videoBatchSize = g.UserInput.Get(SeedVR2VideoBatchSize, 33);
        Logs.Info($"SeedVR2 Video: Upscaling video frames to resolution {resolution} (model={ditModel}, batch_size={videoBatchSize}, temporal_overlap={temporalOverlap})");

        // Add VRAM cleanup node to unload main generation model before SeedVR2
        JArray imageInputForUpscaler = g.CurrentMedia.Path;
        if (g.Features.Contains("kjnodes"))
        {
            string vramCleanupNode = g.CreateNode("VRAM_Debug", new JObject()
            {
                ["empty_cache"] = true,
                ["gc_collect"] = true,
                ["unload_all_models"] = true,
                ["image_pass"] = imageInputForUpscaler
            });
            imageInputForUpscaler = new JArray() { vramCleanupNode, 1 };
        }

        // Create SeedVR2LoadDiTModel node
        JObject ditLoaderInputs = new JObject()
        {
            ["model"] = ditModel,
            ["device"] = SeedVR2DeviceUtils.GetPrimaryComputeDevice(),
            ["blocks_to_swap"] = blockSwap,
            ["swap_io_components"] = blockSwap > 0,
            ["offload_device"] = ditOffloadDevice,
            ["cache_model"] = cacheModel,
            ["attention_mode"] = attentionMode
        };
        if (cacheModel && g.UserInput.Get(SeedVR2TorchCompile, false))
        {
            string compileNode = g.CreateNode("SeedVR2TorchCompileSettings", new JObject()
            {
                ["backend"] = "inductor",
                ["mode"] = "default",
                ["fullgraph"] = false,
                ["dynamic"] = false,
                ["dynamo_cache_size_limit"] = 64,
                ["dynamo_recompile_limit"] = 128
            });
            ditLoaderInputs["torch_compile_args"] = new JArray() { compileNode, 0 };
        }
        string ditLoaderNode = g.CreateNode("SeedVR2LoadDiTModel", ditLoaderInputs);

        // Create SeedVR2LoadVAEModel node
        JObject vaeLoaderInputs = new JObject()
        {
            ["model"] = "ema_vae_fp16.safetensors",
            ["device"] = SeedVR2DeviceUtils.GetPrimaryComputeDevice(),
            ["encode_tiled"] = tiledVAE,
            ["decode_tiled"] = tiledVAE,
            ["offload_device"] = vaeOffloadDevice,
            ["cache_model"] = cacheModel
        };
        if (tiledVAE)
        {
            vaeLoaderInputs["encode_tile_size"] = 1024;
            vaeLoaderInputs["encode_tile_overlap"] = 128;
            vaeLoaderInputs["decode_tile_size"] = 1024;
            vaeLoaderInputs["decode_tile_overlap"] = 128;
        }
        string vaeLoaderNode = g.CreateNode("SeedVR2LoadVAEModel", vaeLoaderInputs);

        // Get seed from user input
        long seed = GetNodeSeed(g);

        // Create SeedVR2VideoUpscaler node
        JObject upscalerInputs = new JObject()
        {
            ["image"] = imageInputForUpscaler,
            ["dit"] = new JArray() { ditLoaderNode, 0 },
            ["vae"] = new JArray() { vaeLoaderNode, 0 },
            ["seed"] = seed,
            ["resolution"] = resolution,
            ["max_resolution"] = 0,  // No limit for video
            ["batch_size"] = videoBatchSize,
            ["uniform_batch_size"] = uniformBatchSize,
            ["temporal_overlap"] = temporalOverlap,
            ["prepend_frames"] = 0,
            ["color_correction"] = colorCorrection,
            ["input_noise_scale"] = g.UserInput.Get(SeedVR2InputNoiseScale, 0.0),
            ["latent_noise_scale"] = latentNoiseScale,
            ["offload_device"] = "cpu",
            ["enable_debug"] = false
        };

        string upscalerNode = g.CreateNode("SeedVR2VideoUpscaler", upscalerInputs);

        // Core saves CurrentMedia as the final output at priority 100
        g.CurrentMedia = GetUpscaledMedia(g.CurrentMedia, upscalerNode, resolution, baseWidth, baseHeight);

        Logs.Info($"SeedVR2 Video: Video upscaling workflow complete");
    }

    /// <summary>Key the frontend uses in 'extra_metadata' to supply the metadata of a source that isn't saved to file, as those have none embedded.</summary>
    private const string SourceMetadataKey = "seedvr2_source_metadata";

    /// <summary>IDs of parameters that <see cref="IsFileUpscaleParam"/> cannot recognize by their group or retain flag.</summary>
    private static readonly HashSet<string> ExtraFileUpscaleParams =
    [
        "seedvrvideofile", "seedvrimagefile", "colordepth", "videoformat", "outputintermediateimages",
        // Renamed or removed SeedVR2 parameters, present in the metadata of older outputs
        "seedvrtwostepmode", "seedvrlatentnoisescale", "seedvrinputnoisescale", "seedvrcontrolaftergenerate", "seedvrtilepadding"
    ];

    /// <summary>Returns true if a parameter configures an upscale of an existing file or how its output is handled, ie the current request
    /// decides its value. Any other parameter describes how the source was generated, so it's meaningless in the request.</summary>
    /// <param name="name">The name or ID of the parameter.</param>
    /// <param name="input">The user input, as context for dynamic parameter types.</param>
    private static bool IsFileUpscaleParam(string name, T2IParamInput input)
    {
        if (ExtraFileUpscaleParams.Contains(T2IParamTypes.CleanTypeName(name)))
        {
            return true;
        }
        if (!T2IParamTypes.TryGetType(name, out T2IParamType type, input))
        {
            return false;
        }
        for (T2IParamGroup group = type.Group; group is not null; group = group.Parent)
        {
            if (group == SeedVR2Group)
            {
                return true;
            }
        }
        // This flag covers core's output-control parameters (Image Format, Do Not Save, Webhooks, ...), but also the wildcard ones, which affect generation.
        return type.AlwaysRetain && type.ID != T2IParamTypes.WildcardSeed.Type.ID && type.ID != T2IParamTypes.WildcardSeedBehavior.Type.ID;
    }

    /// <summary>Makes the output of a file upscale inherit the generation metadata of its source: the output's metadata is the source's,
    /// other than the parameters in <see cref="IsFileUpscaleParam"/>, which are from the current request.</summary>
    /// <remarks>Same approach as <see cref="ComfyUIBackendExtension.PrepareSeedVRInput"/>. Source values are not applied to the input itself,
    /// as that would make them affect the request, eg which backends are valid. The only exceptions are the seed, and the prompts for use in the output path.</remarks>
    /// <param name="input">The user input to modify.</param>
    /// <param name="sourceMetadata">The source's metadata JSON, or null if there is none.</param>
    private static void InheritSourceMetadata(T2IParamInput input, string sourceMetadata)
    {
        JObject source = sourceMetadata?.ParseToJson();
        if (source?["sui_image_params"] is not JObject sourceParams)
        {
            Logs.Info("SeedVR2 Metadata: The source has no generation metadata.");
            return;
        }
        if (long.TryParse($"{sourceParams["seed"]}", out long seed))
        {
            input.Set(T2IParamTypes.Seed, seed);
        }
        foreach (string id in new[] { T2IParamTypes.Prompt.Type.ID, T2IParamTypes.NegativePrompt.Type.ID })
        {
            // Break any '<tag:...>' syntax, so that it won't be processed again (the output path excludes those symbols anyway).
            input.InternalSet.ValuesInput[id] = $"{sourceParams[id]}".Replace("<", "").Replace(">", "");
            input.ExtraMeta.Remove($"original_{id}");
        }
        // The note is up to the request like other retained parameters, but don't lose the source's note if there is no new one.
        string noteId = T2IParamTypes.PersonalNote.Type.ID;
        JProperty[] inheritedParams = [.. sourceParams.Properties().Where(p => p.Name == noteId || !IsFileUpscaleParam(p.Name, input))];
        JProperty[] inheritedExtra = [.. (source["sui_extra_data"] as JObject)?.Properties().Where(p => p.Name is not ("intermediate" or "unused_parameters")) ?? []];
        // Assigned as a new list, because clones of an input share the list instance.
        input.MetadataModifiers = [.. input.MetadataModifiers, metadata =>
        {
            JObject resultParams = new(inheritedParams);
            foreach (JProperty prop in ((JObject)metadata["sui_image_params"]).Properties())
            {
                if (!resultParams.ContainsKey(prop.Name) || prop.Name == noteId)
                {
                    resultParams[prop.Name] = prop.Value;
                }
            }
            metadata["sui_image_params"] = resultParams;
            JObject resultExtra = new(inheritedExtra);
            foreach (JProperty prop in (metadata["sui_extra_data"] as JObject)?.Properties() ?? [])
            {
                resultExtra[prop.Name] = prop.Value;
            }
            metadata["sui_extra_data"] = resultExtra;
            if (source["sui_models"] is JArray models)
            {
                metadata["sui_models"] = models;
            }
        }];
        Logs.Info($"SeedVR2 Metadata: The output will inherit {inheritedParams.Length} generation parameters from the source.");
    }

    /// <summary>Handles PostGenerateEvent to apply a single global color-harmonization pass to tiled
    /// SeedVR2 image upscales (see <see cref="SeedVR2ImageUpscaler.CreateNode"/> and color-stitching.md
    /// for why per-tile correction is disabled and re-applied globally here instead).</summary>
    /// <param name="p">The post-generation event parameters.</param>
    private static void HandleSeedVR2PostGeneration(T2IEngine.PostGenerationEventParams p)
    {
        // EXIF is captured in PrepareFileUpscaleInput; applied in HandleSeedVR2PostBatch.
        if (PendingColorMatch.IsEmpty)
        {
            return;
        }
        string colorKey = GetPendingKey(p.UserInput);
        // TryGetValue, not TryRemove: this fires once per image in a batch (all sharing one key); HandleSeedVR2PostBatch owns removal.
        if (colorKey is null || !PendingColorMatch.TryGetValue(colorKey, out (SeedVR2ColorMatch.LabStats Stats, long ExpiresAt) pending))
        {
            return;
        }
        if (p.UserInput.ExtraMeta.ContainsKey("intermediate"))
        {
            return;
        }
        if (p.File is not ImageFile image || image.Type.MetaType != MediaMetaType.Image)
        {
            return;
        }
        IMagickImage<ushort> working = null;
        try
        {
            long start = Environment.TickCount64;
            if (image.ToMagickFrames.Count != 1)
            {
                Logs.Debug($"SeedVR2 ColorMatch: Output for {colorKey} is animated, skipping global color harmonization.");
                return;
            }
            // ToMagick is the file's shared cached frame and must not be edited in place.
            working = image.ToMagick.Clone();
            SeedVR2ColorMatch.ConvertToSrgb(working);
            SeedVR2ColorMatch.LabStats outputStats = SeedVR2ColorMatch.ComputeLabStats(working);
            if (!SeedVR2ColorMatch.ApplyChromaTransfer(working, outputStats, pending.Stats))
            {
                Logs.Debug($"SeedVR2 ColorMatch: Output already matches source color statistics for {colorKey}, left unmodified.");
                return;
            }
            uint width = working.Width, height = working.Height;
            byte[] png = ImageFile.MagickImageToPngBytes(working);
            MagickImageCollection corrected = [];
            corrected.Add(working);
            working = null; // Now owned by the collection.
            // ConvertTo (called from Session.ApplyMetadata right after this handler returns) reads the cached
            // ToMagickFrames, not RawData - the cache must be replaced or the correction is silently lost.
            MagickImageCollection old;
            lock (image)
            {
                old = image._CacheMagick;
                image._CacheMagick = corrected;
                image.RawData = png;
                image.Type = MediaType.ImagePng;
            }
            old?.Dispose();
            Logs.Info($"SeedVR2 ColorMatch: Harmonized {width}x{height} output for {colorKey} in {Environment.TickCount64 - start}ms");
        }
        catch (Exception ex)
        {
            Logs.Warning($"SeedVR2 ColorMatch: Failed to apply global color harmonization: {ex.Message}");
        }
        finally
        {
            working?.Dispose();
        }
    }

    /// <summary>Handles PostBatchEvent to apply source EXIF metadata to output files and clean up
    /// pending per-request color-match state.</summary>
    /// <param name="p">The post-batch event parameters.</param>
    private static void HandleSeedVR2PostBatch(T2IEngine.PostBatchEventParams p)
    {
        // Clear the stashed color-match stats for this request. HandleSeedVR2PostGeneration fires once per
        // image and only reads them; this fires once per batch and owns removal. Runs unconditionally
        // (before the EXIF early-return below) so it also cleans up for sources with no EXIF, eg PNG.
        string pendingKey = GetPendingKey(p.UserInput);
        if (pendingKey is null)
        {
            return;
        }
        if (PendingColorMatch.TryRemove(pendingKey, out _))
        {
            Logs.Debug($"SeedVR2 ColorMatch: Cleared pending stats for {pendingKey}");
        }

        // Check if we have stored source EXIF for this request
        if (!PendingSourceExif.TryRemove(pendingKey, out (byte[] Exif, long ExpiresAt) pendingExif))
        {
            return;
        }
        byte[] exifBytes = pendingExif.Exif;

        Logs.Info($"SeedVR2 EXIF: Processing request {pendingKey} with {exifBytes.Length} bytes of EXIF data");

        // Validate the stored profile once up front, before starting the background task that applies it.
        try
        {
            ExifProfile sourceExif = new(exifBytes);
            Logs.Info($"SeedVR2 EXIF: Reconstructed profile with {sourceExif.Values.Count} tags");
        }
        catch (Exception ex)
        {
            Logs.Warning($"SeedVR2 EXIF: Could not reconstruct EXIF profile: {ex.Message}");
            return;
        }

        // The save path of an output isn't included in the event, so take the current save tasks and match them up by file data.
        // Must be read here rather than in the task, as core removes entries a few seconds after they're saved.
        KeyValuePair<string, Task<byte[]>>[] savingFiles = [.. Session.StillSavingFiles];
        Utilities.RunCheckedTask(() => ApplySourceExifToBatch(p.Images, savingFiles, exifBytes), "SeedVR2 EXIF");
    }

    /// <summary>Waits for a batch's outputs to save, then applies source EXIF metadata to those files, and no others.</summary>
    /// <param name="images">The outputs of the batch.</param>
    /// <param name="savingFiles">Entries of <see cref="Session.StillSavingFiles"/>, which may include files from unrelated generations.</param>
    /// <param name="exifBytes">The serialized source EXIF profile to apply.</param>
    private static async Task ApplySourceExifToBatch(T2IEngine.ImageOutput[] images, KeyValuePair<string, Task<byte[]>>[] savingFiles, byte[] exifBytes)
    {
        // Session.SaveImage tracks each file with the exact same array instance as the output's final file has,
        // so comparing by reference identifies this batch's files.
        HashSet<byte[]> batchData = new(ReferenceEqualityComparer.Instance);
        foreach (T2IEngine.ImageOutput image in images)
        {
            MediaFile file = image.ActualFileTask is null ? image.File : await image.ActualFileTask;
            if (file?.RawData is not null)
            {
                batchData.Add(file.RawData);
            }
        }
        // Checked concurrently: the list includes other requests' files, and one of those may take long to convert (eg a video).
        bool[] results = await Task.WhenAll(savingFiles.Select(async entry =>
        {
            byte[] savedData;
            try
            {
                savedData = await entry.Value;
            }
            catch (Exception)
            {
                return false; // Conversion failed, so there is no file. Core has already logged the error.
            }
            if (savedData is null || !batchData.Contains(savedData))
            {
                return false;
            }
            await ApplySourceExifToFile(entry.Key, savedData, exifBytes);
            return true;
        }));
        int matched = results.Count(r => r);
        Logs.Info($"SeedVR2 EXIF: Processed {matched} saved file(s) for {images.Length} output(s)");
    }

    /// <summary>Applies source EXIF metadata to a saved JPEG file, preserving the image data and SwarmUI's own metadata. Does nothing for other formats.</summary>
    /// <param name="filePath">The path to the saved image file.</param>
    /// <param name="savedData">The data that core saves to that path.</param>
    /// <param name="exifBytes">The serialized source EXIF profile to apply.</param>
    private static async Task ApplySourceExifToFile(string filePath, byte[] savedData, byte[] exifBytes)
    {
        try
        {
            string ext = System.IO.Path.GetExtension(filePath).ToLowerInvariant();
            if (ext != ".jpg" && ext != ".jpeg")
            {
                Logs.Debug($"SeedVR2 EXIF: Skipping unsupported format: {ext}");
                return;
            }
            // Core tracks the data of a file before it starts to write it.
            if (!await WaitForSavedFile(filePath, savedData.Length))
            {
                Logs.Warning($"SeedVR2 EXIF: {filePath} was not saved within {SavedFileTimeoutMs / 1000} seconds, skipping EXIF preservation.");
                return;
            }
            byte[] newData = SeedVR2SourceExif.AddToJpeg(savedData, exifBytes);
            if (newData is null)
            {
                Logs.Warning($"SeedVR2 EXIF: No room for source EXIF tags in {filePath} next to its generation metadata.");
                return;
            }
            await ReplaceFile(filePath, newData);
            Logs.Info($"SeedVR2 EXIF: Applied source EXIF tags to {System.IO.Path.GetFileName(filePath)}");
        }
        catch (Exception ex)
        {
            Logs.Warning($"SeedVR2 EXIF: Failed to apply source EXIF to {filePath}: {ex.Message}");
        }
    }

    /// <summary>Waits until a file exists and is fully written.</summary>
    /// <param name="filePath">The path of the file.</param>
    /// <param name="length">The size of the complete file.</param>
    /// <returns>True once the file is complete, or false if that didn't happen within <see cref="SavedFileTimeoutMs"/>.</returns>
    private static async Task<bool> WaitForSavedFile(string filePath, long length)
    {
        long deadline = Environment.TickCount64 + SavedFileTimeoutMs;
        while (true)
        {
            FileInfo info = new(filePath);
            if (info.Exists && info.Length == length)
            {
                return true;
            }
            if (Environment.TickCount64 >= deadline)
            {
                return false;
            }
            await Task.Delay(50);
        }
    }

    /// <summary>Replaces the content of an existing file in a single step, so there is never a partially written file at its path.</summary>
    /// <param name="filePath">The path of the file.</param>
    /// <param name="data">The new content.</param>
    private static async Task ReplaceFile(string filePath, byte[] data)
    {
        string tempPath = $"{filePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            System.IO.File.WriteAllBytes(tempPath, data);
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    // Unlike File.Move, this fails if the user has deleted the file in the meantime.
                    System.IO.File.Replace(tempPath, filePath, null);
                    return;
                }
                catch (IOException) when (attempt < 20 && System.IO.File.Exists(filePath))
                {
                    // On Windows, a file can't be replaced while it is open, and core reads new files right away to create a preview.
                    await Task.Delay(100);
                }
            }
        }
        finally
        {
            System.IO.File.Delete(tempPath);
        }
    }
}
