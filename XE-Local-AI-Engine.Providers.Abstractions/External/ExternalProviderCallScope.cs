namespace XE_Local_AI_Engine.Providers.Abstractions.External;

/// <summary>A single approved text request. Its authority does not transfer to another route, retry or child call.</summary>
public sealed class ExternalProviderCallScope : IDisposable
{
    private static readonly AsyncLocal<ExternalProviderCallScope?> Active = new();
    private readonly Func<ExternalProviderBinding, CancellationToken, Task> _authorize;
    private int _used;

    public ExternalProviderCallScope(string modelId, string instructions, string prompt, int maxOutputTokens,
        Func<ExternalProviderBinding, CancellationToken, Task> authorize, Action<string>? displaySummary = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        ArgumentException.ThrowIfNullOrWhiteSpace(instructions);
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxOutputTokens);
        ArgumentNullException.ThrowIfNull(authorize);
        if (Active.Value is not null || ExternalModelId.Canonicalize(modelId) is not { } canonical)
        {
            throw new InvalidOperationException("An approved request must select one registered external model.");
        }

        ModelId = canonical;
        Instructions = instructions;
        Prompt = prompt;
        MaxOutputTokens = maxOutputTokens;
        _authorize = authorize;
        DisplaySummary = displaySummary;
        Active.Value = this;
    }

    public static ExternalProviderCallScope? Current => Active.Value;
    public string ModelId { get; }
    public string Instructions { get; }
    public string Prompt { get; }
    public int MaxOutputTokens { get; }
    public Action<string>? DisplaySummary { get; }

    public Task AuthorizeAsync(ExternalProviderBinding binding, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(binding);
        if (!ReferenceEquals(Active.Value, this) || binding.Registration.ModelId != ModelId || Interlocked.Exchange(ref _used, 1) != 0)
        {
            throw new InvalidOperationException("The external provider request has changed or was already attempted.");
        }

        return _authorize(binding, cancellationToken);
    }

    public void Dispose()
    {
        _ = Interlocked.Exchange(ref _used, 1);
        if (ReferenceEquals(Active.Value, this))
        {
            Active.Value = null;
        }
    }
}
