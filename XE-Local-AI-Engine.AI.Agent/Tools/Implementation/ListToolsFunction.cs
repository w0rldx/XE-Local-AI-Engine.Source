namespace XE_Local_AI_Engine.AI.Agent.Tools.Implementation;

using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;
using XE_Local_AI_Engine.AI.Agent.Invocation;
using XE_Local_AI_Engine.Providers.Abstractions.Tokenization;

/// <summary>
///     The escape hatch for the tool-relevance offer: an approval-free listing of the tools this turn
///     held back, which also REVEALS them so the very next round of the same turn can call one.
/// </summary>
/// <remarks>
///     <b>Binding is by object identity, not by key</b> — the hop calls <see cref="Bind" /> on the instance in the
///     INCOMING array, the object <c>FunctionInvokingChatClient</c> resolves against. An unbound invocation is defined,
///     not exceptional: it returns an empty array and reveals nothing. Appended AFTER
///     <c>InvocationToolResolver.ResolveAsync</c>, it is subject to neither the node approval policy nor
///     <c>AllowedToolNames</c>. See docs/wiki/04-agent-mode.md ("The lexical ranker and the `list_tools` escape hatch").
/// </remarks>
internal sealed class ListToolsFunction : AIFunction
{
    /// <summary>The tool name, matched at the offer's core-set check and by the hop's gate.</summary>
    public const string ToolName = "list_tools";

    /// <summary>Longest description returned per tool; a listing is a menu, not a second copy of the schema.</summary>
    internal const int MaxDescriptionLength = 200;

    /// <summary>The listed description of a held-back tool that does not fit the window-fitted offer's budget.</summary>
    internal const string DoesNotFitDescription = "Unavailable: schema exceeds this turn's tool budget.";

    internal const string DeferredDescription = "Call list_tools with this exact name to request its schema.";
    internal const string UnknownCostDescription = "Unavailable: schema cost unknown.";

    private static readonly JsonElement Schema = MetadataToolFunction.ParseSchema("""
                                                                                  {
                                                                                    "type": "object",
                                                                                    "properties": { "name": { "type": "string" } },
                                                                                    "additionalProperties": false
                                                                                  }
                                                                                  """);

    private static readonly JsonSerializerOptions ListingSerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly IList<AITool> _executableTools;

    private ArrayDecision? _decision;

    // Like ToolResultMedia, keep the alternative only for the lifetime of the exact result returned to the pipeline.
    private static readonly ConditionalWeakTable<string, string> CompactByResult = new();

    internal static string? CompactListing(string full) =>
        CompactByResult.TryGetValue(full, out var compact) ? compact : null;

    internal static HashSet<FunctionResultContent> DiscoveryResults(IEnumerable<ChatMessage> messages)
    {
        // A batch can share one ID (even blank). Results follow invocation order within each ID.
        var pending = new Dictionary<string, Queue<bool>>(StringComparer.Ordinal);
        var results = new HashSet<FunctionResultContent>(ReferenceEqualityComparer.Instance);
        foreach (var content in messages.SelectMany(static message => message.Contents))
        {
            switch (content)
            {
                case FunctionCallContent call:
                    if (!pending.TryGetValue(call.CallId, out var calls))
                    {
                        calls = new Queue<bool>();
                        pending.Add(call.CallId, calls);
                    }

                    calls.Enqueue(call.Name == ToolName);
                    break;
                case FunctionResultContent result when pending.TryGetValue(result.CallId, out var matches):
                    if (matches.TryDequeue(out var discovery) && discovery)
                    {
                        _ = results.Add(result);
                    }

                    break;
            }
        }

        return results;
    }

    /// <param name="executableTools">
    ///     The turn's executable tool list, checked for membership and each hidden tool's <see cref="AITool.Description" />. The
    ///     function never invokes anything in it.
    /// </param>
    public ListToolsFunction(IList<AITool> executableTools)
    {
        ArgumentNullException.ThrowIfNull(executableTools);
        _executableTools = executableTools;
    }

    public override string Name => ToolName;

    public override string Description => ToolDescription;

    public override JsonElement JsonSchema => Schema;

    /// <summary>This tool's name, description and schema as one text unit, for a caller sizing an offer that will include it.</summary>
    internal static string BudgetDefinition => string.Concat(ToolName, "\n", ToolDescription, "\n", TokenEstimatorCalibrationStore.RenderToolSchema(Schema));

    private const string ToolDescription =
        "List withheld tools. Pass an exact name to prioritize that tool next, even if displaced. Only schemas that fit can be offered.";

    /// <summary>
    ///     Binds the decision for the array this instance is about to be sent in. Called by the hop on the object it
    ///     located in the incoming array, immediately before the narrowed clone goes downstream.
    /// </summary>
    internal void Bind(ArrayDecision decision)
    {
        Volatile.Write(ref _decision, decision);
    }

    /// <summary>The currently bound decision, or <see langword="null" />. Test seam for the binding proof.</summary>
    internal ArrayDecision? BoundDecision => Volatile.Read(ref _decision);

    protected override ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var decision = Volatile.Read(ref _decision);
        if (arguments.Count > 0)
        {
            var name = arguments.TryGetValue("name", out var value)
                ? value switch
                {
                    string text => text,
                    JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
                    _ => null
                }
                : null;
            var selected = arguments.Count == 1 && !string.IsNullOrWhiteSpace(name)
                                                && _executableTools.Any(tool => tool.Name == name) && decision?.TrySelect(name) == true;
            return ValueTask.FromResult<object?>(selected
                ? """{"selected":true}"""
                : """{"error":"Tool unavailable. Do not retry this name. Use an offered tool or an exact name from the list."}""");
        }

        if (decision is null || decision.HiddenNames.Count == 0)
        {
            return ValueTask.FromResult<object?>("[]");
        }

        // Under a window-fitted offer only the tools that fit its budget become callable; the listing says so of the rest.
        var revealable = decision.RevealableNames();
        var listing = decision.HiddenNames.Select(name => new
        {
            Name = name,
            Status = Status(name)
        }).ToList();
        var full = JsonSerializer.Serialize(listing.Select(tool => new
        {
            tool.Name,
            Description = tool.Status switch
            {
                "next" => DescribeTool(tool.Name),
                "request" => DeferredDescription,
                "too_large" => DoesNotFitDescription,
                _ => UnknownCostDescription
            }
        }), ListingSerializerOptions);
        CompactByResult.Add(full, JsonSerializer.Serialize(listing, ListingSerializerOptions));

        decision.Reveal(revealable);
        return ValueTask.FromResult<object?>(full);

        string Status(string name)
        {
            if (decision.FittedOffer is not { } fitted || revealable.Contains(name, StringComparer.Ordinal))
            {
                return "next";
            }

            if (!fitted.TokenCosts.TryGetValue(name, out var cost) || cost < 0)
            {
                return "unknown_cost";
            }

            return cost > fitted.RankedTokenBudget ? "too_large" : "request";
        }
    }

    private string DescribeTool(string name)
    {
        var description = _executableTools.FirstOrDefault(tool => string.Equals(tool.Name, name, StringComparison.Ordinal))?.Description ?? string.Empty;

        // One line each: a newline in a description would otherwise turn a menu into a wall of text.
        description = description.ReplaceLineEndings(" ").Trim();

        return description.Length <= MaxDescriptionLength ? description : description[..MaxDescriptionLength];
    }
}
