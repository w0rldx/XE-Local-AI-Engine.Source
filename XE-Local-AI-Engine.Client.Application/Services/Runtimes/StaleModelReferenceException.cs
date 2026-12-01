namespace XE_Local_AI_Engine.Client.Services.Runtimes;

/// <summary>Thrown where a stale model id would otherwise be routed; its message is the shared <see cref="StaleModelReference.Describe" /> text.</summary>
public sealed class StaleModelReferenceException : InvalidOperationException
{
    public StaleModelReferenceException(string surface, string value, string? suggestion = null)
        : base(StaleModelReference.Describe(surface, value, suggestion))
    {
        Surface = surface;
        Value = value;
        Suggestion = suggestion;
    }

    /// <summary>What the operator re-selects the model for, as the message names it.</summary>
    public string Surface { get; }

    /// <summary>The stale id as it was stored or requested.</summary>
    public string Value { get; }

    /// <summary>The installed routing id the message suggests, if any; never applied.</summary>
    public string? Suggestion { get; }
}
