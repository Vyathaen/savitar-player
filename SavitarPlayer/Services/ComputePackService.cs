using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace SavitarPlayer.Services;

/// <summary>Which vendor runtime a compute pack carries.</summary>
public enum ComputePackEngine
{
    None,
    Rocm,
    Cuda
}

/// <summary>The GPU vendor the Vulkan device list reported.</summary>
public enum ComputePackVendor
{
    Unknown,
    Amd,
    Nvidia,
    Intel,
    Other
}

/// <summary>
/// The GPU the offer is decided from: the vendor the Vulkan probe reported, the
/// card's own name, and the two PCI fields the ROCm deny list reads. All four
/// come from <see cref="VulkanProbe.Selected"/>; none of them is guessed.
/// </summary>
public sealed record GpuInfo(
    ComputePackVendor Vendor,
    string Name,
    uint DeviceId,
    int DeviceType)
{
    public static readonly GpuInfo Unknown = new(ComputePackVendor.Unknown, string.Empty, 0, 0);
}

/// <summary>One published archive: where it lives, how big it is, what it must hash to.</summary>
public sealed record ComputePackAsset(
    string FileName,
    string EngineLabel,
    string Url,
    long Bytes,
    string Sha256)
{
    public string SizeLabel => ComputePackService.FormatBytes(Bytes);
}

/// <summary>What the frame-generation card needs to draw the pack row.</summary>
public sealed record ComputePackState(
    bool CardVisible,
    ComputePackVendor Vendor,
    ComputePackEngine Engine,
    string GpuName,
    string Folder,
    bool Installed,
    string Headline,
    string Detail,
    ComputePackAsset? Asset,
    bool CanDownload,
    ComputePackEngine InstalledRuntime = ComputePackEngine.None);

/// <summary>
/// The optional PyTorch compute pack: the vendor runtime (ROCm or CUDA), torch,
/// numpy and vsrife with its 4.25 weights, downloaded as one archive and
/// extracted <b>beside the player executable</b> as <c>compute-pack\</c>.
///
/// Two rules shape this class:
/// - the pack is chosen from the GPU the frame generator actually runs on (the
///   Vulkan device <see cref="VulkanProbe"/> picks), never from a vendor string
///   in a file name;
/// - a pack that is already on disk is never offered again. A manual install is
///   the same thing as a downloaded one, so detection looks at the folder, not
///   at any marker this code wrote.
///
/// The archive is verified against the published SHA-256 before it is opened,
/// because a corrupt 1.6 GB download would otherwise fail as a missing DLL much
/// later, inside the engine.
/// </summary>
public static class ComputePackService
{
    public const string FolderName = "compute-pack";

    /// <summary>
    /// Everything downloaded lives under one folder beside the player, so the
    /// install stays a short list: <c>packages\compute-pack</c> and
    /// <c>packages\asr</c>. The archive itself still carries the pack under a
    /// bare <c>compute-pack\</c>, which is why <see cref="FolderName"/> remains
    /// the name checked inside a zip and the name older installs used.
    /// </summary>
    public const string PackagesFolderName = "packages";

    public static string InstallSubpath => Path.Combine(PackagesFolderName, FolderName);
    public const string ReleaseUrl =
        "https://github.com/Vyathaen/rife-torch-pack/releases/download/pack-2026-11-25/";

    /// <summary>vapoursynth is supplied by the player, so it can be absent here.</summary>
    private static readonly string[] RequiredFiles =
    {
        Path.Combine("torch", "__init__.py"),
        Path.Combine("numpy", "__init__.py"),
        Path.Combine("vsrife", "models", "flownet_v4.25.pkl")
    };

    /// <summary>
    /// How long the download may go without receiving a single byte before it is
    /// treated as dead. A 1.6 GB file over a bad link pauses; it does not stop
    /// forever, so silence - not total duration - is what is timed. Total time is
    /// unbounded on purpose: a slow line is allowed to finish, a stopped one is
    /// not allowed to hang the card until the app restarts.
    /// </summary>
    public static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(30);

