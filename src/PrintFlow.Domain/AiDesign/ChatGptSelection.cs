namespace PrintFlow.Domain.AiDesign;

/// <summary>The model and level identities reported by the ChatGPT picker.</summary>
public sealed record ChatGptSelection(string Model, string Level)
{
    public static bool IsValid(ChatGptSelection? selection) =>
        selection is null || (IsLabel(selection.Model) && IsLabel(selection.Level));

    private static bool IsLabel(string? label) =>
        label is { Length: >= 1 and <= 80 } && label.Trim() == label &&
        label.All(character => !char.IsControl(character) &&
            char.GetUnicodeCategory(character) != System.Globalization.UnicodeCategory.Format);
}
