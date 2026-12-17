namespace XE_Local_AI_Engine.Tests.Integration;

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using XE_Local_AI_Engine.Client.Persistence.Implementation;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.Swarms;
using XE_Local_AI_Engine.Tests.Testing;
using static SwarmTestSupport;

[Category(TestCategories.Integration)]
public sealed class SwarmTemplateTests
{
    [Test]
    public async Task Reuse_CreatesNewPausedParticipantsAndKeepsWorkspaceAfterDeletion()
    {
        await using var host = await StartAsync(manual: true);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var owner = Guid.NewGuid();
        var definition = await AddAgentAsync(services);
        var templates = services.GetRequiredService<SwarmTemplates>();
        var swarms = services.GetRequiredService<SwarmService>();
        var first = await templates.SaveAsync(owner, Write(definition.Id, definition.Version), Token);
        AssertEx.Equal("1", first.Version);
        AssertEx.Equal(0, (await templates.ListAsync(Guid.NewGuid(), 0, Token)).Count);
        var patch = Write(definition.Id, definition.Version, first);
        _ = await AssertEx.ThrowsAsync<SwarmConflictException>(() => templates.SaveAsync(Guid.NewGuid(), patch, Token));
        var renamed = await templates.SaveAsync(owner, patch, Token);
        _ = await AssertEx.ThrowsAsync<SwarmConflictException>(() => templates.SaveAsync(owner, patch, Token));
        AssertEx.Equal("2", renamed.Version);
        AssertEx.Equal("Edited", (await templates.ListAsync(owner, 0, Token)).Single().Setup.Name);
        var stored = (await services.GetRequiredService<SwarmStore>().TemplatesAsync(owner, 0, Token)).Single();
        using var parsed = JsonDocument.Parse(stored.SetupJson);
        AssertEx.True(parsed.RootElement.EnumerateObject().All(entry => entry.Name is "Name" or "Roles" or "Budget"));
        AssertEx.True(parsed.RootElement.GetProperty("Roles").EnumerateArray().All(role =>
            role.EnumerateObject().All(entry => entry.Name is "DefinitionId" or "DefinitionVersion" or "Label" or "Objective"
                or "ReadFrom" or "ReasoningEffort" or "Budget" or "NeedsDocuments" or "NeedsFacts")));
        _ = await AssertEx.ThrowsAsync<SwarmValidationException>(() => swarms.CreateAsync(owner, Review(renamed, confirmed: false), Token));
        _ = await AssertEx.ThrowsAsync<SwarmValidationException>(() => swarms.CreateAsync(owner, Review(renamed, model: "missing"), Token));
        _ = await AssertEx.ThrowsAsync<SwarmConflictException>(() => swarms.CreateAsync(owner, Review(first), Token));
        _ = await AssertEx.ThrowsAsync<SwarmConflictException>(() => swarms.CreateAsync(Guid.NewGuid(), Review(renamed), Token));
        var created = await swarms.CreateAsync(owner, Review(renamed), Token);
        var another = await swarms.CreateAsync(owner, Review(renamed), Token);
        _ = await AssertEx.ThrowsAsync<SwarmConflictException>(() => templates.DeleteAsync(owner, first.Id, first.Version, Token));
        _ = await AssertEx.ThrowsAsync<SwarmConflictException>(() => templates.DeleteAsync(Guid.NewGuid(), renamed.Id, renamed.Version, Token));
        await templates.DeleteAsync(owner, renamed.Id, renamed.Version, Token);
        AssertEx.Equal(0, (await templates.ListAsync(owner, 0, Token)).Count);
        _ = await AssertEx.ThrowsAsync<SwarmConflictException>(() => swarms.CreateAsync(owner, Review(renamed), Token));
        var state = (await swarms.GetAsync(owner, created.WorkspaceId, Token)).State;
        var other = (await swarms.GetAsync(owner, another.WorkspaceId, Token)).State;
        AssertEx.Equal("Paused", state.Status);
        AssertEx.Equal(3, state.Participants.Count);
        AssertEx.False(state.Participants.Any(member => other.Participants.Any(peer => member.Id == peer.Id)));
        AssertEx.Equal(2, state.Grants.Count);
        var session = AssertEx.NotNull(state.Session);
        AssertEx.True(session.Consent is null && session.Limits is null && session.Attempts == 0);
        AssertEx.True(session.Sources.Count == 0 && session.Facts.Count == 0 && state.Participants.All(member => member.Memory is null));
        AssertEx.Null(await services.GetRequiredService<SwarmTurns>().ClaimAsync(Token));

        SwarmSetup Review(SwarmTemplateDetail saved, string model = Model, bool confirmed = true) =>
            new()
            {
                Template = new SwarmTemplateChoice
                {
                    Id = saved.Id,
                    Version = saved.Version,
                    RosterConfirmed = confirmed
                },
                ContinueRounds = true,
                Title = "Session",
                Assignment = "Local task",
                OperationId = Guid.NewGuid(),
                Model = model,
                Budget = saved.Setup.Budget,
                Participants =
                [
                    .. saved.Setup.Roles.Select(role => new SwarmRosterEntry
                    {
                        Label = role.Label,
                        Objective = role.Objective,
                        Budget = role.Budget,
                        ReasoningEffort = role.ReasoningEffort,
                        DefinitionId = role.DefinitionId ?? definition.Id,
                        DefinitionVersion = role.DefinitionVersion ?? definition.Version,
                        ReadFrom = [.. role.ReadFrom.Select(key => saved.Setup.Roles.ToList().FindIndex(item => item.Label == key))]
                    })
                ]
            };
    }

