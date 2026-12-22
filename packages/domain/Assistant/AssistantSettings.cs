using Desk.Domain.Common;

namespace Desk.Domain.Assistant;

/// <summary>
/// Per-tenant assistant configuration. One row per MSP organization, and OFF until an administrator
/// turns it on: using it sends ticket text to a third party, and an MSP holds other companies' data.
/// That is a contractual decision for the MSP to make deliberately, never a default they inherit.
///
/// The API key lives in the same encrypted secret store as PSA credentials and is referenced here,
/// so it never appears on this row, in an API response, or in a log.
/// </summary>
public class AssistantSettings : TenantEntity
{
    public bool IsEnabled { get; set; }

    /// <summary>
    /// Which company's model answers: <see cref="AssistantProviders.Gemini"/> (Google) or
    /// <see cref="AssistantProviders.Claude"/> (Anthropic). Each keeps its own key, so switching back
    /// and forth never loses one.
    /// </summary>
    public string Provider { get; set; } = AssistantProviders.Gemini;

    /// <summary>Reference into the secret store for the Google key. Null until one has been saved.</summary>
    public string? CredentialSecretRef { get; set; }

    /// <summary>Reference into the secret store for the Anthropic key. Null until one has been saved.</summary>
    public string? ClaudeCredentialSecretRef { get; set; }

    /// <summary>The key reference for the provider currently chosen.</summary>
    public string? ActiveCredentialSecretRef
        => Provider == AssistantProviders.Claude ? ClaudeCredentialSecretRef : CredentialSecretRef;

    /// <summary>Model id, so a tenant can move without a deploy.</summary>
    public string Model { get; set; } = "gemini-2.0-flash";

    /// <summary>
    /// Whether internal notes and time entries may be sent. Default FALSE: those carry rates and
    /// private commentary, and the useful answers come from the public thread anyway.
    /// </summary>
    public bool IncludeInternalNotes { get; set; }
}

/// <summary>The assistant providers a tenant can choose between, and what each is called on screen.</summary>
public static class AssistantProviders
{
    public const string Gemini = "gemini";
    public const string Claude = "claude";

    public static readonly IReadOnlyList<string> All = [Gemini, Claude];

    /// <summary>The model a tenant starts on when it picks this provider.</summary>
    public static string DefaultModel(string provider) => provider == Claude ? "claude-opus-5-5" : "gemini-2.0-flash";

    /// <summary>The company, for messages such as "No Anthropic API key has been saved yet."</summary>
    public static string Company(string provider) => provider == Claude ? "Anthropic" : "Google";

    /// <summary>The product, for the assistant rail's badge.</summary>
    public static string Product(string provider) => provider == Claude ? "Claude" : "Gemini";

    /// <summary>
    /// Whether a model name belongs to this provider. Sending a Gemini model name to Anthropic (or
    /// the reverse) only fails later, on a technician's click; refusing it on save says why at once.
    /// </summary>
    public static bool ModelFits(string provider, string model)
        => provider == Claude
            ? model.StartsWith("claude-", StringComparison.Ordinal)
            : !model.StartsWith("claude-", StringComparison.Ordinal);
}
