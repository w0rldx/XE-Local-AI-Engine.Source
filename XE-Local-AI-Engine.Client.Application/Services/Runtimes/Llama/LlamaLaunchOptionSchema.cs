namespace XE_Local_AI_Engine.Client.Services.Runtimes.Llama;

using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

/// <summary>
///     The llama.cpp launch-option schema, v1: per-model <c>threads</c> (<c>-t</c>) and <c>threads-batch</c>
///     (<c>-tb</c>), each automatic or a whole number from 1 to the host's logical core count.
/// </summary>
public static class LlamaLaunchOptionSchema
{
    /// <summary>Generation threads (<c>-t</c>).</summary>
    public const string Threads = "threads";

    /// <summary>Prompt-batch threads (<c>-tb</c>).</summary>
    public const string ThreadsBatch = "threads-batch";

    /// <summary>The smallest accepted thread count.</summary>
    public const int MinimumThreads = 1;

    /// <summary>The largest accepted thread count: the host's logical cores.</summary>
    public static int MaximumThreads => Environment.ProcessorCount;

    /// <summary>The schema this node offers.</summary>
    public static LaunchOptionSchema Schema { get; } = new()
    {
        Fields = [ThreadField(Threads), ThreadField(ThreadsBatch)]
    };

    /// <summary>Whether <paramref name="value" /> is an acceptable thread count on this host.</summary>
    public static bool IsInRange(long value) =>
        value >= MinimumThreads && value <= MaximumThreads;

    private static LaunchOptionField ThreadField(string key) =>
        new()
        {
            Key = key,
            Kind = LaunchOptionKind.WholeNumber,
            Nullable = true,
            Minimum = MinimumThreads,
            Maximum = MaximumThreads,
            Choices = []
        };
}
