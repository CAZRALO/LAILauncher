using System.Globalization;
using System.Text;

namespace Launcher.Core.Utilities;

public static class VietnameseTextHelper
{
    /// <summary>
    /// Removes Vietnamese diacritics and accent marks.
    /// Fast-paths pure ASCII text with zero allocations.
    /// </summary>
    public static string RemoveDiacritics(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;

        if (!HasNonAscii(text.AsSpan()))
            return text;

        var normalizedString = text.Normalize(NormalizationForm.FormD);
        Span<char> buffer = normalizedString.Length <= 256 ? stackalloc char[normalizedString.Length] : new char[normalizedString.Length];
        int len = 0;

        foreach (var c in normalizedString)
        {
            var unicodeCategory = CharUnicodeInfo.GetUnicodeCategory(c);
            if (unicodeCategory != UnicodeCategory.NonSpacingMark)
            {
                if (c is 'đ')
                    buffer[len++] = 'd';
                else if (c is 'Đ')
                    buffer[len++] = 'D';
                else
                    buffer[len++] = c;
            }
        }

        return new string(buffer[..len]).Normalize(NormalizationForm.FormC);
    }

    /// <summary>
    /// Fast SIMD-vectorized check if text has any non-ASCII character.
    /// </summary>
    public static bool HasNonAscii(ReadOnlySpan<char> text) => !Ascii.IsValid(text);
}
