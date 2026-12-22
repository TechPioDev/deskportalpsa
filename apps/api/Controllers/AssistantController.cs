using System.ComponentModel.DataAnnotations;
using Desk.Api.Auth;
using Desk.Application.Abstractions;
using Desk.Application.Admin;
using Desk.Application.Assistant;
using Desk.Application.Common;
using Desk.Application.Tickets;
using Desk.Domain.Assistant;
using Desk.Domain.Authorization;
using Desk.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Desk.Api.Controllers;

/// <summary>
/// The ticket assistant. Every action is STAFF-only and read-only: it answers questions about a
/// ticket the caller can already see, and writes nothing to the ticket, the thread or the PSA.
/// Clients never reach this controller — the permission it demands is the staff view-all one.
/// </summary>
[ApiController]
[Route("api/assistant")]
[Authorize]
public sealed class AssistantController(
    IAssistantService assistant,
    DeskDbContext db,
    ISecretStore secrets,
    IAuditWriter audit,
    ITicketScopeQuery scopeQuery,
    ICurrentUser user) : ControllerBase
{
    /// <summary>Whether the rail should offer itself, and what to say when it cannot.</summary>
    [HttpGet("availability")]
    [RequirePermission(Permissions.TicketsViewAll, Permissions.TicketsViewAssigned)]
    public async Task<IActionResult> Availability(CancellationToken ct)
        => Ok(await assistant.AvailabilityAsync(ct));

    [HttpPost("tickets/{id:guid}")]
    [RequirePermission(Permissions.TicketsViewAll, Permissions.TicketsViewAssigned)]
    public async Task<IActionResult> Ask(Guid id, [FromBody] AskRequest req, CancellationToken ct)
    {
        if (!Enum.TryParse<AssistantAction>(req.Action, ignoreCase: true, out var action))
            throw new ValidationFailedException("Unknown assistant action.");

        // Scope check FIRST: the assistant must never become a way to read a ticket the caller
        // could not open themselves.
        if (user.UserId is not { } uid) throw new NotFoundException("Ticket");
        _ = await scopeQuery.FindAsync(db.Tickets, id, uid, Permissions.TicketsViewAll, ct)
            ?? throw new NotFoundException("Ticket");

        var answer = await assistant.AskAsync(id, action, req.Draft, req.Question, ct);
        return Ok(answer);
    }

    // ---- settings (administrators) ----

    [HttpGet("settings")]
    [RequirePermission(Permissions.ConnectionsManage)]
    public async Task<IActionResult> Settings(CancellationToken ct)
    {
        var s = await db.AssistantSettings.AsNoTracking().FirstOrDefaultAsync(ct);
        return Ok(View(s));
    }

    [HttpPut("settings")]
    [RequirePermission(Permissions.ConnectionsManage)]
    public async Task<IActionResult> SaveSettings([FromBody] SettingsRequest req, CancellationToken ct)
    {
        var provider = string.IsNullOrWhiteSpace(req.Provider) ? null : req.Provider.Trim().ToLowerInvariant();
        if (provider is not null && !AssistantProviders.All.Contains(provider))
            throw new ValidationFailedException("Unknown assistant provider.");

        var s = await db.AssistantSettings.FirstOrDefaultAsync(ct);
        if (s is null)
        {
            s = new AssistantSettings { MspOrganizationId = user.OrganizationId ?? Guid.Empty };
            db.AssistantSettings.Add(s);
        }

        var providerChanged = provider is not null && provider != s.Provider;
        if (provider is not null) s.Provider = provider;
        s.IsEnabled = req.IsEnabled;
        s.IncludeInternalNotes = req.IncludeInternalNotes;

        var model = req.Model?.Trim();
        if (!string.IsNullOrEmpty(model))
        {
            if (!AssistantProviders.ModelFits(s.Provider, model))
                throw new ValidationFailedException(s.Provider == AssistantProviders.Claude
                    ? "That is not a Claude model name. Claude model names start with \"claude-\", for example claude-opus-5-5."
                    : "That is a Claude model name. Pick Claude as the provider to use it.");
            s.Model = model;
        }
        else if (providerChanged || !AssistantProviders.ModelFits(s.Provider, s.Model))
        {
            // A new provider with no model named starts on its own default, never the old provider's.
            s.Model = AssistantProviders.DefaultModel(s.Provider);
        }

        // An empty key means "leave the stored one alone" — the form never receives the existing
        // value, so treating blank as "clear it" would wipe the key on every unrelated save. A key
        // is saved for the provider chosen in the same save; each provider keeps its own.
        if (!string.IsNullOrWhiteSpace(req.ApiKey))
        {
            var data = new Dictionary<string, string> { ["ApiKey"] = req.ApiKey.Trim() };
            if (s.Provider == AssistantProviders.Claude)
                s.ClaudeCredentialSecretRef = await secrets.WriteAsync($"assistant/{s.MspOrganizationId}/claude", data, ct);
            else
                s.CredentialSecretRef = await secrets.WriteAsync($"assistant/{s.MspOrganizationId}", data, ct);
        }

        if (req.IsEnabled && string.IsNullOrEmpty(s.ActiveCredentialSecretRef))
            throw new ValidationFailedException($"Add {(s.Provider == AssistantProviders.Claude ? "an Anthropic" : "a Google")} API key before switching the assistant on.");

        await db.SaveChangesAsync(ct);
        await audit.WriteAsync("assistant.settings.updated", nameof(AssistantSettings), s.Id.ToString(),
            new { s.IsEnabled, s.Provider, s.Model, s.IncludeInternalNotes, keyChanged = !string.IsNullOrWhiteSpace(req.ApiKey) }, ct);

        return Ok(View(s));
    }

    /// <summary>
    /// What the settings form shows. Never a key itself, only whether one is held for each provider,
    /// which is all the form needs to render.
    /// </summary>
    private static object View(AssistantSettings? s) => new
    {
        isEnabled = s?.IsEnabled ?? false,
        provider = s?.Provider ?? AssistantProviders.Gemini,
        model = s?.Model ?? AssistantProviders.DefaultModel(AssistantProviders.Gemini),
        includeInternalNotes = s?.IncludeInternalNotes ?? false,
        hasKey = !string.IsNullOrEmpty(s?.ActiveCredentialSecretRef),
        hasGeminiKey = !string.IsNullOrEmpty(s?.CredentialSecretRef),
        hasClaudeKey = !string.IsNullOrEmpty(s?.ClaudeCredentialSecretRef),
    };

    public sealed record AskRequest(
        [Required] string Action,
        [StringLength(6000)] string? Draft,
        // Capped well below the draft: this is one question about one ticket, not a channel for
        // pushing arbitrary text through the model on the tenant's key.
        [StringLength(2000)] string? Question = null);

    public sealed record SettingsRequest(
        bool IsEnabled,
        bool IncludeInternalNotes,
        [StringLength(100)] string? Model,
        [StringLength(200)] string? ApiKey,
        // "gemini" or "claude". Left out, the provider stays as it is, so an older form still works.
        [StringLength(20)] string? Provider = null);
}
