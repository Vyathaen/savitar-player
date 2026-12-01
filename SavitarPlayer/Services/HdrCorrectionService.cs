using System.Globalization;

namespace SavitarPlayer.Services;

/// <summary>
/// Applies the HDR→SDR display transform for PQ and HLG video: the ST 2094-40
/// per-scene curve (the BT.2390 reference curve in older rounds), a perceptual
/// BT.2020→BT.709 gamut map, and the panel's own peak instead of a fixed 300
/// nits. No trailing shader runs: the tone map is neutral by measurement (see
/// <see cref="HdrPlan"/>), so the warm white-point trim it used to carry was a
/// bias rather than a correction. SDR files are left on mpv's defaults.
/// </summary>
public sealed class HdrCorrectionService
{
    /// <summary>
    /// The card's <c>stream:</c> line: what the playing file actually carries,
    /// from mpv's <c>video-params</c>. It describes the stream rather than a list
    /// of "supported formats", because a support list is a claim the player cannot
    /// check per file - a DV title and an HDR10 title read identically there, while
    /// here each says what it is. A PQ stream without the Dolby Vision matrix is
    /// called HDR10 even when the file also carries HDR10+ metadata: the base layer
    /// is what the map consumes, and nothing exposes the dynamic metadata to claim.
    /// </summary>
    public static string DescribeStream(string? matrix, string? gamma, string? primaries)
    {
        var transfer = (gamma ?? string.Empty).Trim();
        var space = (matrix ?? string.Empty).Trim();
        if (transfer.Length == 0 && space.Length == 0)
            return string.Empty;

        var dolbyVision = space.Equals("dolbyvision", StringComparison.OrdinalIgnoreCase);
        var parts = new List<string>();

        if (dolbyVision)
            parts.Add("Dolby Vision");
        else if (IsHdrTransfer(transfer) && !transfer.Equals("hlg", StringComparison.OrdinalIgnoreCase)
                 && !transfer.Equals("arib-std-b67", StringComparison.OrdinalIgnoreCase))
            parts.Add("HDR10");
        else if (IsHdrTransfer(transfer))
            parts.Add("HLG");
        else
            parts.Add("SDR");

        // PQ is the transfer behind both HDR10 and DV's base layer, so it is worth
        // saying; HLG is already the name above and would otherwise repeat.
        if (transfer.Equals("pq", StringComparison.OrdinalIgnoreCase))
            parts.Add("PQ");

        var primariesName = PrimariesLabel(primaries);
        if (primariesName.Length > 0)
            parts.Add(primariesName);

        return string.Join(" · ", parts);
    }

    private static string PrimariesLabel(string? primaries) =>
        (primaries ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "bt.2020" or "bt.2020-ncl" or "bt2020" => "BT.2020",
            "bt.709" => "BT.709",
            "display-p3" => "P3",
            "" or "auto" or "unknown" => string.Empty,
            var other => other.ToUpperInvariant()
        };

    public static bool IsHdrTransfer(string? gamma)
    {
        if (string.IsNullOrWhiteSpace(gamma))
            return false;

        return gamma.Equals("pq", StringComparison.OrdinalIgnoreCase)
            || gamma.Equals("st2084", StringComparison.OrdinalIgnoreCase)
            || gamma.Equals("smpte2084", StringComparison.OrdinalIgnoreCase)
            || gamma.Equals("hlg", StringComparison.OrdinalIgnoreCase)
            || gamma.Equals("arib-std-b67", StringComparison.OrdinalIgnoreCase);
    }

