namespace SavitarPlayer.Services;

/// <summary>One language the translator can produce, by its FLORES-200 code.</summary>
public sealed record TranslationLanguage(string Code, string Name)
{
    /// <summary>What the picker shows: the name first, the code for the log.</summary>
    public override string ToString() => Name;
}

/// <summary>
/// The 202 languages NLLB-200 was trained on, exactly the code list the model
/// itself carries (202 language tokens in its vocabulary). The names are the
/// model card's own language names; a code with no name would be a code the
/// model cannot produce, so the table and the model agree.
///
/// Sorted by name, because the picker is a list a person reads, not a table a
/// machine indexes.
/// </summary>
public static class TranslationLanguages
{
    /// <summary>The source when the recogniser could not identify one.</summary>
    public const string DefaultSource = "eng_Latn";

    /// <summary>
    /// The recogniser reports a two-letter ISO code; the model wants a
    /// FLORES-200 one. Only the languages the recogniser can identify are here,
    /// and anything missing falls back to English rather than failing.
    /// </summary>
    private static readonly Dictionary<string, string> IsoToFlores = new(StringComparer.OrdinalIgnoreCase)
    {
        ["af"] = "afr_Latn", ["am"] = "amh_Ethi", ["ar"] = "arb_Arab", ["as"] = "asm_Beng",
        ["az"] = "azj_Latn", ["ba"] = "bak_Cyrl", ["be"] = "bel_Cyrl", ["bg"] = "bul_Cyrl",
        ["bn"] = "ben_Beng", ["bo"] = "bod_Tibt", ["bs"] = "bos_Latn", ["ca"] = "cat_Latn",
        ["cs"] = "ces_Latn", ["cy"] = "cym_Latn", ["da"] = "dan_Latn", ["de"] = "deu_Latn",
        ["el"] = "ell_Grek", ["en"] = "eng_Latn", ["es"] = "spa_Latn", ["et"] = "est_Latn",
        ["eu"] = "eus_Latn", ["fa"] = "pes_Arab", ["fi"] = "fin_Latn", ["fo"] = "fao_Latn",
        ["fr"] = "fra_Latn", ["gl"] = "glg_Latn", ["gu"] = "guj_Gujr", ["he"] = "heb_Hebr",
        ["hi"] = "hin_Deva", ["hr"] = "hrv_Latn", ["hu"] = "hun_Latn", ["hy"] = "hye_Armn",
        ["id"] = "ind_Latn", ["is"] = "isl_Latn", ["it"] = "ita_Latn", ["ja"] = "jpn_Jpan",
        ["jv"] = "jav_Latn", ["ka"] = "kat_Geor", ["kk"] = "kaz_Cyrl", ["km"] = "khm_Khmr",
        ["kn"] = "kan_Knda", ["ko"] = "kor_Hang", ["ku"] = "kmr_Latn", ["ky"] = "kir_Cyrl",
        ["la"] = "lat_Latn", ["lb"] = "ltz_Latn", ["lo"] = "lao_Laoo", ["lt"] = "lit_Latn",
        ["lv"] = "lvs_Latn", ["mg"] = "plt_Latn", ["mi"] = "mri_Latn", ["mk"] = "mkd_Cyrl",
        ["ml"] = "mal_Mlym", ["mn"] = "khk_Cyrl", ["mr"] = "mar_Deva", ["ms"] = "zsm_Latn",
        ["mt"] = "mlt_Latn", ["my"] = "mya_Mymr", ["ne"] = "npi_Deva", ["nl"] = "nld_Latn",
        ["nn"] = "nno_Latn", ["no"] = "nob_Latn", ["oc"] = "oci_Latn", ["pa"] = "pan_Guru",
        ["pl"] = "pol_Latn", ["ps"] = "pbt_Arab", ["pt"] = "por_Latn", ["ro"] = "ron_Latn",
        ["ru"] = "rus_Cyrl", ["sa"] = "san_Deva", ["sd"] = "snd_Arab", ["si"] = "sin_Sinh",
        ["sk"] = "slk_Latn", ["sl"] = "slv_Latn", ["sn"] = "sna_Latn", ["so"] = "som_Latn",
        ["sq"] = "als_Latn", ["sr"] = "srp_Cyrl", ["su"] = "sun_Latn", ["sv"] = "swe_Latn",
        ["sw"] = "swh_Latn", ["ta"] = "tam_Taml", ["te"] = "tel_Telu", ["tg"] = "tgk_Cyrl",
        ["th"] = "tha_Thai", ["tk"] = "tuk_Latn", ["tl"] = "tgl_Latn", ["tr"] = "tur_Latn",
        ["tt"] = "tat_Cyrl", ["uk"] = "ukr_Cyrl", ["ur"] = "urd_Arab", ["uz"] = "uzn_Latn",
        ["vi"] = "vie_Latn", ["yi"] = "ydd_Hebr", ["yo"] = "yor_Latn", ["zh"] = "zho_Hans",
        ["zu"] = "zul_Latn"
    };