    private static readonly HttpClient Http = CreateClient();

    // The GPU is probed once; the folder is re-checked on every call so a pack
    // the user copied in by hand appears without restarting the player. Only its
    // size is cached, because summing 15,000 files is not a per-refresh cost.
    private static GpuInfo? _gpu;

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("SavitarPlayer/1.0");
        return client;
    }

    public static ComputePackVendor VendorFromId(uint vendorId) => vendorId switch
    {
        0x1002 => ComputePackVendor.Amd,
        0x10DE => ComputePackVendor.Nvidia,
        0x8086 => ComputePackVendor.Intel,
        0 => ComputePackVendor.Unknown,
        _ => ComputePackVendor.Other
    };

    public static ComputePackEngine EngineFor(ComputePackVendor vendor) => vendor switch
    {
        ComputePackVendor.Amd => ComputePackEngine.Rocm,
        ComputePackVendor.Nvidia => ComputePackEngine.Cuda,
        _ => ComputePackEngine.None
    };

    /// <summary>The label the card shows for a runtime.</summary>
    public static string EngineLabelOf(ComputePackEngine engine) => engine switch
    {
        ComputePackEngine.Rocm => "ROCm 10.2",
        ComputePackEngine.Cuda => "CUDA 13",
        _ => "PyTorch"
    };

    /// <summary>
    /// Which runtime a folder actually holds, read from its files rather than
    /// from the name it was downloaded under: a hand-copied pack has no marker.
    /// None means "not recognised", which is not the same as "unusable" - the
    /// caller decides, and the engine switch treats it as Vulkan.
    /// </summary>
    public static ComputePackEngine RuntimeInFolder(string folder)
    {
        try
        {
            if (Directory.Exists(Path.Combine(folder, "_rocm_sdk_core")))
                return ComputePackEngine.Rocm;
            if (File.Exists(Path.Combine(folder, "torch", "lib", "torch_cuda.dll")))
                return ComputePackEngine.Cuda;
            if (File.Exists(Path.Combine(folder, "torch", "_C.pyd")) &&
                Directory.Exists(Path.Combine(folder, "torch", "lib")))
                return ComputePackEngine.None;
            return ComputePackEngine.None;
        }
        catch (Exception)
        {
            return ComputePackEngine.None;
        }
    }

    /// <summary>The published archive for an engine, or null when there is none.</summary>
    public static ComputePackAsset? AssetFor(ComputePackEngine engine) => engine switch
    {
        ComputePackEngine.Rocm => new ComputePackAsset(
            "compute-pack-rocm10.2.zip",
            "ROCm 10.2",
            ReleaseUrl + "compute-pack-rocm10.2.zip",
            1_693_727_350,
            "3462a09b8ccca44a67ee90ab64fd3cd637fd8e62a32368f04f7674244a8a7a22"),
        ComputePackEngine.Cuda => new ComputePackAsset(
            "compute-pack-cuda13.zip",
            "CUDA 13",
            ReleaseUrl + "compute-pack-cuda13.zip",
            1_912_339_694,
            "bc5871e6e32f4e5121a412400f11cb605d6895f64f97ef39645a62dd3812d3cd"),
        _ => null
    };

    /// <summary>Where the player looks for the pack: its own folder first.</summary>
    public static string PlayerFolder => AppContext.BaseDirectory.TrimEnd(
        Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    public static string DefaultFolder => Path.Combine(PlayerFolder, InstallSubpath);

    /// <summary>
    /// Where the pack is downloaded to and extracted into. The player's own
    /// folder when this process can write there, otherwise the per-user copy -
    /// a Program Files install is read-only for a standard user, and the pack
    /// used to be pointed at the install folder regardless, so the download
    /// died on `access denied` and Quality never got its PyTorch engine
    /// (2026-11-29). The probe is made on the folder the pack itself needs,
    /// not on the install root: a root that happens to be writable says
    /// nothing about `packages\compute-pack`.
    /// </summary>
    public static string InstallTarget(string playerFolder)
    {
        var beside = Path.Combine(playerFolder, InstallSubpath);

        // Detect() runs on every UI refresh and this probe touches the disk, so
        // the verdict is kept per install folder. The cache is dropped by
        // Refresh(), which every install and every manual copy ends with.
        if (_writable is not { } known ||
            !string.Equals(known.Folder, playerFolder, StringComparison.OrdinalIgnoreCase))
        {
            _writable = (playerFolder, IsWritable(beside));
        }

        return _writable!.Value.Writable ? beside : Path.Combine(UserFolder, InstallSubpath);
    }

    private static (string Folder, bool Writable)? _writable;

    /// <summary>
    /// The folder holding a usable pack, or null. The player's own folder wins,
    /// then the per-user copy (where a read-only install directory sends it),
    /// and one level of nesting is accepted because "extract here" on the zip
    /// inside <c>compute-pack\</c> is an easy mistake.
    /// </summary>
    public static string? ResolveInstalled(string playerFolder)
    {
        foreach (var root in new[]
                 {
                     Path.Combine(playerFolder, InstallSubpath),
                     Path.Combine(UserFolder, InstallSubpath),
                     // An install from before the packages folder was introduced:
                     // the pack beside the player is still recognised.
                     Path.Combine(playerFolder, FolderName),
                     Path.Combine(UserFolder, FolderName)
                 })
        {
            var resolved = ResolvePackRoot(root);
            if (resolved is not null)
                return resolved;
        }

        return null;
    }

    /// <summary>True when <paramref name="root"/> itself holds the pack's files.</summary>
    public static bool LooksInstalled(string root)
    {
        try
        {
            return RequiredFiles.All(file => File.Exists(Path.Combine(root, file)));
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// The pack under <paramref name="root"/>, accepting the extra nesting that
    /// "extract here" inside <c>compute-pack\</c> produces.
    /// </summary>
    public static string? ResolvePackRoot(string root)
    {
        if (LooksInstalled(root))
            return root;

        var nested = Path.Combine(root, FolderName);
        return LooksInstalled(nested) ? nested : null;
    }

    /// <summary>Size of an installed pack, in bytes. Walks the tree once.</summary>
    public static long MeasureFolder(string root)
    {
        try
        {
            return Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                .Sum(file =>
                {
                    try
                    {
                        return new FileInfo(file).Length;
                    }
                    catch (Exception)
                    {
                        return 0L;
                    }
                });
        }
        catch (Exception)
        {
            return 0L;
        }
    }



    private static GpuInfo ReadGpu()
    {
        var device = VulkanProbe.Selected;
        return device is null
            ? GpuInfo.Unknown
            : new GpuInfo(VendorFromId(device.VendorId), device.Name,
                device.DeviceId, device.DeviceType);
    }

    /// <summary>
    /// Whether the ROCm pack can run on the Radeon this machine has.
    ///
    /// The rule is a deny list and never an allow list: a card this build has
    /// never heard of is offered the pack, so a Radeon released after this build
    /// is not shut out of it. Only silicon ROCm 10.2 provably cannot drive is
    /// refused - GCN (Polaris, Vega, Radeon VII, Fury) and RDNA 1 - plus an
    /// integrated Radeon, which the Windows runtime does not address at all.
    ///
    /// Two signals, because neither is complete. The PCI device id names the
    /// silicon exactly, and is the one that decides; the marketing name catches
    /// an old card whose id came back as zero (a loader that chained nothing
    /// still reports a name). Both are read only for known-old patterns, so an
    /// unfamiliar card of either kind passes through both.
    ///
    /// <paramref name="reason"/> is the sentence the card and the log carry when
    /// the answer is no, and names the card so a wrong call is reportable.
    /// </summary>
    public static bool PackRunsOn(
        ComputePackVendor vendor, uint deviceId, int deviceType, string name, out string reason)
    {
        reason = string.Empty;

        // CUDA's own gate is the driver, which the pack checks on its first run;
        // nothing here can refuse an NVIDIA card, and no other vendor is offered
        // a pack at all.
        if (vendor != ComputePackVendor.Amd)
            return true;

        // Vulkan's VK_PHYSICAL_DEVICE_TYPE_INTEGRATED_GPU.
        if (deviceType == 1)
        {
            reason = "ROCm does not run on an integrated Radeon, so Quality uses the Vulkan engine";
            return false;
        }

        // GCN in one range: Oland, Hawaii, Tonga, Polaris 10/11/12/20/21/22/30
        // and Vega 10/12/20 all sit between 0x6600 and 0x6FFF. RDNA starts at
        // 0x7310, so nothing newer can be caught here.
        if (deviceId is >= 0x6600 and <= 0x6FFF)
        {
            reason = $"this Radeon (pci 1002:{deviceId:x4}) is GCN, which the pack does not run";
            return false;
        }

        // Fiji (0x7300) and RDNA 1 (Navi 10/12/14, 0x7310-0x7367). RDNA 2 starts
        // at 0x73A0, so the bound below stops well short of anything current.
        if (deviceId is >= 0x7300 and <= 0x739F)
        {
            reason = $"this Radeon (pci 1002:{deviceId:x4}) is RDNA 1, which the pack does not run";
            return false;
        }

        if (LooksLikeOldRadeon(name))
        {
            reason = $"\"{name}\" is a Radeon from before RDNA 2, which the pack does not run";
            return false;
        }

        return true;
    }

    /// <summary>
    /// The names AMD gives its pre-RDNA-2 cards. Every alternative is a shape no
    /// RDNA 2 card can produce - RX 460 to RX 590, RX 5300 to RX 5700, Vega,
    /// Radeon VII, Fury and Nano, Radeon R5/R7/R9, the GCN Pro WX cards and HD
    /// 5000-8000 - so a card with a name this build has not seen matches none of
    /// them and keeps its offer.
    /// </summary>
    private static bool LooksLikeOldRadeon(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return false;

        return OldRadeonNames.IsMatch(name);
    }

    private static readonly Regex OldRadeonNames = new(
        @"\bRX\s*[45]\d{2}\b" +                    // Polaris: RX 460 - RX 590
        @"|\bRX\s*[45]\d{3}\b" +                   // RDNA 1: RX 5300 - RX 5700
        @"|\bVEGA\b" +                              // RX Vega 56/64, Vega 8/11 APUs
        @"|\bRADEON\s+VII\b" +                      // gfx906
        @"|\bFURY\b|\bNANO\b" +                     // Fiji
        @"|\bRADEON\s+(?:\(TM\)\s+)?R\d{1,2}\b" +  // Radeon R5/R7/R9
        @"|\bRADEON\s+PRO\s+WX\b" +                 // GCN workstation cards
        @"|\bHD\s+[5-8]\d{3}\b",                    // pre-GCN
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>Per-user copy, used when the player folder cannot be written.</summary>
    public static string UserFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "SavitarPlayer");

    /// <summary>
    /// Reads the GPU, the installed folder and the matching archive. Cached,
    /// because it is read from a UI refresh; <c>Refresh</c> drops the cache.
    /// </summary>
    public static ComputePackState Detect()
    {
        // A probe that cannot name the GPU yet is not an answer: only a known
        // vendor is cached, so a refresh that ran before the device was ready
        // does not pin the card to "no pack" for the rest of the session. The
        // case that bit was a mode switch whose two refreshes disagreed about
        // whether anything was offered (0.60.44).
        if (_gpu is null || _gpu.Vendor == ComputePackVendor.Unknown)
        {
            var probed = ReadGpu();
            if (probed.Vendor != ComputePackVendor.Unknown)
                _gpu = probed;
        }

        var gpu = _gpu ?? GpuInfo.Unknown;
        var vendor = gpu.Vendor;
        var gpuName = gpu.Name;
        var engine = EngineFor(vendor);
        // The gate is here, not in EngineFor: the engine is what the filter would
        // build, and the archive is whether this machine can run it. A Radeon
        // that cannot run ROCm keeps the engine and loses the offer, so a Polaris
        // or Vega card is never sent after 1.6 GB it has no way to use.
        var runsHere = PackRunsOn(vendor, gpu.DeviceId, gpu.DeviceType, gpuName, out var refusal);
        var asset = runsHere ? AssetFor(engine) : null;
        var installedAt = ResolveInstalled(PlayerFolder);

        ComputePackState state;
        if (installedAt is not null)
        {
            // No size: the installed badge does not need one. It used to walk the
            // whole pack to print the folder's byte count, which is 4.4 GB and
            // 18,199 files here - 562 ms of directory I/O on the UI thread, paid
            // by whatever painted the card first, and therefore by the click that
            // opened the sidebar. The size the viewer cares about is the archive's,
            // and that is already known from the manifest (0.60.75).
            var runtime = RuntimeInFolder(installedAt);
            var label = installedAt.StartsWith(PlayerFolder, StringComparison.OrdinalIgnoreCase)
                ? "in the player folder"
                : "in AppData";
            // The badge already carries the size, so the headline is just which
            // runtime is installed.
            var engineText = runtime == ComputePackEngine.None
                ? "PyTorch engine"
                : EngineLabelOf(runtime);
            state = new ComputePackState(
                CardVisible: true,
                vendor,
                engine,
                gpuName,
                installedAt,
                Installed: true,
                Headline: $"Installed · {engineText}",
                Detail: $"Found {label}. Quality runs on it by itself; the engine row above switches back to Vulkan.",
                Asset: asset,
                CanDownload: false,
                InstalledRuntime: runtime);
        }
        else if (asset is null)
        {
            var why = vendor switch
            {
                ComputePackVendor.Intel =>
                    "This GPU has no compute pack: the shipped Vulkan engine already runs on it.",
                ComputePackVendor.Unknown =>
                    "The player could not identify the GPU, so it cannot choose a pack. Install one by hand into the player folder if you know which one fits.",
                ComputePackVendor.Amd when !runsHere =>
                    "No compute pack for this Radeon: " + refusal + ".",
                _ =>
                    "No compute pack is published for this GPU, so Quality stays on the Vulkan engine."
            };
            // Nothing to install and nothing installed: the card stays out of
            // the way rather than repeating "not available" on every Intel
            // laptop. The reason is kept in the state for the log and for a
            // future "why is there no pack" line.
            AppLog.Write("compute pack: not offered - " + why);
            state = new ComputePackState(
                CardVisible: false, vendor, engine, gpuName,
                Path.Combine(PlayerFolder, InstallSubpath), Installed: false,
                Headline: "Not available for this GPU", Detail: why, Asset: null,
                CanDownload: false);
        }
        else
        {
            // What the pack buys and what it needs, in that order, from the
            // runtimes' own tables rather than from what one machine happened to
            // run: ROCm 10.2 asks for RDNA 2 (gfx1030) or newer and Adrenalin
            // 26.11.2+, CUDA 13 for compute capability 7.5 (Turing - an RTX 20 or
            // GTX 16 card) and an R580 driver.
            var why = engine == ComputePackEngine.Rocm
                ? "42 % less time per frame at 4K than Vulkan. Needs a Radeon RX 6000 series or newer and Adrenalin 26.11.2 or newer."
                : "Quality on CUDA instead of Vulkan. Needs an RTX 20 series or newer and an R580 driver · not measured yet.";
            state = new ComputePackState(
                CardVisible: true, vendor, engine, gpuName,
                // Where a click will actually put it: the install folder only
                // while it is writable, the per-user copy otherwise.
                InstallTarget(PlayerFolder), Installed: false,
                Headline: $"Boost Performance · {asset.EngineLabel}",
                Detail: why, Asset: asset, CanDownload: true);
        }

        return state;
    }

    /// <summary>Drops the detection cache after an install or a manual copy.</summary>
    public static void Refresh()
    {
        _gpu = null;
        _writable = null;
    }

    /// <summary>
    /// Downloads, verifies and extracts one archive. Progress is reported as
    /// (bytes so far, bytes total) roughly every megabyte, on the calling
    /// thread's context.
    /// </summary>
    public static async Task<string> DownloadAsync(
        ComputePackAsset asset,
        string playerFolder,
        IProgress<(long Done, long Total)>? progress,
        CancellationToken cancellationToken = default)
    {
        // The card is not drawn for a machine that cannot run the pack, so this
        // only fires on a stale one: a GPU that changed under a drawn card, or a
        // state cached before the probe answered. An unknown GPU never refuses.
        if (_gpu is { } known &&
            !PackRunsOn(known.Vendor, known.DeviceId, known.DeviceType, known.Name, out var refusal))
            throw new InvalidOperationException("this machine cannot run the compute pack: " + refusal);

        var target = InstallTarget(playerFolder);
        var archive = Path.Combine(Path.GetTempPath(), asset.FileName);

        AppLog.Write($"compute pack: downloading {asset.FileName} ({asset.SizeLabel}) to {target}");
        var total = asset.Bytes;
        try
        {
            // The compute packs are 1.6-1.9 GB and one connection moved 4.4 MB/s
            // here, so they take the same six-connection fetch as the subtitles
            // pack, with the single stream as its own fallback.
            await PackDownload.DownloadAsync(Http, asset.Url, archive, asset.Bytes, StallTimeout,
                progress, cancellationToken);

            // The size is pinned, so a short file is caught before the hash - and
            // ranges make a short file possible in a way a single stream did not.
            var length = new FileInfo(archive).Length;
            if (length != asset.Bytes)
                throw new IOException($"download stopped at {length} of {total} bytes");

            var hash = HashFile(archive);
            if (!string.Equals(hash, asset.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(
                    "the download did not match its published SHA-256, so it was discarded");

            // The archive carries its own `compute-pack\` root, so extraction
            // starts one level up - in `packages\` - which is what puts the
            // files at `packages\compute-pack\` and keeps the reported folder,
            // the marker and the detected folder the same path.
            Extract(archive, Directory.GetParent(target)!.FullName);
        }
        finally
        {
            DiscardArchive(archive);
        }

        var installed = ResolvePackRoot(target) ?? target;
        WriteMarker(installed, asset);
        AppLog.Write($"compute pack: installed {asset.FileName} into {installed}");
        Refresh();
        return installed;
    }

    /// <summary>
    /// Copies <paramref name="source"/> to <paramref name="destination"/>, failing
    /// when a single read brings back nothing for <paramref name="stallTimeout"/>.
    /// The pending read is cancelled on the way out, so the socket is torn down
    /// rather than left holding the file the caller is about to delete.
    /// </summary>
    public static async Task<long> CopyWithStallAsync(
        Stream source,
        Stream destination,
        long expectedTotal,
        IProgress<(long Done, long Total)>? progress,
        TimeSpan stallTimeout,
        CancellationToken cancellationToken = default)
    {
        if (stallTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(stallTimeout));

        var buffer = new byte[1 << 20];
        long done = 0;
        while (true)
        {
            int read;
            using (var stall = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                var pending = source.ReadAsync(buffer, stall.Token).AsTask();
                try
                {
                    read = await pending.WaitAsync(stallTimeout, cancellationToken);
                }
                catch (TimeoutException)
                {
                    stall.Cancel();
                    throw Stalled(stallTimeout);
                }
            }

            if (read <= 0)
                return done;

            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            done += read;
            progress?.Report((done, expectedTotal));
        }
    }

    /// <summary>
    /// Removes the partial download. A cancelled or stalled fetch can be 1.6 GB
    /// of temp file, and Windows can still hold the handle for a moment after the
    /// stream is disposed, so this retries briefly instead of giving up at once.
    /// </summary>
    private static void DiscardArchive(string archive)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                if (!File.Exists(archive))
                    return;
                File.Delete(archive);
                return;
            }
            catch (IOException) when (attempt < 2)
            {
                Thread.Sleep(120);
            }
            catch (Exception ex)
            {
                AppLog.Write("compute pack: could not remove the partial download - " + ex.Message);
                return;
            }
        }
    }

    private static IOException Stalled(TimeSpan? stall = null) => new(
        $"the connection stalled for {(stall ?? StallTimeout).TotalSeconds:0} s, so the download was stopped");

    /// <summary>Writable means this process can create the pack folder there.</summary>
    public static bool IsWritable(string folder)
    {
        try
        {
            Directory.CreateDirectory(folder);
            var probe = Path.Combine(folder, ".write-probe");
            using (File.Create(probe, 1, FileOptions.DeleteOnClose))
            {
            }

            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static string HashFile(string path)
    {
        using var stream = File.OpenRead(path);
        using var sha = SHA256.Create();
        return Convert.ToHexString(sha.ComputeHash(stream)).ToLowerInvariant();
    }

    /// <summary>
    /// Extracts only the pack's own entries. Everything else in the archive is
    /// skimmed, and a name that would escape the target directory is refused -
    /// the archive is downloaded, so it is not trusted.
    /// </summary>
    public static void Extract(string archive, string target)
    {
        Directory.CreateDirectory(target);
        var root = Path.GetFullPath(target);
        using var zip = ZipFile.OpenRead(archive);
        foreach (var entry in zip.Entries)
        {
            if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
                continue;

            var name = entry.FullName.Replace('\\', '/');
            var shipped = string.Equals(name, "THIRD-PARTY-NOTICES.txt",
                             StringComparison.OrdinalIgnoreCase)
                          || name.StartsWith("LICENSES/", StringComparison.OrdinalIgnoreCase)
                          || name.StartsWith(FolderName + "/", StringComparison.OrdinalIgnoreCase);
            if (!shipped)
                continue;

            var destination = Path.GetFullPath(Path.Combine(root, name));
            if (!destination.StartsWith(root + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"archive entry escapes the player folder: {name}");

            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            entry.ExtractToFile(destination, overwrite: true);
        }
    }

    private static void WriteMarker(string installed, ComputePackAsset asset)
    {
        try
        {
            var marker = Path.Combine(installed, "installed.json");
            File.WriteAllText(marker,
                "{\n" +
                $"  \"asset\": \"{asset.FileName}\",\n" +
                $"  \"engine\": \"{asset.EngineLabel}\",\n" +
                $"  \"bytes\": {asset.Bytes},\n" +
                $"  \"sha256\": \"{asset.Sha256}\",\n" +
                $"  \"installed\": \"{DateTime.UtcNow:yyyy-MM-ddTHH:mm:ssZ}\"\n" +
                "}\n");
        }
        catch (Exception)
        {
            // The marker is a convenience for the next run, not a requirement.
        }
    }

    /// <summary>Gigabytes, one decimal: the size the release page states.</summary>
    public static string FormatBytes(long bytes)
    {
        const double gb = 1024.0 * 1024.0 * 1024.0;
        const double mb = 1024.0 * 1024.0;
        if (bytes >= gb)
            return $"{bytes / gb:0.0} GB";
        if (bytes >= mb)
            return $"{bytes / mb:0} MB";
        return $"{bytes} bytes";
    }
}
