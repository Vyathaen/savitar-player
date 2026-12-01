using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;

namespace SavitarPlayer.Services;

/// <summary>
/// The one download automatic subtitles and translation need: the speech model
/// (base.en) and the 202-language NLLB-200 model in a single archive.
///
/// Model-by-model downloads made the card a menu of decisions before anything
/// worked: the weights, then the translator, each with its own size and its own
/// wait. 0.53.0 carried all four models; 0.54.0 keeps only base.en, because the
/// top of the ladder cost most of a gigabyte of memory for a few points of word
/// error fewer. One button, one 0.74 GB wait, everything the player can run.
///
/// The archive is verified against its published SHA-256 before a byte of it is
/// extracted, and every file it promises has to be on disk afterwards, so a
/// truncated fetch never leaves a half-installed pack.
/// </summary>
public static class SubtitlesPackService
{
    public const string PackFile = "subtitles-pack.zip";

    /// <summary>Size of the published archive.</summary>
    public const long PackBytes = 795_316_855L;

    /// <summary>The archive's published SHA-256.</summary>
    public const string PackSha256 =
        "da7f0508bc1867f2d063ff959e65fd95551efe9c3284a07a11fa7e149377b2a7";

    /// <summary>The translation model's files and the size each must arrive at.</summary>
    public static readonly IReadOnlyList<(string Name, long Bytes)> TranslationFiles = new[]
    {
        ("model.bin", 622_595_991L),
        ("config.json", 159L),
        ("sentencepiece.bpe.model", 4_852_054L),
        ("shared_vocabulary.txt", 2_568_098L),
        ("special_tokens_map.json", 3_548L),
        ("tokenizer.json", 17_331_176L),
        ("tokenizer_config.json", 564L)
    };

    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("SavitarPlayer/1.0");
        return client;
    }

    public static string PackUrl => AsrCatalog.UrlRoot + PackFile;

    /// <summary>Where the archive itself is staged while it downloads.</summary>
    public static string PackFolder => Path.Combine(AsrService.PackagesFolder, "subtitles");

    public static string PackPath => Path.Combine(PackFolder, PackFile);

    public static string SizeLabel => AsrCatalog.FormatBytes(PackBytes);

    /// <summary>True when the speech model is on disk.</summary>
    public static bool SpeechInstalled => AsrService.IsInstalled(AsrCatalog.Model);

    /// <summary>True when the translator's model files are on disk.</summary>
    public static bool TranslationInstalled => TranslationFiles.All(file =>
        File.Exists(Path.Combine(TranslationService.ModelFolder, file.Name)));

    /// <summary>True when the card has nothing left to fetch.</summary>
    public static bool Installed => SpeechInstalled && TranslationInstalled;

    /// <summary>What is still missing, for the card's status line.</summary>
    public static string Missing => Installed
        ? string.Empty
        : !SpeechInstalled && !TranslationInstalled
            ? "the speech models and the translator"
            : !SpeechInstalled
                ? "the speech models"
                : "the translator";

    /// <summary>
    /// Downloads the pack, verifies it, and unpacks the model into
    /// <c>packages\asr\models</c> and the translator into
    /// <c>packages\translate\model</c>. The archive is removed afterwards: the
    /// installed files are the same bytes and a second copy is not a
    /// feature.
    /// </summary>
    public static async Task DownloadAsync(
        IProgress<(long Done, long Total)>? progress,
        CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(PackFolder);
        Directory.CreateDirectory(AsrService.ModelsFolder);
        Directory.CreateDirectory(TranslationService.ModelFolder);

        var partial = PackPath + ".part";
        AppLog.Write($"subtitles pack: downloading {PackFile} ({SizeLabel})");

        try
        {
            await PackDownload.DownloadAsync(Http, PackUrl, partial, PackBytes,
                AsrService.StallTimeout, progress, cancellationToken);

            var hash = await HashFileAsync(partial, cancellationToken);
            if (!string.Equals(hash, PackSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(
                    "the pack did not match its published SHA-256, so it was discarded");

            Extract(partial);
            if (!Installed)
                throw new InvalidDataException("the pack did not carry every file it promises");

            AppLog.Write("subtitles pack: installed the speech model and the translation model");
        }
        finally
        {
            try
            {
                if (File.Exists(partial))
                    File.Delete(partial);
            }
            catch (Exception ex)
            {
                AppLog.Write("subtitles pack: could not remove the archive - " + ex.Message);
            }
        }
    }

    /// <summary>
    /// Copies the archive's entries into the folders the player reads. An entry
    /// named <c>asr\…</c> is recogniser weights, <c>translate\…</c> is the
    /// translator's model; anything else is ignored rather than written somewhere
    /// unexpected.
    /// </summary>
    private static void Extract(string archive)
    {
        using var zip = ZipFile.OpenRead(archive);
        foreach (var entry in zip.Entries)
        {
            if (entry.FullName.EndsWith('/') || entry.Length == 0)
                continue;

            var name = Path.GetFileName(entry.FullName);
            string folder;
            if (entry.FullName.StartsWith("asr/", StringComparison.OrdinalIgnoreCase))
                folder = AsrService.ModelsFolder;
            else if (entry.FullName.StartsWith("translate/", StringComparison.OrdinalIgnoreCase))
                folder = TranslationService.ModelFolder;
            else
                continue;

            entry.ExtractToFile(Path.Combine(folder, name), overwrite: true);
        }
    }

    /// <summary>
    /// Hashes the archive as it streams past: a 1.8 GB file is never held in one
    /// array, so verifying the pack does not cost gigabytes of RAM.
    /// </summary>
    private static async Task<string> HashFileAsync(string path, CancellationToken cancellationToken)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.Read, 1 << 20, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var buffer = new byte[1 << 20];
        while (true)
        {
            var read = await stream.ReadAsync(buffer, cancellationToken);
            if (read <= 0)
                break;
            hash.AppendData(buffer, 0, read);
        }

        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }
}