    /// <summary>The FLORES code for a language the recogniser identified.</summary>
    public static string FromIso(string? iso)
    {
        if (string.IsNullOrWhiteSpace(iso))
            return DefaultSource;
        return IsoToFlores.TryGetValue(iso.Trim(), out var flores) ? flores : DefaultSource;
    }

    private const string Table =
        "ace_Arab|Acehnese (Arabic)|ace_Latn|Acehnese (Latin)|acm_Arab|Mesopotamian Arabic|" +
        "acq_Arab|Ta'izzi-Adeni Arabic|aeb_Arab|Tunisian Arabic|afr_Latn|Afrikaans|" +
        "ajp_Arab|South Levantine Arabic|aka_Latn|Akan|als_Latn|Tosk Albanian|amh_Ethi|Amharic|" +
        "apc_Arab|North Levantine Arabic|arb_Arab|Arabic (Modern Standard)|" +
        "ars_Arab|Najdi Arabic|ary_Arab|Moroccan Arabic|arz_Arab|Egyptian Arabic|" +
        "asm_Beng|Assamese|ast_Latn|Asturian|awa_Deva|Awadhi|ayr_Latn|Central Aymara|" +
        "azb_Arab|South Azerbaijani|azj_Latn|North Azerbaijani|bak_Cyrl|Bashkir|" +
        "bam_Latn|Bambara|ban_Latn|Balinese|bel_Cyrl|Belarusian|bem_Latn|Bemba|" +
        "ben_Beng|Bengali|bho_Deva|Bhojpuri|bjn_Arab|Banjar (Arabic)|bjn_Latn|Banjar (Latin)|" +
        "bod_Tibt|Tibetan|bos_Latn|Bosnian|bug_Latn|Buginese|bul_Cyrl|Bulgarian|" +
        "cat_Latn|Catalan|ceb_Latn|Cebuano|ces_Latn|Czech|cjk_Latn|Chokwe|" +
        "ckb_Arab|Central Kurdish|crh_Latn|Crimean Tatar|cym_Latn|Welsh|dan_Latn|Danish|" +
        "deu_Latn|German|dik_Latn|Southwestern Dinka|dyu_Latn|Dyula|dzo_Tibt|Dzongkha|" +
        "ell_Grek|Greek|eng_Latn|English|epo_Latn|Esperanto|est_Latn|Estonian|" +
        "eus_Latn|Basque|ewe_Latn|Ewe|fao_Latn|Faroese|fij_Latn|Fijian|fin_Latn|Finnish|" +
        "fon_Latn|Fon|fra_Latn|French|fur_Latn|Friulian|fuv_Latn|Nigerian Fulfulde|" +
        "gaz_Latn|West Central Oromo|gla_Latn|Scottish Gaelic|gle_Latn|Irish|glg_Latn|Galician|" +
        "grn_Latn|Guarani|guj_Gujr|Gujarati|hat_Latn|Haitian Creole|hau_Latn|Hausa|" +
        "heb_Hebr|Hebrew|hin_Deva|Hindi|hne_Deva|Chhattisgarhi|hrv_Latn|Croatian|" +
        "hun_Latn|Hungarian|hye_Armn|Armenian|ibo_Latn|Igbo|ilo_Latn|Ilocano|ind_Latn|Indonesian|" +
        "isl_Latn|Icelandic|ita_Latn|Italian|jav_Latn|Javanese|jpn_Jpan|Japanese|" +
        "kab_Latn|Kabyle|kac_Latn|Jingpho|kam_Latn|Kamba|kan_Knda|Kannada|" +
        "kas_Arab|Kashmiri (Arabic)|kas_Deva|Kashmiri (Devanagari)|kat_Geor|Georgian|" +
        "kaz_Cyrl|Kazakh|kbp_Latn|Kabiyè|kea_Latn|Kabuverdianu|khk_Cyrl|Halh Mongolian|" +
        "khm_Khmr|Khmer|kik_Latn|Kikuyu|kin_Latn|Kinyarwanda|kir_Cyrl|Kyrgyz|" +
        "kmb_Latn|Kimbundu|kmr_Latn|Northern Kurdish|knc_Arab|Central Kanuri (Arabic)|" +
        "knc_Latn|Central Kanuri (Latin)|kon_Latn|Kongo|kor_Hang|Korean|lao_Laoo|Lao|" +
        "lij_Latn|Ligurian|lim_Latn|Limburgish|lin_Latn|Lingala|lit_Latn|Lithuanian|" +
        "lmo_Latn|Lombard|ltg_Latn|Latgalian|ltz_Latn|Luxembourgish|lua_Latn|Luba-Kasai|" +
        "lug_Latn|Ganda|luo_Latn|Luo|lus_Latn|Mizo|lvs_Latn|Standard Latvian|" +
        "mag_Deva|Magahi|mai_Deva|Maithili|mal_Mlym|Malayalam|mar_Deva|Marathi|" +
        "min_Latn|Minangkabau|mkd_Cyrl|Macedonian|mlt_Latn|Maltese|mni_Beng|Meitei|" +
        "mos_Latn|Mossi|mri_Latn|Maori|mya_Mymr|Burmese|nld_Latn|Dutch|nno_Latn|Norwegian Nynorsk|" +
        "nob_Latn|Norwegian Bokmål|npi_Deva|Nepali|nso_Latn|Northern Sotho|nus_Latn|Nuer|" +
        "nya_Latn|Nyanja|oci_Latn|Occitan|ory_Orya|Odia|pag_Latn|Pangasinan|" +
        "pan_Guru|Punjabi|pap_Latn|Papiamento|pbt_Arab|Southern Pashto|pes_Arab|Western Persian|" +
        "plt_Latn|Plateau Malagasy|pol_Latn|Polish|por_Latn|Portuguese|prs_Arab|Dari|" +
        "quy_Latn|Ayacucho Quechua|ron_Latn|Romanian|run_Latn|Rundi|rus_Cyrl|Russian|" +
        "sag_Latn|Sango|san_Deva|Sanskrit|sat_Beng|Santali|scn_Latn|Sicilian|" +
        "shn_Mymr|Shan|sin_Sinh|Sinhala|slk_Latn|Slovak|slv_Latn|Slovenian|smo_Latn|Samoan|" +
        "sna_Latn|Shona|snd_Arab|Sindhi|som_Latn|Somali|sot_Latn|Southern Sotho|spa_Latn|Spanish|" +
        "srd_Latn|Sardinian|srp_Cyrl|Serbian|ssw_Latn|Swati|sun_Latn|Sundanese|swe_Latn|Swedish|" +
        "swh_Latn|Swahili|szl_Latn|Silesian|tam_Taml|Tamil|taq_Latn|Tamasheq (Latin)|" +
        "taq_Tfng|Tamasheq (Tifinagh)|tat_Cyrl|Tatar|tel_Telu|Telugu|tgk_Cyrl|Tajik|" +
        "tgl_Latn|Tagalog|tha_Thai|Thai|tir_Ethi|Tigrinya|tpi_Latn|Tok Pisin|" +
        "tsn_Latn|Tswana|tso_Latn|Tsonga|tuk_Latn|Turkmen|tum_Latn|Tumbuka|tur_Latn|Turkish|" +
        "twi_Latn|Twi|tzm_Tfng|Central Atlas Tamazight|uig_Arab|Uyghur|ukr_Cyrl|Ukrainian|" +
        "umb_Latn|Umbundu|urd_Arab|Urdu|uzn_Latn|Northern Uzbek|vec_Latn|Venetian|" +
        "vie_Latn|Vietnamese|war_Latn|Waray|wol_Latn|Wolof|xho_Latn|Xhosa|" +
        "ydd_Hebr|Eastern Yiddish|yor_Latn|Yoruba|yue_Hant|Cantonese|" +
        "zho_Hans|Chinese (Simplified)|zho_Hant|Chinese (Traditional)|zsm_Latn|Standard Malay|" +
        "zul_Latn|Zulu";

