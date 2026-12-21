namespace XE_Local_AI_Engine.AI.Agent.Tests.Tools;

using System.Text.Json;
using Microsoft.Extensions.AI;
using XE_Local_AI_Engine.AI.Agent.Chat;
using XE_Local_AI_Engine.AI.Agent.Configuration;
using XE_Local_AI_Engine.AI.Agent.Invocation;
using XE_Local_AI_Engine.AI.Agent.Tools.Implementation;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     The escape hatch. The reveal must land on the RIGHT array, so the function is bound to a decision object, not
///     looked up by key: no ambient "current array" slot to race, and a signature assertion keeps one from returning.
/// </summary>
[Category(TestCategories.Unit)]
public sealed class ListToolsFunctionTests
{
    [Test]
    public void BudgetDefinition_CountsTheSchemaAsTheTemplateRendersIt()
    {
        var function = new ListToolsFunction([]);

        AssertEx.Equal($"list_tools\n{function.Description}\n{{\"type\": \"object\", \"properties\": {{\"name\": {{\"type\": \"string\"}}}}, \"additionalProperties\": false}}",
            ListToolsFunction.BudgetDefinition);
    }

    [Test]
    public async Task InvokeAsync_ReturnsExactlyTheHiddenNamesWithOneLineDescriptions()
    {
        var tools = Tools(("read_file", "Reads a file."), ("deploy", "Deploys the release."), ("search", "Searches."));
        var function = new ListToolsFunction(tools);
        function.Bind(Decision(offered: ["read_file"], hidden: ["deploy", "search"]));

        var listed = await ListAsync(function);

        AssertEx.Equal(expected: 2, listed.Count);
        AssertEx.Equal("deploy", listed[0].Name);
        AssertEx.Equal("Deploys the release.", listed[0].Description);
        AssertEx.Equal("search", listed[1].Name);
    }

    [Test]
    public async Task InvokeAsync_TruncatesALongDescriptionAndFlattensItToOneLine()
    {
        var tools = Tools(("verbose", $"first line{Environment.NewLine}{new string('x', 400)}"));
        var function = new ListToolsFunction(tools);
        function.Bind(Decision(offered: [], hidden: ["verbose"]));

        var listed = await ListAsync(function);

        AssertEx.Equal(ListToolsFunction.MaxDescriptionLength, listed[0].Description.Length, "A listing is a menu, not a second copy of the schema.");
        AssertEx.False(listed[0].Description.Contains('\n', StringComparison.Ordinal), "One line each, so a menu does not become a wall of text.");
    }

    [Test]
    public async Task FittedListing_CompactsOnlyOnOverflow_AndNeverSlicesJson()
    {
        string[] names = ["GetCurrentTime", "Calculate", "read_file", "search_text", "read_document"];
        var function = new ListToolsFunction([.. names.Select(name => AIFunctionFactory.Create(() => "ok", name, new string('"', 180)))]);
        var costs = names.ToDictionary(name => name, _ => 10, StringComparer.Ordinal);
        costs["read_document"] = 101;
        var decision = new ArrayDecision
        {
            OfferedNames = [ListToolsFunction.ToolName],
            HiddenNames = names,
            RankOrder = names,
            FittedOffer = new FittedToolOffer
            {
                TokenCosts = costs,
                RankedTokenBudget = 100
            }
        };
        function.Bind(decision);
        var full = AssertEx.NotNull(await function.InvokeAsync(new AIFunctionArguments()) as string);
        ChatMessage[] messages =
        [
            new(ChatRole.User, "List tools"),
            new(ChatRole.Assistant, [new FunctionCallContent("id", ListToolsFunction.ToolName)]),
            new(ChatRole.Tool, [new FunctionResultContent("id", full)])
        ];

        ProviderBudgetResult Budget(int window) =>
            ProviderCallBudgeter.Budget(messages, 2100, window, new ProviderCallBudgetOptions());

        AssertEx.True(ReferenceEquals(messages, Budget(8192).Messages));
        var complete = ProviderCallBudgeter.Budget(messages, 2100, 2457, new ProviderCallBudgetOptions
        {
            OversizedToolResultExcerptChars = int.MaxValue
        });
        AssertEx.True(complete.ExceedsWindow);
        AssertEx.True(ReferenceEquals(messages, complete.Messages));
        var reduced = Budget(2457);
        AssertEx.False(reduced.ExceedsWindow);
        AssertEx.True(reduced.EstimatedTokensBefore > 2457);
        var result = (FunctionResultContent)reduced.Messages[^1].Contents.Single();
        using var json = JsonDocument.Parse(AssertEx.NotNull(result.Result as string));
        AssertEx.Equal(names.Length, json.RootElement.GetArrayLength());
        for (var index = 0; index < names.Length; index++)
        {
            var entry = json.RootElement[index];
            AssertEx.Equal(names[index], entry.GetProperty("name").GetString());
            AssertEx.Equal(decision.SentNames().Contains(names[index]) ? "next" : "too_large", entry.GetProperty("status").GetString());
        }

        AssertEx.True(Budget(reduced.EstimatedTokensAfter - 1).ExceedsWindow);
        AssertEx.Equal(full, ((FunctionResultContent)messages[^1].Contents.Single()).Result as string);
    }

