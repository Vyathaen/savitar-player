namespace SavitarPlayer.Services;

/// <summary>The video codec a re-encoded clip is written with. The lossless
/// Original tier stream-copies and ignores this, so the choice only matters
/// when the clip is re-encoded (a downscale tier, or frame-accurate at
/// Original). H.264 is 8-bit for compatibility; HEVC and AV1 are Main 10,
/// which is where the modern hardware and software encoders do their best
/// work on a 4K source.</summary>
public enum ExportCodec
{
    H264,
    Hevc10,
    Av1_10,
}
