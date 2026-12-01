using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SavitarPlayer.Services;

/// <summary>
/// A feature a licence can unlock. <see cref="Export"/> was sold under licence
/// versions 1-4 and is free from version 5 (LICENSE.txt 2e), so a key that names
/// it grants nothing new; <see cref="Library"/> is reserved for the catalogue
/// server and is not sold yet, so a key that names it is accepted and unlocks
/// nothing today - the format carries it now so a later build needs no second
/// key format.
/// </summary>
public enum LicenceFeature
{
    Export,
    Library
}

/// <summary>What a verified key grants. Written on the key, not read from the
/// player: the seller decides, and the player only checks the signature.</summary>
public sealed record Licence(string Id, DateOnly Issued, IReadOnlySet<LicenceFeature> Features)
{
    /// <summary>The features as the payload names them, for a log line.</summary>
    public string Describe() =>
        string.Join(", ", Features.OrderBy(feature => feature.ToString()).Select(Name));

    private static string Name(LicenceFeature feature) => feature switch
    {
        LicenceFeature.Export => "export",
        LicenceFeature.Library => "library",
        _ => feature.ToString().ToLowerInvariant()
    };
}

/// <summary>
/// The paid licence, checked inside the player with no network call.
///
/// A key is <c>SVTR1.payload.signature</c>: the payload is the bits of JSON that
/// say what was bought, base64url-encoded, and the signature is ECDSA P-256 over
/// those bytes, fixed-field so it is always 64 bytes. The public half is compiled
/// in below; the private half never leaves the seller's machine (see
/// <c>bench/licence-keys.ps1</c>).
///
/// The payload is signed as the exact bytes in the key rather than re-serialised
/// from parsed values, so a change to this parser cannot invalidate keys already
/// sold. There is no expiry field and no clock check: a licence that stops
/// working because a computer's date is wrong is a licence support answers twice.
///
/// What this cannot do: revoke. A refund is the seller voiding the key at their
/// end, and a copy already unlocked keeps working - section 12 says so.
/// </summary>
public static class Entitlement
{
    /// <summary>First part of a key. Present so a pasted invoice number is
    /// refused before anything is decoded.</summary>
    public const string Prefix = "SVTR1";

    /// <summary>What the key is for. A key for another product does not open
    /// this one, even if the seller signs both with the same key pair.</summary>
    public const string Product = "savitar-player";

    /// <summary>
    /// The public half of the signing pair, SubjectPublicKeyInfo, base64url. Made
    /// once by <c>pwsh -NoProfile -File bench/licence-keys.ps1 -New</c> and pasted
    /// here; the matching private key lives in bench/licence-keys on the seller's
    /// machine and nowhere else.
    /// </summary>
    public const string PublicKeyBase64 =
        "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEWmOO1c2fBQ7jbYztTEF7cnHPhGw2HxX0z4JgCG2cTQz7tzWk_NWo3epNL9Yz9fM5TyjFs4ojzJhYAM9prlsWiA";

    /// <summary>What the settings file held the last time a key was read, or
    /// null when it held nothing usable.</summary>
    public static Licence? Current { get; private set; }

    /// <summary>True when the current key unlocks <paramref name="feature"/>.
    /// The one question every gated feature asks, so a buyer never sees a second
    /// paywall for the same purchase.</summary>
    public static bool IsUnlocked(LicenceFeature feature) =>
        Current is not null && Current.Features.Contains(feature);

    /// <summary>
    /// Reads the key kept in the settings file. An empty value is the normal
    /// state - the player is free - and is not logged; anything else is logged
    /// once, with the reason it failed, because a buyer whose key does not work
    /// is the one support case this creates.
    /// </summary>
    public static bool Load(string? key)
    {
        if (Verify(key, PublicKeyBase64, out var reason) is { } licence)
        {
            Accept(licence);
            return true;
        }

        Current = null;
        if (Normalise(key).Length > 0)
            AppLog.Write($"licence: rejected ({reason})");

        return false;
    }

    /// <summary>
    /// Remembers a licence that has already been verified - the unlock card
    /// checks the pasted key itself, and this is the hand-over, so one paste is
    /// verified once. Only call it with a value that came back from
    /// <see cref="Verify"/>: it is the licence, not the check.
    /// </summary>
    public static void Accept(Licence licence)
    {
        Current = licence;
        AppLog.Write($"licence: {licence.Id} unlocks {licence.Describe()}");
    }

