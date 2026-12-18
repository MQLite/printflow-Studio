using System.Text.Json.Serialization;
using PrintFlow.Domain.AiDesign;

namespace PrintFlow.Infrastructure.AiDesign;

/// <summary>Bounded page evidence from the configured extension's read-only connection.</summary>
public sealed record ChatGptPageDiagnostics(
    [property: JsonRequired] string Page,
    [property: JsonRequired] bool SignedIn,
    [property: JsonRequired] bool Composer,
    [property: JsonRequired] bool Attachments,
    bool? Plugin,
    ChatGptSelection? Current,
    [property: JsonRequired] IReadOnlyList<ChatGptSelection> Options)
{
    public const string RecordName = "diagnostics.local.json";
    public const string LockName = "diagnostics.lock";

    public bool IsValid() =>
        Page is "Unified" or "Legacy" or "Unknown" && ChatGptSelection.IsValid(Current) &&
        Options is { Count: <= 64 } && Options.All(option => option is not null && ChatGptSelection.IsValid(option)) &&
        Options.Distinct().Count() == Options.Count;
}
