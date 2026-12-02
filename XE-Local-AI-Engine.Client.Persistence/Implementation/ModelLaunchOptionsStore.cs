namespace XE_Local_AI_Engine.Client.Persistence.Implementation;

using Microsoft.EntityFrameworkCore;
using XE_Local_AI_Engine.Client.Persistence.Entities;
using XE_Local_AI_Engine.Client.Persistence.Stores;

/// <summary>Persistence boundary for <c>model_launch_options</c>; the <c>NOCASE</c> key makes every lookup case-insensitive.</summary>
public sealed class ModelLaunchOptionsStore : IModelLaunchOptionsStore
{
    private readonly NodeChatDbContext _dbContext;
    private readonly TimeProvider _timeProvider;

    public ModelLaunchOptionsStore(NodeChatDbContext dbContext, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        ArgumentNullException.ThrowIfNull(timeProvider);
        _dbContext = dbContext;
        _timeProvider = timeProvider;
    }

    public async Task<ModelLaunchOptionsRecord?> GetAsync(string modelName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelName);

        var entity = await _dbContext.ModelLaunchOptions
                                     .AsNoTracking()
                                     .FirstOrDefaultAsync(row => row.ModelName == modelName, cancellationToken);

        return entity is null
            ? null
            : new ModelLaunchOptionsRecord
            {
                ModelName = entity.ModelName,
                Threads = entity.Threads,
                ThreadsBatch = entity.ThreadsBatch,
                UpdatedAtUtc = entity.UpdatedAtUtc
            };
    }

    public async Task UpsertAsync(string modelName, int? threads, int? threadsBatch, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelName);

        var entity = await _dbContext.ModelLaunchOptions
                                     .FirstOrDefaultAsync(row => row.ModelName == modelName, cancellationToken);
        if (entity is null)
        {
            entity = new ModelLaunchOptions
            {
                ModelName = modelName
            };
            _ = _dbContext.ModelLaunchOptions.Add(entity);
        }

        entity.Threads = threads;
        entity.ThreadsBatch = threadsBatch;
        entity.UpdatedAtUtc = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        _ = await _dbContext.SaveChangesAsync(cancellationToken);
    }

    public async Task<bool> DeleteAsync(string modelName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelName);

        var deleted = await _dbContext.ModelLaunchOptions
                                      .Where(row => row.ModelName == modelName)
                                      .ExecuteDeleteAsync(cancellationToken);
        return deleted > 0;
    }
}
