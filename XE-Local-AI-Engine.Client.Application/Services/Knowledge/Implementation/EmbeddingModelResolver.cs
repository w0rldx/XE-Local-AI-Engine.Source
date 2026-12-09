namespace XE_Local_AI_Engine.Client.Services.Knowledge.Implementation;

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using XE_Local_AI_Engine.Client.Services.NodeSettings;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

/// <inheritdoc />
/// <remarks>
///     The provider is the engine: its listing names models by routing id and carries each one's artifact key, and only
///     models that serve embeddings are candidates. The resolution keeps the two apart, routing id for provider calls,
///     artifact key for the vector identity.
/// </remarks>
public sealed class EmbeddingModelResolver : IEmbeddingModelResolver
{
    private readonly KnowledgeBaseOptions _options;
    private readonly InferenceRuntimeRegistry? _runtimes;
    private readonly INodeSettingsStore _settingsStore;

    /// <param name="runtimes">The node's runtimes, for the engine's llama.cpp listing; absent where the caller's provider is not the engine.</param>
    public EmbeddingModelResolver(IOptions<KnowledgeBaseOptions> options, INodeSettingsStore settingsStore, InferenceRuntimeRegistry? runtimes = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options.Value;
        ArgumentNullException.ThrowIfNull(settingsStore);
        _settingsStore = settingsStore;
        _runtimes = runtimes;
    }

    public async Task<EmbeddingModelResolution> ResolveAsync(ILocalModelProvider provider, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(provider);

        // The stored pin wins over the configured name, read live so an operator save applies on the next resolve.
        var pinnedName = (await _settingsStore.LoadAsync(cancellationToken)).KnowledgeEmbeddingModelName;
        if (string.IsNullOrWhiteSpace(pinnedName))
        {
            pinnedName = null;
        }

        var effectiveName = pinnedName?.Trim() ?? _options.EmbeddingModelName;

        // A pin from before routing ids can never be routed: say so, and never fall back to another embedder.
        if (pinnedName is not null && !RuntimeModelId.TryParse(effectiveName, out _, out _))
        {
            return Unresolved(effectiveName, pinnedModelStale: true);
        }

        IReadOnlyList<LocalModelDescriptor> installed;
        try
        {
            installed = [.. (await ListAsync(provider, cancellationToken)).Where(static model => model.ServesEmbeddings)];
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // Provider process down, transport error or unmapped provider: keep the configured name so the caller's
            // graceful "not available" path fires. NOT confident, never a vector identity; no model or chunk text involved.
            return Unresolved(effectiveName);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // A provider request TIMEOUT surfaces as TaskCanceledException even though the CALLER never cancelled; the
            // filter separates them, so an unfired caller token means timeout and degrades, and a real cancel rethrows.
            return Unresolved(effectiveName);
        }

        // (1) Exact pinned or configured name is installed → keep it.
        var exactMatch = installed.FirstOrDefault(descriptor =>
            string.Equals(descriptor.ModelName, effectiveName, StringComparison.OrdinalIgnoreCase));
        if (exactMatch is not null)
        {
            return ResolveInstalled(exactMatch);
        }

        // A pinned model that is not installed never falls back: another embedder would silently re-embed the corpus.
        if (pinnedName is not null)
        {
            return Unresolved(effectiveName, pinnedModelMissing: true, inventoryRead: true);
        }

        // (2) Nothing pinned yet: the same pick the recommended-download endpoint reports (recommended model first).
        var embeddingModel = RecommendedEmbeddingModel.PickInstalled(installed);
        if (embeddingModel is not null)
        {
            return ResolveInstalled(embeddingModel);
        }

        // (3) Nothing installed matches → keep the configured name, NOT confident (graceful failure downstream).
        return Unresolved(effectiveName, inventoryRead: true);
    }

    // The engine leaves a runtime whose listing failed out of its answer, which would read as "not installed". llama.cpp, the one runtime
    // that serves embeddings, is asked through its own facet instead, so an unreadable inventory stays unread and the caller waits.
    private Task<IReadOnlyList<LocalModelDescriptor>> ListAsync(ILocalModelProvider provider, CancellationToken cancellationToken) =>
        provider is EngineRuntimeModelProvider && _runtimes?.Find(RuntimeIds.LlamaCpp) is { } llama
            ? llama.Get<IRuntimeServing>().ListOfferableAsync(cancellationToken)
            : provider.ListModelsAsync(cancellationToken);

    // Not confident: the name only degrades gracefully downstream and is never a vector identity.
    private static EmbeddingModelResolution Unresolved(string effectiveName,
        bool pinnedModelMissing = false,
        bool pinnedModelStale = false,
        bool inventoryRead = false) =>
        new()
        {
            RoutingModelId = effectiveName,
            ArtifactKey = RuntimeModelId.TryParse(effectiveName, out _, out var artifactKey) ? artifactKey : effectiveName,
            IsConfident = false,
            PinnedModelMissing = pinnedModelMissing,
            PinnedModelStale = pinnedModelStale,
            InventoryRead = inventoryRead
        };

    // An unread header, or one cut before any pooling key, leaves the model's pooling, and so its vector identity, unknown:
    // degrade as for an unread inventory (nothing stale, nothing reset) until a listing reads it.
    private static EmbeddingModelResolution ResolveInstalled(LocalModelDescriptor descriptor) =>
        descriptor is { HeaderUnread: true } or { HeaderTruncated: true, PoolingType: null }
            ? Unresolved(descriptor.ModelName)
            : CreateConfidentResolution(descriptor);

    private static EmbeddingModelResolution CreateConfidentResolution(LocalModelDescriptor descriptor)
    {
        // The identity material is the runtime id and the artifact key, the same bytes the pre-routing-id provider name and model name
        // were, so kept vectors and their revision fingerprints stay valid and re-pinning the same model never reindexes.
        var runtimeId = descriptor.RuntimeId ?? descriptor.ProviderName;
        var artifactKey = descriptor.ArtifactKey ?? descriptor.ModelName;

        // Prefer the provider's immutable content/source revision. Older providers may not expose one, so retain a
        // deterministic inventory-record fallback; hashing prevents the revision or timestamp becoming identifier text.
        var modifiedTicks = descriptor.ModifiedAt?.UtcDateTime.Ticks.ToString(CultureInfo.InvariantCulture) ?? "unknown";
        var sizeBytes = descriptor.SizeBytes?.ToString(CultureInfo.InvariantCulture) ?? "unknown";
        var immutableRevision = string.IsNullOrWhiteSpace(descriptor.RevisionFingerprint)
            ? $"inventory-record:{sizeBytes}:{modifiedTicks}"
            : $"provider-revision:{descriptor.RevisionFingerprint}";
        var material = string.Create(CultureInfo.InvariantCulture,
            $"inventory-v1\n{runtimeId}\n{artifactKey}\n{immutableRevision}");
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(material));
        return new EmbeddingModelResolution
        {
            RoutingModelId = descriptor.ModelName,
            ArtifactKey = artifactKey,
            IsConfident = true,
            InventoryRead = true,
            RevisionFingerprint = $"inventory-v1:{Convert.ToHexStringLower(digest)}",
            PoolingType = descriptor.PoolingType
        };
    }
}
