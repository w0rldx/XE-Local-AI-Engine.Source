namespace XE_Local_AI_Engine.Client.Services.ModelLab;

using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

/// <inheritdoc cref="IModelLabPromptTokensService" />
/// <remarks>
///     Asks the direct-inference facet of the model's runtime, which reads only a server already running the model and never
///     starts, loads or drains one, so no GPU gate or invocation slot is taken: rendering and tokenizing run no inference.
/// </remarks>
public sealed class ModelLabPromptTokensService : IModelLabPromptTokensService
{
    /// <summary>The most tokens one answer lists; the count still covers the whole prompt.</summary>
    internal const int MaxListedTokens = 8_192;

    private readonly InferenceRuntimeRegistry _runtimes;

    public ModelLabPromptTokensService(InferenceRuntimeRegistry runtimes)
    {
        ArgumentNullException.ThrowIfNull(runtimes);
        _runtimes = runtimes;
    }

    public async Task<ModelLabPromptTokens?> GetPromptTokensAsync(ModelLabPromptTokensQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);

        // The facet knows the model by its artifact key; anything but a routing id on a runtime with the facet is not loaded.
        if (!_runtimes.TryFindForModel(query.ModelName.Trim(), out var runtime, out var artifactKey)
            || !runtime.TryGet<IRuntimeDirectInference>(out var facet))
        {
            return null;
        }

        // As DirectInferenceService builds the run's messages: a blank system prompt sends no system message.
        var tokenization = await facet.TokenizeAsync(artifactKey, new PromptTokenizationRequest
        {
            SystemPrompt = string.IsNullOrWhiteSpace(query.SystemPrompt) ? null : query.SystemPrompt,
            Prompt = query.Prompt,
            DisableThinking = query.DisableThinking
        }, cancellationToken);
        if (tokenization is null)
        {
            return null;
        }

        var listed = tokenization.Tokens.Count > MaxListedTokens ? tokenization.Tokens.Take(MaxListedTokens).ToArray() : tokenization.Tokens;
        return new ModelLabPromptTokens
        {
            RenderedPrompt = tokenization.RenderedPrompt,
            Tokens =
            [
                .. listed.Select(static token => new ModelLabPromptToken
                {
                    Id = token.Id,
                    Piece = token.Piece,
                    Special = token.Special
                })
            ],
            TokenCount = tokenization.TokenCount,
            Truncated = tokenization.TokenCount > listed.Count,
            MeasuredBy = tokenization.MeasuredBy
        };
    }
}
