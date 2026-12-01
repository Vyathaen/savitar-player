using System.Globalization;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;

namespace SavitarPlayer.Services;

/// <summary>
/// One language pack: an id, what it calls itself, and the English strings it
/// translates. Packs are plain JSON so a translator can edit one without a build;
/// the ten shipped ones are embedded in the exe, written out beside the settings
/// on first use, and refreshable from the repository that carries them.
/// </summary>
public sealed class LanguagePack
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string EnglishName { get; init; }
    public required IReadOnlyDictionary<string, string> Strings { get; init; }

    /// <summary>True when the pack came from the assembly rather than the disk.</summary>
    public bool IsEmbedded { get; init; }
}

/// <summary>
/// The interface language. The app is written in English; a pack maps those
/// English strings to another language, and <see cref="UiTranslator"/> walks a
/// window's tree after it loads and swaps every literal it can find. Anything the
/// pack does not translate stays English, which is what keeps a half-finished
/// pack usable rather than half-blank.
///
/// The language to start in is the user's Windows display language - the one
/// signal a first launch has that is about the person rather than the machine -
/// and the choice is then remembered in the settings.
/// </summary>
public static class LocalizationService
{
    /// <summary>Where a pack is refreshed from. A raw file, so no token is ever
    /// needed and the player never holds one.</summary>
    public const string PackBaseUrl =
        "https://raw.githubusercontent.com/Vyathaen/savitar-language-packs/main/packs/";

    /// <summary>The languages the player ships, most spoken first.</summary>
    public static readonly (string Id, string Name, string English)[] Catalog = new[]
    {
        ("en", "English", "English"),
        ("zh", "中文", "Chinese (Mandarin)"),
        ("hi", "हिन्दी", "Hindi"),
        ("es", "Español", "Spanish"),
        ("fr", "Français", "French"),
        ("de", "Deutsch", "German"),
        ("ar", "العربية", "Arabic"),
        ("bn", "বাংলা", "Bengali"),
        ("pt", "Português", "Portuguese"),
        ("ru", "Русский", "Russian"),
        ("pl", "Polski", "Polish"),
        ("bg", "Български", "Bulgarian"),
        ("ur", "اردو", "Urdu")
    };

    /// <summary>
    /// True when the tour is narrated in this language: the question is the tour's
    /// own - a recorded set under Assets\Tour - so the Preferences list cannot
    /// promise a voice the build does not ship, and adding a set is the only step
    /// that turns a language voiced. Every other language runs the tour on its
    /// captions alone (2026-11-28).
    /// </summary>
    public static bool IsVoiced(string? id) => TourScript.NarrationSet(id) is not null;

    private static readonly Dictionary<string, LanguagePack> Packs = new(StringComparer.OrdinalIgnoreCase);

    public static string CurrentId { get; private set; } = "en";

    public static LanguagePack Current { get; private set; } = Empty();

    /// <summary>What the interface should say while a pack is being fetched, or
    /// null when nothing is happening. The empty state shows it.</summary>
    public static string? Notice { get; private set; }

    /// <summary>Raised when the language changed or a pack arrived.</summary>
    public static event EventHandler? Changed;

    public static string Folder => System.IO.Path.Combine(AppPaths.Folder, "languages");

    /// <summary>The pack for an id, or the English fallback.</summary>
    public static LanguagePack Pack(string? id)
        => id is not null && Packs.TryGetValue(id, out var pack) ? pack : Packs.GetValueOrDefault("en") ?? Empty();

    /// <summary>Every language the player can wear, with whether its pack is here.</summary>
    public static IReadOnlyList<(string Id, string Name, string English, bool Available)> Languages()
        => Catalog
            .Select(entry => (entry.Id, entry.Name, entry.English, Packs.ContainsKey(entry.Id)))
            .ToList();