    public static IReadOnlyList<TranslationLanguage> All { get; } = Parse();

    /// <summary>The name for a code, or the code itself when it is not one of them.</summary>
    public static string NameOf(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
            return "Off";
        var match = All.FirstOrDefault(language =>
            string.Equals(language.Code, code, StringComparison.OrdinalIgnoreCase));
        return match?.Name ?? code;
    }

    /// <summary>
    /// True when the language the recogniser heard is the one the translator was
    /// pointed at, which is no translation at all. An English film with an
    /// English target used to go through the model anyway: on one film that
    /// rewrote 1,506 of 2,643 cue lines, spent 80 s of CPU and left a track that
    /// matched the film's own subtitles *worse* than the raw transcript
    /// (2026-12-01, `docs/benchmarks/2026-12-01-subtitle-sync.md`). The cues are
    /// the recogniser's either way, so nothing is lost by skipping the pass - a
    /// file with no subtitles still gets its automatic track.
    /// </summary>
    public static bool IsSameLanguage(string? detectedIso, string? flores) =>
        !string.IsNullOrWhiteSpace(detectedIso) && !string.IsNullOrWhiteSpace(flores) &&
        string.Equals(FromIso(detectedIso), flores, StringComparison.OrdinalIgnoreCase);

    /// <summary>True when the translator can produce this code.</summary>
    public static bool IsKnown(string? code) =>
        !string.IsNullOrWhiteSpace(code) &&
        All.Any(language => string.Equals(language.Code, code, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The code an interface language translates into, so subtitles follow the
    /// language the player is wearing instead of always landing in English: the
    /// tour speaks what its captions say, and automatic subtitles are written in
    /// the same language (2026-11-28). A pack id the model does not know
    /// translates into English, which is what the player spoke before.
    /// </summary>
    public static string ForPackId(string? packId) => packId?.ToLowerInvariant() switch
    {
        "zh" => "zho_Hans",
        "hi" => "hin_Deva",
        "es" => "spa_Latn",
        "fr" => "fra_Latn",
        "de" => "deu_Latn",
        "ar" => "arb_Arab",
        "bn" => "ben_Beng",
        "pt" => "por_Latn",
        "ru" => "rus_Cyrl",
        "pl" => "pol_Latn",
        "bg" => "bul_Cyrl",
        "ur" => "urd_Arab",
        _ => DefaultSource
    };

    private static IReadOnlyList<TranslationLanguage> Parse()
    {
        var parts = Table.Split('|');
        var languages = new List<TranslationLanguage>(parts.Length / 2);
        for (var i = 0; i + 1 < parts.Length; i += 2)
            languages.Add(new TranslationLanguage(parts[i], parts[i + 1]));
        return languages.OrderBy(language => language.Name, StringComparer.Ordinal).ToArray();
    }
}