    /// <summary>
    /// Checks a key and returns what it grants, or null with the reason in
    /// <paramref name="reason"/> (for the log and the tests, never shown as-is:
    /// the card says one sentence, "This key does not match this build.").
    /// </summary>
    public static Licence? Verify(string? key, string publicKeyBase64) =>
        Verify(key, publicKeyBase64, out _);

    public static Licence? Verify(string? key, string publicKeyBase64, out string reason)
    {
        reason = "";
        var text = Normalise(key);
        if (text.Length == 0)
        {
            reason = "no key";
            return null;
        }

        var parts = text.Split('.');
        if (parts.Length != 3 || !parts[0].Equals(Prefix, StringComparison.OrdinalIgnoreCase))
        {
            reason = "not a licence key";
            return null;
        }

        byte[] payload;
        byte[] signature;
        try
        {
            payload = FromBase64Url(parts[1]);
            signature = FromBase64Url(parts[2]);
        }
        catch (FormatException)
        {
            reason = "not base64url";
            return null;
        }

        try
        {
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportSubjectPublicKeyInfo(FromBase64Url(publicKeyBase64), out _);
            if (!ecdsa.VerifyData(payload, signature, HashAlgorithmName.SHA256,
                    DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
            {
                reason = "signature";
                return null;
            }
        }
        catch (CryptographicException)
        {
            reason = "public key";
            return null;
        }

        try
        {
            return Parse(payload, out reason);
        }
        catch (JsonException)
        {
            reason = "payload";
            return null;
        }
    }

    /// <summary>The payload, now that it is known to be signed. Unknown members
    /// are ignored (a later key may carry more) and unknown features are skipped,
    /// but a key that unlocks nothing known is refused rather than accepted as a
    /// no-op, so a typo in the seller's tool cannot ship a dud key quietly.</summary>
    private static Licence? Parse(byte[] payload, out string reason)
    {
        reason = "";

        using var document = JsonDocument.Parse(payload);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            reason = "payload";
            return null;
        }

        if (!root.TryGetProperty("v", out var version) || version.GetInt32() != 1)
        {
            reason = "format version";
            return null;
        }

        if (!root.TryGetProperty("p", out var product) ||
            !string.Equals(product.GetString(), Product, StringComparison.OrdinalIgnoreCase))
        {
            reason = "another product";
            return null;
        }

        var id = root.TryGetProperty("l", out var idElement) ? idElement.GetString() ?? "" : "";
        if (id.Trim().Length == 0)
        {
            reason = "no licence id";
            return null;
        }

        var issued = DateOnly.MinValue;
        if (root.TryGetProperty("i", out var issuedElement) &&
            !DateOnly.TryParseExact(issuedElement.GetString(), "yyyy-MM-dd",
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out issued))
        {
            reason = "issue date";
            return null;
        }

        var features = new HashSet<LicenceFeature>();
        if (root.TryGetProperty("f", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var element in list.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.String)
                    continue;

                switch (element.GetString()?.Trim().ToLowerInvariant())
                {
                    case "export":
                        features.Add(LicenceFeature.Export);
                        break;
                    case "library":
                        features.Add(LicenceFeature.Library);
                        break;
                }
            }
        }

        if (features.Count == 0)
        {
            reason = "no feature this build knows";
            return null;
        }

        return new Licence(id.Trim(), issued, features);
    }

    /// <summary>A pasted key carries the line breaks an email added, and
    /// sometimes the quotes a chat added. Neither is part of the key.</summary>
    public static string Normalise(string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
            return "";

        var builder = new StringBuilder(key.Length);
        foreach (var character in key)
        {
            if (!char.IsWhiteSpace(character))
                builder.Append(character);
        }

        return builder.ToString().Trim('"', '\'');
    }

    private static byte[] FromBase64Url(string text)
    {
        var padded = text.Replace('-', '+').Replace('_', '/');
        switch (padded.Length % 4)
        {
            case 2:
                padded += "==";
                break;
            case 3:
                padded += "=";
                break;
        }

        return Convert.FromBase64String(padded);
    }
}
