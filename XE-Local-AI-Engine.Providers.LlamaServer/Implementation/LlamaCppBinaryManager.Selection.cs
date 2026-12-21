namespace XE_Local_AI_Engine.Providers.LlamaServer.Implementation;

using System.Collections.Concurrent;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;

/// <summary>
///     Selection read of <see cref="LlamaCppBinaryManager" />: the executable a serve would launch now, named as the serve names
///     it, without a request or a write.
/// </summary>
public sealed partial class LlamaCppBinaryManager
{
    // Per variant, the prebuilt tag the last unrefused ensure served and the recorded tag it read: when only the live catalog
    // decides (a record below the floor), the one selection the filesystem cannot tell.
    private readonly ConcurrentDictionary<GpuVariant, ServedSelection> _servedSelections = new();

    /// <inheritdoc />
    /// <remarks>
    ///     Mirrors <c>EnsureCoreAsync</c>'s selection. Where the live catalog decides, it repeats what the last ensure of this
    ///     process served from the same record, which the next ensure changes only when the catalog's answer does; before
    ///     any such ensure it answers null.
    /// </remarks>
    public async Task<string?> FindSelectedServerPathAsync(GpuVariant variant, CancellationToken ct)
    {
        if (_overrideOptions?.IsActive == true)
        {
            return OverrideFullPathOrNull(_overrideOptions.ServerPath!);
        }

        var installed = _installedRuntimeStore is null ? null : await _installedRuntimeStore.ReadAsync(ct).ConfigureAwait(false);
        if (installed?.SourceBuildPath is { Length: > 0 })
        {
            return ManagedSourceServerPath(installed);
        }

        if (installed is { ExactVersion: true })
        {
            return installed.Variant == variant && InstalledTagServedFirst(variant, installed) is { } exact
                ? ResolvePrebuiltServer(exact, variant)
                : null;
        }

        var (refusal, tagOnDisk) = await ReadImplicitAcquisitionAsync(variant, installed, ct).ConfigureAwait(false);
        var tag = refusal is null ? InstalledTagServedFirst(variant, installed) ?? LastServedTag(variant, installed) : tagOnDisk;
        return tag is null ? null : ResolvePrebuiltServer(tag, variant);
    }

    // What the last unrefused ensure of the variant served, while the record still names the tag it read.
    private string? LastServedTag(GpuVariant variant, InstalledRuntimeState? installed) =>
        _servedSelections.TryGetValue(variant, out var served) && string.Equals(served.InstalledTag, installed?.Tag, StringComparison.Ordinal)
            ? served.ServedTag
            : null;

    // A refused ensure (the Offline profile) forgets it: a later unrefused read must not repeat a choice made under another policy.
    private void RememberServedTag(GpuVariant variant, InstalledRuntimeState? installed, string? refusal, string servedTag)
    {
        if (refusal is null)
        {
            _servedSelections[variant] = new ServedSelection(installed?.Tag, servedTag);
        }
        else
        {
            _ = _servedSelections.TryRemove(variant, out _);
        }
    }

    private readonly record struct ServedSelection(string? InstalledTag, string ServedTag);
}