    /// <summary>
    /// Loads the embedded packs, refreshes the saved one from disk, and picks the
    /// language: the saved choice when there is one, otherwise the Windows display
    /// language (and English when that is not one of the ten).
    /// </summary>
    public static void Initialize(string? saved)
    {
        Packs.Clear();
        EnsureFolder();

        foreach (var (id, _, _) in Catalog)
        {
            var pack = ReadEmbedded(id) ?? ReadDisk(id);
            if (pack is not null)
                Packs[id] = pack;
        }

        // A pack dropped beside the settings by a translator wins over the embedded
        // copy, so a new wording can be tried without a build.
        foreach (var path in SafeFiles())
        {
            var pack = ReadFile(path);
            if (pack is not null)
                Packs[pack.Id] = pack;
        }

        var chosen = string.IsNullOrWhiteSpace(saved) ? Detect() : Normalize(saved);
        Apply(chosen, save: false);
    }

    /// <summary>Forces a language for one run - a screenshot, a test - without
    /// touching the settings. Nothing the player ships sets it.</summary>
    public const string LanguageVariable = "SAVITAR_LANGUAGE";

    /// <summary>The language Windows itself is in, if the player ships it.</summary>
    public static string Detect()
    {
        try
        {
            if (Environment.GetEnvironmentVariable(LanguageVariable) is { Length: > 0 } forced)
            {
                var asked = Normalize(forced);
                if (Packs.ContainsKey(asked))
                    return asked;
            }

            var culture = CultureInfo.CurrentUICulture;
            // Chinese is one pack: any of its scripts lands on the same file.
            if (culture.TwoLetterISOLanguageName.Equals("zh", StringComparison.OrdinalIgnoreCase))
                return "zh";

            var id = Normalize(culture.TwoLetterISOLanguageName);
            return Packs.ContainsKey(id) ? id : "en";
        }
        catch
        {
            return "en";
        }
    }

    /// <summary>Switches the interface language. True when it is now active.</summary>
    public static bool Apply(string? id, bool save = true)
    {
        var wanted = Normalize(id);
        if (!Packs.ContainsKey(wanted))
            wanted = "en";

        var changed = !string.Equals(CurrentId, wanted, StringComparison.OrdinalIgnoreCase);
        CurrentId = wanted;
        Current = Pack(wanted);

        if (save)
            OnLanguageChosen?.Invoke(wanted);

        AppLog.Write($"language: {wanted} ({Current.Strings.Count} strings){(changed ? string.Empty : ", unchanged")}");
        if (changed)
            Changed?.Invoke(null, EventArgs.Empty);

        return true;
    }

    /// <summary>Raised with the id the user chose, so the window can persist it
    /// without this service knowing anything about the settings file.</summary>
    public static event Action<string>? OnLanguageChosen;

    /// <summary>The English string in the current language, or the English one
    /// when this pack has no line for it.</summary>
    public static string T(string english)
        => english.Length > 0 && Current.Strings.TryGetValue(english, out var translated) && translated.Length > 0
            ? translated
            : english;

    /// <summary>
    /// A template in the current language, filled in. The English text with
    /// {0}-style slots is the key, so a status line can carry a number and still
    /// read in the pack's language rather than half in English. A pack without the
    /// template falls back to the English one, which formats the same way.
    /// </summary>
    public static string Format(string english, params object?[] args)
    {
        var template = T(english);
        try
        {
            return string.Format(template, args);
        }
        catch (FormatException)
        {
            return template;
        }
    }

