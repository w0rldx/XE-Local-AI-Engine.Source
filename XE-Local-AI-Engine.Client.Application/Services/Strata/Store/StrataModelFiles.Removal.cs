namespace XE_Local_AI_Engine.Client.Services.Strata.Store;

using XE_Local_AI_Engine.Client.Services.Models;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.Strata.Contracts;

public sealed partial class StrataModelFiles
{
    internal static StrataRecipe? Affected(InstalledModelSnapshot snapshot) =>
        StrataRecipe.All.FirstOrDefault(recipe => snapshot.Members.Any(member => member.Role == InstalledModelPhysicalMemberRole.Weight
                                                                                 && member.SizeBytes == recipe.SourceBytes &&
                                                                                 string.Equals(member.Sha256, recipe.SourceSha256, StringComparison.OrdinalIgnoreCase)));

    internal static string RemovalConfirmation(StrataPublication item, bool lastSource) =>
        Digest($"{item.Key}/{item.Slot:N}/{item.Prepared}/{lastSource}/{string.Join(',', item.Consumers.Order())}");

    internal async Task<StrataRemoval?> PlanRemovalAsync(StrataRecipe recipe, string? confirmation, IEnumerable<string> aliases, CancellationToken ct)
    {
        var item = await PublishedAsync(recipe, ct);
        if (item is null)
        {
            return null;
        }

        var removing = aliases.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var lastSource = !(await SourcesAsync(ct)).Any(entry => Matches(recipe, entry) && !removing.Contains(entry.ModelName) && File.Exists(entry.LocalPath));
        if ((lastSource || confirmation is not null) && confirmation != RemovalConfirmation(item, lastSource))
        {
            throw new ModelOperationNotSupportedByProviderException("Check the original and confirm removal of the Strata preparation on the Models page.");
        }

        return new StrataRemoval
        {
            Key = recipe.StorageKey,
            Slot = item.Slot,
            Bytes = lastSource ? recipe.DerivedBytes : 0
        };
    }

    // The caller holds the recipe writer lock. After recovery, a replacement publication always wins.
    internal async Task ReclaimAfterCommitAsync(StrataRemoval removal, CancellationToken ct)
    {
        var recipe = StoredRecipe(removal.Key);
        var item = await PublishedAsync(recipe, ct);
        if (item is not null && item.Slot != removal.Slot)
        {
            return;
        }

        var sources = await SourcesAsync(ct);
        var record = await RegistrationAsync(recipe, ct);
        if (Source(recipe, record?.Source ?? string.Empty, sources) is { } survivor)
        {
            if (record is not null && record.Source != survivor.ModelName)
            {
                await SaveAsync(recipe, record with
                {
                    Source = survivor.ModelName,
                    Proof = null,
                    VerifiedAtUtc = null
                }, ct);
                await SyncToolsAsync(ct);
            }

            return;
        }

        // A receipt that relied on a second source never authorizes reclaiming the final copy.
        if (removal.Bytes == 0)
        {
            return;
        }

        if (item is not null)
        {
            await ReclaimAsync(recipe, item, ct);
        }

        await ForgetAsync(recipe, ct);
    }

    internal async Task<bool> RemoveRegistrationAsync(StrataRecipe recipe, CancellationToken ct)
    {
        await using var hold = Hold(recipe, exclusive: true);
        var record = await RegistrationAsync(recipe, ct);
        if (record is null)
        {
            return false;
        }

        await SaveAsync(recipe, record with
        {
            State = RuntimeArtifactState.Deleting,
            Proof = null,
            VerifiedAtUtc = null
        }, ct);
        var item = await PublishedAsync(recipe, ct);
        if (item is not null && item.Consumers.Contains(record.Consumer))
        {
            var remaining = item.Consumers.Where(id => id != record.Consumer).ToArray();
            if (remaining.Length == 0)
            {
                await ReclaimAsync(recipe, item, ct);
            }
            else
            {
                await PublishAsync(recipe, item with
                {
                    Consumers = remaining
                }, ct);
            }
        }

        await ForgetAsync(recipe, ct);
        return true;
    }

    private async Task ForgetAsync(StrataRecipe recipe, CancellationToken ct)
    {
        if (await RegistrationAsync(recipe, ct) is not null)
        {
            await _cleaner.ClearAsync(RoutingId(recipe), ct);
            File.Delete(Record(recipe));
            await SyncToolsAsync(ct);
        }
    }

    internal async Task ReclaimAsync(StrataRecipe recipe, StrataPublication item, CancellationToken ct)
    {
        if (item.Key != recipe.StorageKey || (await PublishedAsync(recipe, ct))?.Slot != item.Slot)
        {
            throw new InvalidDataException(Stale);
        }

        var directory = DirectoryFor(item);
        if (new DirectoryInfo(directory).LinkTarget is not null)
        {
            throw new InvalidDataException(Invalid);
        }

        var owned = new List<FileSystemInfo>();
        if (Directory.Exists(directory))
        {
            RequirePrivateDirectory(directory);
            // Never recurse through an unknown path or delete files outside this ABI's output list.
            Collect(new DirectoryInfo(directory), string.Empty);
            if (item.Prepared)
            {
                await PublishAsync(recipe, item with
                {
                    Prepared = false
                }, ct);
            }

            foreach (var member in owned)
            {
                member.Delete();
            }

            Directory.Delete(directory);
        }

        File.Delete(Manifest(recipe));

        void Collect(DirectoryInfo folder, string prefix)
        {
            foreach (var entry in folder.EnumerateFileSystemInfos())
            {
                var name = prefix + entry.Name;
                if (entry.LinkTarget is not null)
                {
                    throw new InvalidDataException(Invalid);
                }

                if (entry is DirectoryInfo child && name is "pack" or "pack/tokenizer")
                {
                    Collect(child, name + "/");
                }
                else if (entry is not FileInfo || !recipe.OwnsOutput(name, interrupted: !item.Prepared) || !OperatingSystem.IsLinux()
                         || !LinuxFileStatus.TryAppendIdentity(entry.FullName, directory: false, null))
                {
                    throw new InvalidDataException(Invalid);
                }

                owned.Add(entry);
            }
        }
    }
}
