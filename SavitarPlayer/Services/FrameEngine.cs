namespace SavitarPlayer.Services;

/// <summary>
/// Which interpolator Quality mode should build its VapourSynth filter from:
/// the shipped ncnn/Vulkan plugin, or the PyTorch runtime the compute pack
/// supplies (ROCm on AMD, CUDA on NVIDIA).
///
/// Auto is the shipped default and resolves to the pack the moment one is
/// installed, because the expensive mistake is the other way round: a user
/// downloads 1.6 GB, playback stays on Vulkan, and nothing tells them. Choosing
/// Vulkan explicitly is the fallback, and it is remembered.
/// </summary>
public enum FrameEngine
{
    Auto = 0,
    Vulkan = 1,
    Torch = 2
}

/// <summary>The engine a plan will actually use, with the label the card shows.</summary>
public sealed record FrameEngineChoice(
    FrameEngine Engine,
    ComputePackEngine Runtime,
    string Label,
    string? Note)
{
    public bool IsTorch => Engine == FrameEngine.Torch;
}

/// <summary>
/// Turns the stored preference plus what is on disk into the engine that runs.
///
/// The rule that matters: the pack wins unless the user said otherwise. Torch
/// is only chosen when an installed pack is recognised as this GPU's runtime -
/// a pack whose files are missing, or one for the other vendor (ROCm files on an
/// NVIDIA machine), falls back to Vulkan instead of failing inside the filter.
/// </summary>
public static class FrameEngineResolver
{
    public const string VulkanLabel = "Vulkan";

    public static FrameEngineChoice Resolve(FrameEngine preference, ComputePackState pack)
    {
        var runtime = pack.Installed
            ? pack.InstalledRuntime
            : ComputePackEngine.None;
        var packUsable = pack.Installed && runtime != ComputePackEngine.None;
        var packMatchesGpu = packUsable &&
                             (pack.Engine == ComputePackEngine.None || pack.Engine == runtime);
        var label = ComputePackService.EngineLabelOf(runtime);

        if (preference == FrameEngine.Vulkan)
            return new FrameEngineChoice(FrameEngine.Vulkan, ComputePackEngine.None, VulkanLabel, null);

        if (packUsable && packMatchesGpu)
        {
            return new FrameEngineChoice(FrameEngine.Torch, runtime, label, null);
        }

        if (preference == FrameEngine.Torch || packUsable)
        {
            // Asked for the pack, or a pack is installed that this GPU cannot
            // use: say why rather than quietly running the slower path.
            var note = packUsable
                ? $"the installed {label} pack does not match this GPU · Quality uses Vulkan"
                : "compute pack not installed · Quality uses Vulkan";
            return new FrameEngineChoice(FrameEngine.Vulkan, ComputePackEngine.None, VulkanLabel, note);
        }

        return new FrameEngineChoice(FrameEngine.Vulkan, ComputePackEngine.None, VulkanLabel, null);
    }
}