    /// <summary>
    /// Fetches a pack from the repository and stores it beside the settings. The
    /// empty state shows a notice while it runs, because on a slow line the wait
    /// is long enough that a silent window looks broken.
    /// </summary>
    public static async Task<bool> DownloadAsync(string? id)
    {
        var wanted = Normalize(id);
        var (_, name, _) = Catalog.First(entry => entry.Id == wanted);

        Notice = string.Format(T("Downloading {0}…"), name);
        Raise();
        var shown = System.Diagnostics.Stopwatch.StartNew();

        try
        {
            using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("SavitarPlayer");

            // The bytes, not the string: a SHA-256 is over what arrived on the wire,
            // and decoding first would hash a re-encoded copy of it. Same rule the
            // two archives follow (2026-11-29).
            var bytes = await http.GetByteArrayAsync($"{PackBaseUrl}{wanted}.json").ConfigureAwait(false);
            if (bytes.Length == 0)
                return false;

            var published = await PublishedHashAsync(http, wanted).ConfigureAwait(false);
            if (published is not null)
            {
                var actual = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
                if (!string.Equals(actual, published, StringComparison.OrdinalIgnoreCase))
                {
                    AppLog.Write($"language: {wanted} arrived as {actual} but the repository publishes " +
                                 $"{published} - discarded");
                    return false;
                }

                AppLog.Write($"language: {wanted} matched its published SHA-256 ({actual})");
            }

            var json = Encoding.UTF8.GetString(bytes);
            if (string.IsNullOrWhiteSpace(json))
                return false;

            var pack = Parse(json, embedded: false);
            if (pack is null || !pack.Id.Equals(wanted, StringComparison.OrdinalIgnoreCase))
                return false;

            EnsureFolder();
            await File.WriteAllTextAsync(System.IO.Path.Combine(Folder, $"{wanted}.json"), json, Encoding.UTF8)
                .ConfigureAwait(false);

            Packs[wanted] = pack;
            AppLog.Write($"language: downloaded {wanted} ({pack.Strings.Count} strings)");
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Write($"language: download of {wanted} failed: {ex.Message}");
            return false;
        }
        finally
        {
            // A line that appears and vanishes inside 200 ms is a flicker, not a
            // notice: hold it long enough to be read either way.
            var left = TimeSpan.FromSeconds(1.5) - shown.Elapsed;
            if (left > TimeSpan.Zero)
                await Task.Delay(left).ConfigureAwait(false);

            Notice = null;
            Raise();
        }
    }