    public async Task ApplyAsync(MpvClient mpv, bool hdrContent, HdrPlan.Result plan)
    {
        try
        {
            var capability = plan.Display;
            var peak = Math.Round(capability.PeakNits).ToString(CultureInfo.InvariantCulture);
            var white = Math.Round(capability.SdrWhiteNits).ToString(CultureInfo.InvariantCulture);
            var contrast = double.IsPositiveInfinity(capability.Contrast)
                ? "inf"
                : Math.Round(capability.Contrast).ToString(CultureInfo.InvariantCulture);

            if (!hdrContent)
            {
                await mpv.SetPropertyAsync("target-colorspace-hint", "no");
                await ResetToneMappingAsync(mpv);
                return;
            }

            if (plan.Passthrough)
            {
                // Off / Passthrough: keep the PQ swapchain when the desktop is
                // already in HDR, and leave every colour option at mpv's default
                // so no target capability is used. On an SDR desktop the hint
                // must stay off: claiming an HDR surface there is what made the
                // old Off mode look dark and flat.
                await mpv.SetPropertyAsync("target-colorspace-hint", plan.NativeHdr ? "yes" : "no");
                await ResetToneMappingAsync(mpv);
                return;
            }

            // An HDR desktop keeps the HDR swapchain whatever the mode is; an SDR
            // one must drop it, or the display keeps seeing HDR metadata while
            // mpv tone-maps to SDR.
            await mpv.SetPropertyAsync("target-colorspace-hint", plan.NativeHdr ? "yes" : "no");

            if (plan.Correction)
            {
                // Same values as the launch options in MpvClient, and for the same
                // measured reasons. An HDR desktop is its own destination: bt.2390
                // measured 31.7 on an 18-nit patch there (the untouched signal is
                // 18.0) because against a PQ target it runs its EETF over the
                // content's 4000-nit range. Dynamic therefore adds no curve on an
                // HDR output; it only hands mpv the panel's own peak/contrast.
                if (plan.NativeHdr)
                {
                    await mpv.SetPropertyAsync("target-peak", peak);
                    await mpv.SetPropertyAsync("target-contrast", contrast);
                    await mpv.SetPropertyAsync("hdr-reference-white", white);
                    await mpv.SetPropertyAsync("tone-mapping", "auto");
                    await mpv.SetPropertyAsync("tone-mapping-param", "default");
                    await mpv.SetPropertyAsync("hdr-compute-peak", "auto");
                    // The destination gamut is already the signal's, so clip
                    // leaves in-gamut colour alone instead of re-desaturating.
                    await mpv.SetPropertyAsync("gamut-mapping-mode", "clip");
                    await mpv.SetPropertyAsync("target-trc", "auto");
                    await mpv.SetPropertyAsync("target-prim", "auto");
                }
                else
                {
                    await mpv.SetPropertyAsync("tone-mapping", "st2094-40");
                    await mpv.SetPropertyAsync("tone-mapping-param", "default");
                    await mpv.SetPropertyAsync("hdr-compute-peak", false);
                    await mpv.SetPropertyAsync("gamut-mapping-mode", "perceptual");
                    await mpv.SetPropertyAsync("target-peak", peak);
                    await mpv.SetPropertyAsync("target-contrast", contrast);
                    await mpv.SetPropertyAsync("hdr-reference-white", white);
                    await mpv.SetPropertyAsync("target-trc", "gamma2.2");
                    await mpv.SetPropertyAsync("target-prim", "bt.709");
                }

                await mpv.SetPropertyAsync("target-gamut", "auto");
                await mpv.SetPropertyAsync("icc-profile-auto", false);
                await mpv.SetPropertyAsync("icc-profile", "");
                return;
            }

            // Neither Off nor Dynamic: nothing of the colour stage applies.
            await mpv.SetPropertyAsync("target-colorspace-hint", "no");
            await ResetToneMappingAsync(mpv);
        }
        catch
        {
            // Tone mapping is best-effort; playback must continue.
        }
    }

    private static async Task ResetToneMappingAsync(MpvClient mpv)
    {
        await mpv.SetPropertyAsync("tone-mapping", "auto");
        await mpv.SetPropertyAsync("tone-mapping-param", "default");
        await mpv.SetPropertyAsync("target-peak", "auto");
        await mpv.SetPropertyAsync("hdr-compute-peak", "auto");
        await mpv.SetPropertyAsync("gamut-mapping-mode", "auto");
        await mpv.SetPropertyAsync("target-trc", "auto");
        await mpv.SetPropertyAsync("target-prim", "auto");
        await mpv.SetPropertyAsync("target-gamut", "auto");
        await mpv.SetPropertyAsync("target-contrast", "auto");
        await mpv.SetPropertyAsync("hdr-reference-white", "auto");
        await mpv.SetPropertyAsync("icc-profile-auto", false);
        await mpv.SetPropertyAsync("icc-profile", "");
    }
}