    [Test]
    public async Task CountFilteredSelection_AcceptsOfferedOrHiddenNamesOnlyFromTheBoundArray()
    {
        var function = new ListToolsFunction([
            .. new[]
            {
                "shown",
                "hidden",
                "outside"
            }.Select(name => AIFunctionFactory.Create(() => "ok", name))
        ]);
        var decision = Decision(["shown"], ["hidden"]);
        function.Bind(decision);

        AssertEx.Equal("""{"selected":true}""", await function.InvokeAsync(new AIFunctionArguments
        {
            ["name"] = "shown"
        }) as string);
        AssertEx.False(decision.SentNames().Contains("hidden"));
        var rejected = await function.InvokeAsync(new AIFunctionArguments
        {
            ["name"] = "outside"
        }) as string;
        AssertEx.Contains(AssertEx.NotNull(rejected), "Tool unavailable");
        AssertEx.False(decision.SentNames().Contains("outside"));
        AssertEx.Equal("""{"selected":true}""", await function.InvokeAsync(new AIFunctionArguments
        {
            ["name"] = "hidden"
        }) as string);
        AssertEx.True(decision.SentNames().SetEquals(["shown", "hidden"]));
    }

    [Test]
    public async Task InvokeAsync_WhenNothingIsHidden_ReturnsAnEmptyArray()
    {
        var function = new ListToolsFunction(Tools(("read_file", "Reads a file.")));
        function.Bind(Decision(offered: ["read_file"], hidden: []));

        AssertEx.Equal("[]", await function.InvokeAsync(new AIFunctionArguments()) as string);
    }

    [Test]
    public async Task InvokeAsync_WithNoBoundDecision_ReturnsAnEmptyArrayAndRevealsNothing()
    {
        var function = new ListToolsFunction(Tools(("read_file", "Reads a file.")));

        AssertEx.Equal("[]", await function.InvokeAsync(new AIFunctionArguments()) as string);
        AssertEx.Null(function.BoundDecision, "An unbound invocation is defined, not exceptional: no throw, no ambient lookup.");
    }

    [Test]
    public async Task InvokeAsync_WithTwoDecisionsBound_RevealsOnlyOnTheMostRecentlyBoundOne()
    {
        var function = new ListToolsFunction(Tools(("deploy", "Deploys."), ("search", "Searches.")));
        var superseded = Decision(offered: [], hidden: ["deploy"]);
        var current = Decision(offered: [], hidden: ["search"]);

        function.Bind(superseded);
        function.Bind(current);
        _ = await function.InvokeAsync(new AIFunctionArguments());

        AssertEx.True(current.IsRevealed("search"), "The reveal lands on the decision for the array the model was looking at.");
        AssertEx.False(superseded.IsRevealed("deploy"), "A superseded decision is never written to.");
    }

    [Test]
    public void InvokeAsync_AcceptsOnlyAnOptionalName_AndReadsNoAmbientKey()
    {
        var function = new ListToolsFunction(Tools(("read_file", "Reads a file.")));

        var properties = function.JsonSchema.GetProperty("properties");

        AssertEx.Equal("name", properties.EnumerateObject().Single().Name);
        AssertEx.False(function.JsonSchema.TryGetProperty("required", out _));
        AssertEx.Equal("list_tools", function.Name);
        AssertEx.Equal("list_tools", ListToolsFunction.ToolName);
    }

    private static async Task<List<HiddenToolView>> ListAsync(ListToolsFunction function)
    {
        var json = await function.InvokeAsync(new AIFunctionArguments()) as string;
        return JsonSerializer.Deserialize<List<HiddenToolView>>(AssertEx.NotNull(json), JsonSerializerOptions.Web) ?? [];
    }

    private static List<AITool> Tools(params (string Name, string Description)[] tools)
    {
        return [.. tools.Select(static tool => AIFunctionFactory.Create(() => "ok", tool.Name, tool.Description))];
    }

    private static ArrayDecision Decision(string[] offered, string[] hidden)
    {
        return new ArrayDecision
        {
            OfferedNames = offered,
            HiddenNames = hidden
        };
    }

    private sealed record HiddenToolView(string Name, string Description);
}
