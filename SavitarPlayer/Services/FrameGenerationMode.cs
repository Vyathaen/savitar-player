namespace SavitarPlayer.Services;

/// <summary>
/// How intermediate frames are produced.
///
/// There were five of these: mpv's own interpolation ("Standard") and
/// MVTools FlowFPS ("Algorithmic") looked worse than the two that generate
/// frames properly, so both are gone along with their runtimes. What remains is
/// no generation at all, RIFE on the GPU, and open-svpflow's motion vectors.
/// </summary>
public enum FrameGenerationMode
{
    Off = 0,
    Advanced = 1,
    SvpFlow = 2
}
