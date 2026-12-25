# SwarmUI SeedVR2 Upscaler Extension

Integrates [SeedVR2](https://github.com/numz/ComfyUI-SeedVR2_VideoUpscaler) AI upscaler into SwarmUI for upscaling both images and videos with automatic VRAM detection and quality presets.

## Features

- **One-Click Install**: Install the SeedVR2 ComfyUI node directly from SwarmUI
- **Image & Video Upscaling**: Upscale existing images or videos from output history with a single click
- **Auto VRAM Detection**: Automatically selects the best model based on your GPU's available VRAM
- **Quality Presets**: Fast, Balanced, Quality, and Max Quality options
- **2-Step Upscaling**: Downscales image before upscaling to reduce artifacts
- **Tiled VAE**: Process large images in tiles to reduce VRAM usage
- **Block Swap**: Offload transformer blocks to CPU for additional VRAM savings
- **VRAM Cleanup**: Automatically unloads the main generation model before upscaling (requires KJNodes)

## Requirements

1. **SwarmUI from November 6, 2026 or later**: SwarmUI switched its image library from ImageSharp to ImageMagick (Magick.NET) in [#1578](https://github.com/mcmonkeyprojects/SwarmUI/pull/1578), and this extension now builds against Magick.NET. If you are on an older SwarmUI, update it (or stay on an older release of this extension).
2. **SeedVR2 ComfyUI Node**: [ComfyUI-SeedVR2_VideoUpscaler](https://github.com/numz/ComfyUI-SeedVR2_VideoUpscaler) - can be installed with one click from the SeedVR2 Upscaler parameter group in SwarmUI
3. **KJNodes** (recommended): Install [ComfyUI-KJNodes](https://github.com/kijai/ComfyUI-KJNodes) for automatic VRAM cleanup before upscaling
4. **ffmpeg** (for existing videos): Used to read the source video's dimensions when upscaling an existing video by a factor. SwarmUI finds it in your PATH or in its own ComfyUI install. Not needed if you set **SeedVR2 Resolution** instead

## Installation

### Via SwarmUI Extension Manager
1. Go to **Server** → **Extensions** tab
2. Find "SeedVR2Upscaler" in the available extensions list
3. Click **Install**
4. Restart SwarmUI

### Manual Installation
```bash
cd SwarmUI/src/Extensions
git clone https://github.com/rlerdorf/SwarmUI-SeedVR2Upscaler
```

Then restart SwarmUI. It builds new and updated extensions at startup.

## Usage

### Upscaling Existing Images or Videos

The simplest way to upscale:

1. Select an image or video in the **Image History** panel
2. Click the **SeedVR2 Upscale** button in the image options (More menu or hamburger menu in the history)
3. The upscaled result will be saved to your output folder

The upscaler uses your current SeedVR2 settings (model, upscale factor, etc.) from the SeedVR2 Upscaler group. With the default **SeedVR2 Upscale By** of 1.0 the output keeps the source's size (a detail enhancement pass), so raise it or set **SeedVR2 Resolution** to enlarge.

- No base model needs to be selected. If one is selected, it is ignored and does not get loaded.
- Videos keep their frame rate and audio, and are saved in the format selected by SwarmUI's **Video Format** parameter (H.264 MP4 if it is off). Animated images (GIF, WebP) are processed as videos, so they are also saved in that format.
- The result's metadata contains the source's generation parameters (prompt, model, LoRAs, seed, ...) and the SeedVR2 settings that were used. Output options, eg **Image Format** and **Do Not Save**, come from your current settings rather than from the source.
- If the output is a JPG, the source's EXIF tags (camera, exposure, date, ...) are copied into it, including any GPS position and serial numbers. Set **SeedVR2 Source EXIF** to leave out private tags, or to copy nothing.

### Upscaling Images During Generation

To automatically upscale generated images:

1. In the **Generate** tab, find the **SeedVR2 Upscaler** group
2. **Enable the group toggle** (click the checkbox next to the group name)
3. Select a **SeedVR2 Model** preset:
   - **Auto (VRAM-based)**: Detects GPU VRAM and picks optimal settings
   - **Fast (3B Q4)**: Fastest, lowest VRAM (~8GB)
   - **Balanced (3B FP8)**: Good balance of speed and quality (~12GB)
   - **Quality (7B FP8)**: High quality (~20GB)
   - **Max Quality (7B Sharp FP16)**: Best quality (~24GB+)
4. Set **SeedVR2 Upscale By** to your desired upscale factor (e.g., 1.5x, 2x)
5. Generate your image - SeedVR2 will upscale it after generation

### Upscaling Videos During Generation

To upscale videos as they are generated (inline with the workflow):

1. Follow the same steps as image upscaling above
2. Additionally, enable **SeedVR2 Video Batch Size** in the advanced parameters
3. Generate your video - SeedVR2 will upscale the frames before saving

This hooks SeedVR2 into the video generation pipeline after VAE Decode and before the video is saved, giving you upscaled video output in a single generation step.

## Available Models

You can choose from presets (which auto-configure Block Swap and Tiled VAE) or select individual models directly.

### Presets

| Preset | Model | Block Swap | Tiled VAE | VRAM Required |
|--------|-------|------------|-----------|---------------|
| Fast | 3B Q4 | 20 | Yes | ~8GB |
| Balanced | 3B FP8 | 12 | No | ~12GB |
| Quality | 7B FP8 | 16 | Yes | ~20GB |
| Max Quality | 7B Sharp FP16 | 0 | No | ~24GB+ |

### 3B Models (Faster, Lower VRAM)

| Model | Quality | VRAM | Notes |
|-------|---------|------|-------|
| 3B FP16 | Best | ~16GB | Full precision, highest quality for 3B |
| 3B FP8 | Good | ~12GB | 8-bit quantized, good balance |
| 3B GGUF Q8 | Good | ~10GB | GGUF 8-bit quantized |
| 3B GGUF Q4 | Acceptable | ~8GB | GGUF 4-bit quantized, lowest VRAM |

### 7B Models (Higher Quality, Higher VRAM)

| Model | Quality | VRAM | Notes |
|-------|---------|------|-------|
| 7B FP16 | Best | ~28GB | Full precision, highest quality |
| 7B FP8 Mixed | Good | ~20GB | FP8 with last block in FP16 to reduce artifacts |
| 7B GGUF Q4 | Acceptable | ~12GB | GGUF 4-bit quantized |

### 7B Sharp Models (Enhanced Detail)

| Model | Quality | VRAM | Notes |
|-------|---------|------|-------|
| 7B Sharp FP16 | Best detail | ~28GB | Full precision, sharpest output |
| 7B Sharp FP8 Mixed | Good detail | ~20GB | FP8 with last block in FP16 |
| 7B Sharp GGUF Q4 | Acceptable detail | ~12GB | GGUF 4-bit quantized |

### User Models

Other SeedVR2 models (`.safetensors` or `.gguf`) can be placed in `Models/seedvr2/`, or in the `seedvr2` folder of any other model root you have configured. They are listed as "User Model" after a model refresh, for example with **Quick Tools → Reload Parameter Values**. The filename has to contain `7b` if it is a 7B model.

## Parameters

### Basic Parameters

| Parameter | Description | Default |
|-----------|-------------|---------|
| **SeedVR2 Model** | Model/preset selection | Auto (VRAM-based) |
| **SeedVR2 Upscale By** | Upscale factor (1.0-4.0+) | 1.0 |
| **SeedVR2 Resolution** | Target resolution for shortest edge (0 = use Upscale By) | 0 |

### Advanced Parameters

| Parameter | Description | Default |
|-----------|-------------|---------|
| **SeedVR2 Block Swap** | Transformer blocks to offload to CPU (0-36) | Preset-based |
| **SeedVR2 Color Correction** | Color correction method (none, lab, wavelet, hsv, adain) | none |
| **SeedVR2 2-Step Mode** | Downscale before upscaling to reduce artifacts | Enabled |
| **SeedVR2 Pre-Downscale** | Downscale factor for 2-step mode (0.25-0.9) | 0.5 |
| **SeedVR2 Tiled VAE** | Process in tiles to reduce VRAM | Preset-based |
| **SeedVR2 Latent Noise** | Add noise in latent space for detail variation | 0.0 |
| **SeedVR2 Input Noise** | Add noise to input before encoding (more creative freedom) | 0.0 |
| **SeedVR2 Cache Model** | Keep models loaded between generations | Disabled |
| **SeedVR2 Attention Mode** | DiT attention backend (sdpa, flash_attn_2/3, sageattn_2/3) | sdpa |
| **SeedVR2 VAE Offload Device** | Offload device for DiT + VAE loaders (cpu, cuda:N) | Auto |
| **SeedVR2 Source EXIF** | Which EXIF tags to copy when upscaling an existing image to JPG (all, all but private ones, none) | All |

### Video Parameters

| Parameter | Description | Default |
|-----------|-------------|---------|
| **SeedVR2 Video Batch Size** | Frames per batch (lower = less VRAM) | 33 |
| **SeedVR2 Temporal Overlap** | Overlapping frames for smooth transitions | 3 |
| **SeedVR2 Uniform Batch Size** | Use consistent batch sizes | Enabled |

## How 2-Step Mode Works

**Note:** 2-Step mode applies to image upscaling only. Video generation upscaling processes frames directly without downscaling.

```
Original Image (e.g., 1920x2560)
        ↓
  [ImageScaleBy] (scale_by=0.5)
        ↓
 Downscaled Image (960x1280)
        ↓
  [SeedVR2VideoUpscaler]
        ↓
 Final Upscaled Image (target resolution)
```

By downscaling the image first, SeedVR2 receives a cleaner input with less existing detail to work around, allowing it to generate finer details during upscaling and reducing artifacts.

## Auto VRAM Detection

When using "Auto (VRAM-based)", the extension queries your GPU, rounds its VRAM to the nearest GB, and selects:

| GPU VRAM | Model Selected | Block Swap | Tiled VAE |
|----------|----------------|------------|-----------|
| 24GB+ | 7B Sharp FP16 | 0 | No |
| 20-24GB | 7B FP8 | 8 | No |
| 16-20GB | 7B Q4 | 16 | Yes |
| 12-16GB | 3B FP8 | 12 | Yes |
| 8-12GB | 3B Q4 | 20 | Yes |
| <8GB | 3B Q4 | 28 | Yes |

You can choose higher quality on low-vram GPUs if you also enable block swapping and/or the tiled vae.

## License

MIT License

## Credits

- [SeedVR2 ComfyUI Node](https://github.com/numz/ComfyUI-SeedVR2_VideoUpscaler) by NumZ
- [SeedVR2 Model](https://github.com/ByteDance-Seed/SeedVR) by ByteDance
- [SwarmUI](https://github.com/mcmonkeyprojects/SwarmUI) by mcmonkey
