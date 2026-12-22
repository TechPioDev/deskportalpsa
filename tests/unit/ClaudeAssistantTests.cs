using System.Net;
using System.Text;
using System.Text.Json;
using Desk.Api.Controllers;
using Desk.Application.Admin;
using Desk.Application.Common;
using Desk.Domain.Assistant;
using Desk.Infrastructure.Assistant;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace Desk.Tests.Unit;

/// <summary>
/// The Claude assistant, added beside Gemini on 22 December 2026. Two halves: what is sent to
/// Anthropic (checked against a stand-in server, so no key and no charge), and the settings rules
/// that keep each provider's key and model apart.
/// </summary>
public class ClaudeAssistantTests
{
    /// <summary>Stands in for api.anthropic.com: records the request, answers with a canned reply.</summary>
    private sealed class FakeAnthropic(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public HttpRequestMessage? Request { get; private set; }
        public string? Body { get; private set; }
        public int Calls { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            Request = request;
            Body = await request.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    private static string Reply(string stopReason, string text) => JsonSerializer.Serialize(new
    {
        id = "msg_1", type = "message", role = "assistant", model = "claude-opus-5-5",
        content = new object[]
        {
            // Thinking comes back first and empty by default; only the text is the answer.
            new { type = "thinking", thinking = "", signature = "sig" },
            new { type = "text", text },
        },
        stop_reason = stopReason, stop_sequence = (string?)null,
        usage = new { input_tokens = 10, output_tokens = 5 },
    });

    private static (ClaudeModel model, FakeAnthropic server) Build(HttpStatusCode status, string body)
    {
        var server = new FakeAnthropic(status, body);
        return (new ClaudeModel(new HttpClient(server)), server);
    }

    [Fact]
    public async Task The_request_carries_the_tenants_key_the_chosen_model_and_server_side_fallback()
    {
        var (model, server) = Build(HttpStatusCode.OK, Reply("end_turn", "  Restart the mail service.  "));

        var answer = await model.CompleteAsync("sk-ant-TENANT", "claude-opus-5-5", "SYSTEM-RULES", "TICKET-CONTEXT");

        answer.Should().Be("Restart the mail service.");
        server.Request!.RequestUri.Should().Be(new Uri("https://api.anthropic.com/v1/messages"));
        server.Request.Headers.Authorization!.ToString().Should().Be("Bearer sk-ant-TENANT");
        server.Request.Headers.GetValues("anthropic-beta").Should().Contain("server-side-fallback-2026-07-01");

        var sent = JsonDocument.Parse(server.Body!).RootElement;
        sent.GetProperty("model").GetString().Should().Be("claude-opus-5-5");
        sent.GetProperty("system").GetString().Should().Be("SYSTEM-RULES");
        sent.GetProperty("messages")[0].GetProperty("role").GetString().Should().Be("user");
        sent.GetProperty("messages")[0].GetProperty("content").GetString().Should().Be("TICKET-CONTEXT");
        sent.GetProperty("max_tokens").GetInt32().Should().Be(ClaudeModel.MaxTokens);
        sent.GetProperty("output_config").GetProperty("effort").GetString().Should().Be("medium");
        sent.GetProperty("fallbacks").GetString().Should().Be("default");
        // Opus 5.5 rejects these outright, so they must never be sent.
        sent.TryGetProperty("temperature", out _).Should().BeFalse();
        sent.TryGetProperty("thinking", out _).Should().BeFalse();
    }

    [Fact]
    public async Task A_refusal_is_said_plainly_rather_than_shown_as_half_an_answer()
    {
        var (model, _) = Build(HttpStatusCode.OK, Reply("refusal", "I can't"));
        var e = await Assert.ThrowsAsync<ValidationFailedException>(() => model.CompleteAsync("k", "claude-opus-5-5", "s", "u"));
        e.Message.Should().Contain("declined");
    }

    [Fact]
    public async Task An_empty_answer_is_not_passed_off_as_one()
    {
        var (model, _) = Build(HttpStatusCode.OK, Reply("max_tokens", "   "));
        var e = await Assert.ThrowsAsync<ValidationFailedException>(() => model.CompleteAsync("k", "claude-opus-5-5", "s", "u"));
        e.Message.Should().Be("The assistant returned nothing for this ticket.");
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "Anthropic rejected the API key")]
    [InlineData(HttpStatusCode.TooManyRequests, "rate-limiting")]
    [InlineData(HttpStatusCode.NotFound, "does not know the model \"claude-nope\"")]
    [InlineData(HttpStatusCode.BadRequest, "Anthropic rejected the request: bad thing")]
    public async Task Each_failure_says_whose_job_it_is_to_fix(HttpStatusCode status, string expected)
    {
        var error = JsonSerializer.Serialize(new { type = "error", error = new { type = "x", message = "bad thing" } });
        var (model, server) = Build(status, error);
        var e = await Assert.ThrowsAsync<ValidationFailedException>(() => model.CompleteAsync("k", "claude-nope", "s", "u"));
        e.Message.Should().Contain(expected);
        // A rejected key or a bad request is not retried: it would only fail again on the tenant's bill.
        if (status is HttpStatusCode.Unauthorized or HttpStatusCode.BadRequest or HttpStatusCode.NotFound)
            server.Calls.Should().Be(1);
    }

    // ---- settings ----

    private sealed class NoAudit : IAuditWriter
    {
        public Task WriteAsync(string action, string entityType, string? entityId, object? detail = null, CancellationToken ct = default)
            => Task.CompletedTask;
    }

    private static (AssistantController c, AdminHarness h) Settings()
    {
        var org = Guid.NewGuid();
        var h = AdminHarness.Create(org);
        return (new AssistantController(null!, h.Db, h.Secrets, new NoAudit(), null!, h.User), h);
    }

    private static JsonElement Json(IActionResult r) => JsonSerializer.SerializeToElement(((OkObjectResult)r).Value);

    [Fact]
    public async Task Each_provider_keeps_its_own_key_and_switching_starts_on_that_providers_model()
    {
        var (c, h) = Settings();

        // Gemini first, as every tenant was before Claude existed.
        await c.SaveSettings(new(true, false, null, "GOOGLE-KEY"), default);
        var s = h.Db.AssistantSettings.Single();
        s.Provider.Should().Be(AssistantProviders.Gemini);
        s.Model.Should().Be("gemini-2.0-flash");

        // Switching to Claude with no key yet is refused.
        var noKey = await Assert.ThrowsAsync<ValidationFailedException>(() => c.SaveSettings(new(true, false, null, null, "claude"), default));
        noKey.Message.Should().Be("Add an Anthropic API key before switching the assistant on.");

        var saved = Json(await c.SaveSettings(new(true, false, null, "ANTHROPIC-KEY", "claude"), default));
        saved.GetProperty("provider").GetString().Should().Be("claude");
        saved.GetProperty("model").GetString().Should().Be("claude-opus-5-5");
        saved.GetProperty("hasGeminiKey").GetBoolean().Should().BeTrue();
        saved.GetProperty("hasClaudeKey").GetBoolean().Should().BeTrue();
        saved.ToString().Should().NotContain("ANTHROPIC-KEY").And.NotContain("GOOGLE-KEY");

        s = h.Db.AssistantSettings.Single();
        (await h.Secrets.ReadAsync(s.ClaudeCredentialSecretRef!))["ApiKey"].Should().Be("ANTHROPIC-KEY");
        (await h.Secrets.ReadAsync(s.CredentialSecretRef!))["ApiKey"].Should().Be("GOOGLE-KEY");

        // And back: the Google key is still there, and Gemini gets its own model back.
        var back = Json(await c.SaveSettings(new(true, false, null, null, "gemini"), default));
        back.GetProperty("model").GetString().Should().Be("gemini-2.0-flash");
        back.GetProperty("hasKey").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task A_model_name_from_the_other_provider_is_refused_on_save()
    {
        var (c, _) = Settings();
        var e = await Assert.ThrowsAsync<ValidationFailedException>(() => c.SaveSettings(new(false, false, "gemini-2.0-flash", null, "claude"), default));
        e.Message.Should().Contain("not a Claude model name");

        var e2 = await Assert.ThrowsAsync<ValidationFailedException>(() => c.SaveSettings(new(false, false, "claude-opus-5-5", null, "gemini"), default));
        e2.Message.Should().Contain("Pick Claude as the provider");

        await Assert.ThrowsAsync<ValidationFailedException>(() => c.SaveSettings(new(false, false, null, null, "openai"), default));
    }

    [Fact]
    public async Task An_older_form_that_sends_no_provider_leaves_the_choice_alone()
    {
        var (c, h) = Settings();
        await c.SaveSettings(new(true, false, null, "ANTHROPIC-KEY", "claude"), default);
        await c.SaveSettings(new(true, true, null, null), default);
        var s = h.Db.AssistantSettings.Single();
        s.Provider.Should().Be(AssistantProviders.Claude);
        s.Model.Should().Be("claude-opus-5-5");
        s.IncludeInternalNotes.Should().BeTrue();
    }
}
