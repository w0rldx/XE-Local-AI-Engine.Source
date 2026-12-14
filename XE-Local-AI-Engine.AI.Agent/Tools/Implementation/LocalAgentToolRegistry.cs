namespace XE_Local_AI_Engine.AI.Agent.Tools.Implementation;

using System.ComponentModel;
using System.Globalization;
using Microsoft.Extensions.AI;

internal sealed class LocalAgentToolRegistry : IAgentToolRegistry
{
    // Every descriptor emitted by this registry currently auto-executes. Approval remains a per-tool descriptor
    // property so the catalog and execution paths do not need to change when a tool requires approval.
    private const bool CatalogRequiresApproval = false;

    private readonly IReadOnlyList<LocalChatToolDescriptor> _descriptors;
    private readonly TimeProvider _timeProvider;
    private readonly IReadOnlyList<AITool> _tools;

    public LocalAgentToolRegistry(TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        _timeProvider = timeProvider;

        // Built here rather than in a helper so the GetCurrentTime method group binds to this instance's clock.
        _tools =
        [
            AIFunctionFactory.Create(GetCurrentTime),
            AIFunctionFactory.Create(Calculate)
        ];
        _descriptors = BuildDescriptors(_tools);
    }

    public IReadOnlyList<AITool> GetLocalChatTools()
    {
        return _tools;
    }

    public IReadOnlyList<LocalChatToolDescriptor> GetLocalChatToolDescriptors()
    {
        return _descriptors;
    }

    private static IReadOnlyList<LocalChatToolDescriptor> BuildDescriptors(IReadOnlyList<AITool> tools)
    {
        // Derive the offer-list schema FROM each generated AIFunction so the offered contract can never drift from
        // what the factory executes.
        return
        [
            .. tools.OfType<AIFunction>()
                    .Select(static function => new LocalChatToolDescriptor
                    {
                        Name = function.Name,
                        Description = function.Description,
                        ParameterSchema = function.JsonSchema.GetRawText(),
                        RequiresApproval = CatalogRequiresApproval,
                        // GetCurrentTime / Calculate are side-effect-free node-local reads.
                        Category = ToolCategory.ReadLocal
                    })
        ];
    }

    [Description("Returns the current UTC time, the local time, and today's date. Use it whenever the user asks what time or what day it is.")]
    private string GetCurrentTime(
        [Description("Optional IANA or Windows time-zone identifier (for example 'Europe/Berlin'). When omitted or unknown, the server's local time zone is used.")] string? timezone = null)
    {
        var utcNow = _timeProvider.GetUtcNow();
        var (zone, zoneResolved) = ResolveTimeZone(timezone);
        var zonedNow = TimeZoneInfo.ConvertTime(utcNow, zone);

        var zoneLabel = zoneResolved
            ? zone.Id
            : $"{zone.Id} (requested zone '{timezone}' was not recognized)";

        return string.Create(CultureInfo.InvariantCulture,
            $"UTC time: {utcNow:yyyy-MM-dd HH:mm:ss} UTC. " +
            $"Local time: {zonedNow:yyyy-MM-dd HH:mm:ss} ({zoneLabel}). " +
            $"Today's date: {zonedNow:dddd, dd MMMM yyyy}.");
    }

    [Description("Evaluates a basic arithmetic expression using +, -, *, / and parentheses, then returns the numeric result. Use it for any calculation the user asks for.")]
    private static string Calculate(
        [Description("The arithmetic expression to evaluate, for example '12 * 9' or '(3 + 4) / 2'. Only numbers and the operators + - * / ( ) are allowed.")] string expression)
    {
        if (!ArithmeticExpressionEvaluator.TryEvaluate(expression, out var result))
        {
            return ToolArgumentRepairResult.InvalidArguments("Unable to evaluate this expression. Use only numbers and the operators + - * / ( ). Division by zero is undefined.",
                default);
        }

        return string.Create(CultureInfo.InvariantCulture, $"{expression} = {result:0.############}");
    }

    private static TimeZoneResolution ResolveTimeZone(string? timezone)
    {
        if (string.IsNullOrWhiteSpace(timezone))
        {
            return new TimeZoneResolution(TimeZoneInfo.Local, true);
        }

        if (TimeZoneInfo.TryFindSystemTimeZoneById(timezone.Trim(), out var zone))
        {
            return new TimeZoneResolution(zone, true);
        }

        return new TimeZoneResolution(TimeZoneInfo.Local, false);
    }

    // The zone a time request resolved to. Resolved is false when the caller named a zone the host does not know and
    // the local zone was substituted, so the answer can say so.
    private readonly record struct TimeZoneResolution(TimeZoneInfo Zone, bool Resolved);
}
