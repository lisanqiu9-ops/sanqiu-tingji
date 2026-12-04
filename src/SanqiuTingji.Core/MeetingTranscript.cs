using System.Globalization;
using System.Text;
using SanqiuTingji.Speech;

namespace SanqiuTingji;

/// Admission for machine-produced meeting originals only, never translations or imported text.
/// Without a language tag spelling alone cannot distinguish English from other ASCII languages,
/// or Chinese from a Japanese line written entirely with Han characters.
public static class MeetingTranscript
{
    public static bool Allows(string? text, string? tag)
    {
        var primary = tag?.Trim().Trim('<', '|', '>').Split(['-', '_'], 2)[0].ToLowerInvariant();
        if (!string.IsNullOrEmpty(primary) && primary is not ("zh" or "en" or "yue")) return false;
        if (string.IsNullOrWhiteSpace(text)) return false;
        bool content = false;
        foreach (var r in text.EnumerateRunes())
        {
            int n = r.Value;
            if (n is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= 0xff21 and <= 0xff3a or >= 0xff41 and <= 0xff5a
                or 0x3007 or >= 0x3400 and <= 0x4dbf or >= 0x4e00 and <= 0x9fff or >= 0xf900 and <= 0xfaff
                or >= 0x20000 and <= 0x2ee5f or >= 0x2f800 and <= 0x2fa1f or >= 0x30000 and <= 0x323af
                || Rune.IsNumber(r)) { content = true; continue; }
            // Unit glyphs: micro, ohm, temperature, litre, square SI units (NOT the adjacent kana squares).
            if (n is 'µ' or 'μ' or 'Ω' or 'Ω' or '℃' or '℉' or 'ℓ' or 'Å' or 'Å'
                or '°' or '′' or '″' or '‰' or '‱' or >= 0x3380 and <= 0x33df) continue;
            if (Rune.IsWhiteSpace(r) || Rune.IsPunctuation(r) || Rune.GetUnicodeCategory(r) is
                UnicodeCategory.MathSymbol or UnicodeCategory.CurrencySymbol) continue;
            return false; // Reject the entire utterance, never manufacture a quote from its remainder.
        }
        return content;
    }

    internal static bool Allows(Recognized r) => Allows(r.Text, r.Lang)
        && Allows(r.OriginalText ?? r.Text, r.RecognizerTag);
}