    /// <summary>
    /// The SHA-256 the repository publishes for a pack, or null when it publishes
    /// none.
    ///
    /// A pack is refreshed without a release, so its hash cannot be a constant in
    /// this build the way the compute and subtitles archives are: pinning one here
    /// would mean every corrected string waits for a version bump, which is the one
    /// thing the repository exists to avoid. It is published beside the packs in
    /// <c>packs/manifest.json</c> instead - either {"packs":{"es":"&lt;sha256&gt;"}}
    /// or {"es":"&lt;sha256&gt;"} - and a pack whose bytes do not match is discarded
    /// rather than parsed.
    ///
    /// What that buys has to be stated plainly, because it is less than the archives
    /// get: it catches a corrupted transfer, a truncated file and a stale mirror. It
    /// cannot catch a repository that has itself been rewritten, since whoever can
    /// change a pack can change the manifest with it. Only a value compiled into the
    /// build does that, and it costs the remote refresh. Missing or unreadable
    /// manifest = no hash check, logged, rather than a download that cannot run.
    /// </summary>
    private static async Task<string?> PublishedHashAsync(
        System.Net.Http.HttpClient http, string id)
    {
        try
        {
            var text = await http.GetStringAsync(PackBaseUrl + "manifest.json").ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(text))
                return null;

            using var document = JsonDocument.Parse(text);
            var root = document.RootElement;
            if (root.TryGetProperty("packs", out var packs) && packs.ValueKind == JsonValueKind.Object)
                root = packs;

            if (!root.TryGetProperty(id, out var value) || value.ValueKind != JsonValueKind.String)
            {
                AppLog.Write($"language: the repository publishes no hash for {id}");
                return null;
            }

            var hash = value.GetString();
            if (hash is not { Length: 64 } || !hash.All(Uri.IsHexDigit))
            {
                AppLog.Write($"language: the published hash for {id} is not a SHA-256 - ignored");
                return null;
            }

            return hash.ToLowerInvariant();
        }
        catch (Exception ex)
        {
            AppLog.Write($"language: cannot read the pack manifest ({ex.Message}) - " +
                         "this pack is not hash-checked");
            return null;
        }
    }

    /// <summary>Raises <see cref="Changed"/> on the interface thread: a download
    /// completes on a pool thread, and the window it wakes has to be touched from
    /// the thread that made it (2026-11-28, this threw on the first try).</summary>
    private static void Raise()
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
            Changed?.Invoke(null, EventArgs.Empty);
        else
            dispatcher.BeginInvoke(() => Changed?.Invoke(null, EventArgs.Empty));
    }

    /// <summary>True when the pack is on disk, so it can be worn without a download.</summary>
    public static bool IsInstalled(string? id)
        => id is not null && Packs.ContainsKey(Normalize(id));

    // ---------------------------------------------------------------- packs

    private static string Normalize(string? id)
    {
        var value = (id ?? string.Empty).Trim().ToLowerInvariant();
        return value.Length switch
        {
            0 => "en",
            2 => value,
            _ => value[..2]
        };
    }

    private static LanguagePack? ReadEmbedded(string id)
    {
        try
        {
            var assembly = Assembly.GetExecutingAssembly();
            var name = assembly.GetManifestResourceNames()
                .FirstOrDefault(resource => resource.EndsWith($".Languages.{id}.json", StringComparison.OrdinalIgnoreCase));
            if (name is null)
                return null;

            using var stream = assembly.GetManifestResourceStream(name);
            if (stream is null)
                return null;
            using var reader = new StreamReader(stream, Encoding.UTF8);
            return Parse(reader.ReadToEnd(), embedded: true);
        }
        catch (Exception ex)
        {
            AppLog.Write($"language: embedded {id} is unreadable: {ex.Message}");
            return null;
        }
    }

    private static LanguagePack? ReadDisk(string id)
        => ReadFile(System.IO.Path.Combine(Folder, $"{id}.json"));

    private static IEnumerable<string> SafeFiles()
    {
        try
        {
            return Directory.Exists(Folder) ? Directory.EnumerateFiles(Folder, "*.json").ToList() : Array.Empty<string>();
        }
        catch (IOException)
        {
            return Array.Empty<string>();
        }
    }

    private static LanguagePack? ReadFile(string path)
    {
        try
        {
            return File.Exists(path) ? Parse(File.ReadAllText(path, Encoding.UTF8), embedded: false) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Write($"language: cannot read {System.IO.Path.GetFileName(path)}: {ex.Message}");
            return null;
        }
    }

    /// <summary>Reads one pack. Bad JSON is logged and skipped, so a translator's
    /// half-finished file cannot stop the player starting.</summary>
    public static LanguagePack? Parse(string json, bool embedded)
    {
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });

            var root = document.RootElement;
            var id = root.TryGetProperty("id", out var idValue) ? idValue.GetString() ?? string.Empty : string.Empty;
            if (id.Length == 0)
                return null;

            var name = root.TryGetProperty("name", out var nameValue) ? nameValue.GetString() ?? id : id;
            var english = root.TryGetProperty("english", out var englishValue) ? englishValue.GetString() ?? name : name;

            var strings = new Dictionary<string, string>(StringComparer.Ordinal);
            if (root.TryGetProperty("strings", out var table) && table.ValueKind == JsonValueKind.Object)
            {
                foreach (var entry in table.EnumerateObject())
                {
                    if (entry.Value.ValueKind == JsonValueKind.String)
                        strings[entry.Name] = entry.Value.GetString() ?? string.Empty;
                }
            }

            return new LanguagePack
            {
                Id = Normalize(id),
                Name = name,
                EnglishName = english,
                Strings = strings,
                IsEmbedded = embedded
            };
        }
        catch (JsonException ex)
        {
            AppLog.Write($"language: not valid JSON: {ex.Message}");
            return null;
        }
    }

    private static void EnsureFolder()
    {
        try
        {
            Directory.CreateDirectory(Folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Write($"language: cannot prepare {Folder}: {ex.Message}");
        }
    }

    private static LanguagePack Empty() => new()
    {
        Id = "en",
        Name = "English",
        EnglishName = "English",
        Strings = new Dictionary<string, string>(),
        IsEmbedded = true
    };
}
