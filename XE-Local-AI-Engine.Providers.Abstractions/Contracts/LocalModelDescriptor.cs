namespace XE_Local_AI_Engine.Providers.Abstractions.Contracts;

using System.Text.Json.Serialization;

public sealed record LocalModelDescriptor
{
    /// <summary>Typed acquisition provenance; null for legacy/unknown provider entries.</summary>
    public LocalModelOrigin? Origin { get; init; }

    /// <summary>Aggregate content identity across weight and optional projector members.</summary>
    public string? ModelContentFingerprint { get; init; }

    [JsonRequired]
    public required string ModelName { get; init; }

    [JsonRequired]
    public required string ProviderName { get; init; }

    /// <summary>The runtime serving the model when it is one of the node's own runtimes (<see cref="ModelName" /> is then its routing id), else null.</summary>
    public string? RuntimeId { get; init; }

    /// <summary>The runtime's own key for the model (GGUF registry key, vLLM record id) when <see cref="RuntimeId" /> is set, else null.</summary>
    public string? ArtifactKey { get; init; }

    /// <summary>The runtime's human name for the model (a vLLM catalog name), or null when the model name is all there is.</summary>
    public string? DisplayName { get; init; }

    /// <summary>Whether the model serves embeddings; embedding pickers offer only such models.</summary>
    public bool ServesEmbeddings { get; init; }

    [JsonRequired]
    public required bool IsAvailable { get; init; }

    [JsonRequired]
    public required long? SizeBytes { get; init; }

    [JsonRequired]
    public required DateTimeOffset? ModifiedAt { get; init; }

    /// <summary>
    ///     Immutable installed-weight revision when the provider exposes one: a content digest for a GGUF, or a
    ///     source revision when content hashing was unavailable. Consumers may use this to invalidate same-name caches.
    /// </summary>
    public string? RevisionFingerprint { get; init; }

    [JsonRequired]
    public required int? MaxContextTokens { get; init; }

    /// <summary>
    ///     Whether the model's chat template advertises tool / function calling. Detected offline from the GGUF chat
    ///     template. Defaults to <see langword="false" /> — the safe default that offers no tools to a
    ///     model whose capability could not be determined.
    /// </summary>
    public bool IsToolCapable { get; init; }

    /// <summary>
    ///     Whether the model's chat template advertises a reasoning / thinking channel. Detected offline from the GGUF
    ///     chat template. Defaults to <see langword="false" /> so a non-reasoning model is never offered a graded effort.
    /// </summary>
    public bool IsReasoningCapable { get; init; }

    /// <summary>
    ///     Whether the model reasons NATIVELY: its chat template bakes reasoning onto its own channel with no graded
    ///     <c>think:&lt;level&gt;</c> switch (the OpenAI harmony family, e.g. gpt-oss). Defaults to
    ///     <see langword="false" />.
    /// </summary>
    /// <remarks>
    ///     Distinct from — and mutually exclusive with — <see cref="IsReasoningCapable" />: a native model must NOT be
    ///     routed into the graded path, which would send a <c>think</c> field its template ignores and an
    ///     <c>enable_thinking</c> kwarg it does not have.
    /// </remarks>
    public bool IsNativeReasoningCapable { get; init; }

    /// <summary>
    ///     Whether llama-server can ENFORCE a per-request <c>reasoning_budget_tokens</c> for this model — that is,
    ///     whether its chat template renders a literal reasoning END marker (<c>&lt;/think&gt;</c>, gemma-4's
    ///     <c>&lt;channel|&gt;</c>, …).
    /// </summary>
    /// <remarks>
    ///     llama.cpp writes the budget onto the sampler only when its chat-template classification produced a non-empty think-end-tag set;
    ///     with an empty set the field is accepted and silently ignored, and the model free-runs until the context window is gone. Read
    ///     ONLY alongside <see cref="IsReasoningCapable" />: the budget is sent exclusively on the graded branch. Defaults to
    ///     <see langword="true" />, the inert safe default — an unreadable template, or a runtime with no template detection, still gets
    ///     the budget sent, harmlessly ignored, rather than losing the cap that stops a reasoning model consuming its whole window.
    /// </remarks>
    public bool ReasoningBudgetEnforceable { get; init; } = true;

    /// <summary>
    ///     Whether the model can accept image input (vision / multimodal). Defaults to <see langword="false" />.
    /// </summary>
    /// <remarks>
    ///     True only when a multimodal projector (<c>mmproj</c>) companion is present locally for this model — the same
    ///     file that gates the llama-server <c>--mmproj</c> launch argument, so this flag never claims a vision
    ///     capability the runtime cannot serve.
    /// </remarks>
    public bool IsMultimodalCapable { get; init; }

    /// <summary>
    ///     The capability tokens (for example <c>completion</c>, <c>tools</c>, <c>thinking</c>,
    ///     <c>native_reasoning</c>, <c>vision</c>) detected for the model. Empty when no capabilities could be determined.
    /// </summary>
    public IReadOnlyList<string> Capabilities { get; init; } = [];

    /// <summary>The model family (the GGUF architecture id), or null when unknown.</summary>
    public string? Family { get; init; }

    /// <summary>The parameter size label (<c>7B</c>, <c>568M</c>), or null when the model does not declare one.</summary>
    public string? ParameterSize { get; init; }

    /// <summary>The quantization label (<c>Q4_K_M</c>), or null when unknown.</summary>
    public string? QuantizationLevel { get; init; }

    /// <summary>
    ///     The GGUF's <c>&lt;arch&gt;.decision.type</c> family when the file is a native decision model (llama-server
    ///     serves it through <c>/v1/systemone</c>, never chat), or null for every other model.
    /// </summary>
    public string? DecisionType { get; init; }

    /// <summary>
    ///     The GGUF's <c>&lt;arch&gt;.pooling_type</c> as written (llama.cpp's <c>llama_pooling_type</c>), or null when the
    ///     header declares none. An embedding model launches with, and its vectors are identified by, the pooling it implies.
    /// </summary>
    public long? PoolingType { get; init; }

    /// <summary>
    ///     Whether the GGUF header could not be read on this listing (an I/O or access failure), so the header facts above are
    ///     unknown rather than absent. A header that parses, malformed or not, is never unread; the next listing reads it again.
    /// </summary>
    public bool HeaderUnread { get; init; }

    /// <summary>
    ///     Whether the GGUF key-value section runs past the bounded header read, so a fact written after the read limit is
    ///     unknown rather than absent: a null <see cref="PoolingType" /> then means "not reached", not "declares none".
    /// </summary>
    public bool HeaderTruncated { get; init; }
}
