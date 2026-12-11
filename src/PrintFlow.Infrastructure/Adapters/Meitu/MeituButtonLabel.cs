namespace PrintFlow.Infrastructure.Adapters.Meitu;

internal static class MeituButtonLabel
{
    // Compare the whole caption. Qt wraps labels, pads them with whitespace and can
    // append zero-width spaces. Embedded invisible format characters are not layout.
    internal static bool Matches(string observed, string expected)
    {
        if (observed == expected) return true;
        if (!expected.Any(char.IsLetterOrDigit)) return false;
        ReadOnlySpan<char> label = observed.AsSpan().TrimEnd().TrimEnd('\u200B');
        int i = 0, j = 0;
        while (true)
        {
            while (i < label.Length && char.IsWhiteSpace(label[i])) i++;
            while (j < expected.Length && char.IsWhiteSpace(expected[j])) j++;
            if (i == label.Length || j == expected.Length)
                return i == label.Length && j == expected.Length;
            if (label[i++] != expected[j++]) return false;
        }
    }

    internal static bool ContainsMarker(string observed, string marker) =>
        observed.Contains(marker, StringComparison.Ordinal) || Matches(observed, marker);
}
