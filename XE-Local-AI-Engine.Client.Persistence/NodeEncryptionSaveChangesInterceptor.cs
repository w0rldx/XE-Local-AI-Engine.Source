namespace XE_Local_AI_Engine.Client.Persistence;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

public sealed class NodeEncryptionSaveChangesInterceptor : SaveChangesInterceptor
{
    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        EncryptTrackedPayloads(eventData.Context);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EncryptTrackedPayloads(eventData.Context);
        return ValueTask.FromResult(result);
    }

    public override int SavedChanges(SaveChangesCompletedEventData eventData, int result)
    {
        RestoreTrackedPayloads(eventData.Context);
        return result;
    }

    public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData,
        int result,
        CancellationToken cancellationToken = default)
    {
        RestoreTrackedPayloads(eventData.Context);
        return ValueTask.FromResult(result);
    }

    public override void SaveChangesFailed(DbContextErrorEventData eventData)
    {
        RestoreTrackedPayloads(eventData.Context);
    }

    public override Task SaveChangesFailedAsync(DbContextErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        RestoreTrackedPayloads(eventData.Context);
        return Task.CompletedTask;
    }

    private static void EncryptTrackedPayloads(DbContext? context)
    {
        if (context is not NodeChatDbContext node)
        {
            return;
        }

        node.PendingRestores = [];
        // Entries detects changes across the whole context. Collect writes once, then retain registry order.
        var writes = node.ChangeTracker.Entries()
                         .Where(entry => entry.State is EntityState.Added or EntityState.Modified)
                         .ToLookup(entry => NodeEncryptedColumns.TryGet(entry.Entity.GetType(), out var columns) ? columns : null);
        foreach (var entity in NodeEncryptedColumns.Entities)
        {
            foreach (var entry in writes[entity])
            {
                entity.EncryptTracked(entry, node.PendingRestores);
            }
        }
    }

    internal static void RestoreTrackedPayloads(DbContext? context)
    {
        if (context is not NodeChatDbContext node || node.PendingRestores is not { } pending)
        {
            return;
        }

        node.PendingRestores = null;
        foreach (var item in pending)
        {
            var property = item.PropertyEntry;
            var state = property.EntityEntry.State;
            if (state == EntityState.Detached)
            {
                continue;
            }

            // Only EF's accepted changes advance the snapshot. Failures and deferred acceptance must remain pending.
            property.CurrentValue = item.Plaintext;
            if (state == EntityState.Unchanged)
            {
                property.OriginalValue = item.Plaintext;
                property.IsModified = false;
            }
        }
    }
}