    [Test]
    public async Task Templates_RejectChangedDefinitionsAndFieldsOutsideTheSetup()
    {
        await using var host = await StartAsync(manual: true);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var definition = await AddAgentAsync(scope.ServiceProvider);
        using var client = host.Factory.CreateClient();
        var url = $"{Root}/templates";
        using var anonymous = await client.GetAsync(url, Token);
        AssertEx.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        using var smuggled = await host.SendAsync(client, HttpMethod.Post, url, JsonContent.Create(new
        {
            ExpectedVersion = "0",
            Setup = new
            {
                Name = "Private",
                Roles = new[]
                {
                    new
                    {
                        Label = "One",
                        Objective = "Review",
                        Model = Model,
                        Grants = new[]
                        {
                            "admin"
                        },
                        Mode = "Open"
                    }
                }
            }
        }));
        AssertEx.Equal(HttpStatusCode.BadRequest, smuggled.StatusCode);
        var write = Write(definition.Id, definition.Version);
        using var create = await host.SendAsync(client, HttpMethod.Post, url, JsonContent.Create(write));
        AssertEx.Equal(HttpStatusCode.OK, create.StatusCode, await create.Content.ReadAsStringAsync(Token));
        var entry = AssertEx.NotNull(await create.Content.ReadFromJsonAsync<SwarmTemplateDetail>(Token));
        using var list = await host.SendAsync(client, HttpMethod.Get, url);
        AssertEx.Equal(HttpStatusCode.OK, list.StatusCode);
        AssertEx.Equal("Analysis", entry.Setup.Name);
        var changed = await scope.ServiceProvider.GetRequiredService<IAgentDefinitionStore>().UpdateAsync(definition.Id, Agent() with
        {
            Instructions = "New duties"
        }, Token);
        AssertEx.True(AssertEx.NotNull(changed).Version > definition.Version);
        using var stale = await host.SendAsync(client, HttpMethod.Post, url, JsonContent.Create(Write(definition.Id, definition.Version, entry)));
        AssertEx.Equal(HttpStatusCode.BadRequest, stale.StatusCode, await stale.Content.ReadAsStringAsync(Token));
        using var remove = await host.SendAsync(client, HttpMethod.Delete, $"{url}/{entry.Id}/versions/{entry.Version}");
        AssertEx.Equal(HttpStatusCode.NoContent, remove.StatusCode);
        AssertEx.Null(await scope.ServiceProvider.GetRequiredService<SwarmTurns>().ClaimAsync(Token));
    }

    private static SwarmTemplateWrite Write(Guid definition, int version, SwarmTemplateDetail? current = null) =>
        new()
        {
            Id = current?.Id,
            ExpectedVersion = current?.Version ?? "0",
            Setup = new SwarmTemplateSetup
            {
                Name = current is null ? "Analysis" : "Edited",
                Budget = new SwarmBudget
                {
                    ContextTokens = 8192
                },
                Roles =
                [
                    new SwarmTemplateRole
                    {
                        Label = "Style",
                        Objective = "Check tone",
                        NeedsDocuments = true,
                        DefinitionId = definition,
                        DefinitionVersion = version
                    },
                    new SwarmTemplateRole
                    {
                        Label = "Facts",
                        Objective = "Check data",
                        NeedsFacts = true,
                        ReasoningEffort = "low"
                    },
                    new SwarmTemplateRole
                    {
                        Label = "Editor",
                        Objective = "Combine findings",
                        ReadFrom = ["Style", "Facts"],
                        Budget = new SwarmBudget
                        {
                            MaxOutputTokens = 700
                        }
                    }
                ]
            }
        };
}
