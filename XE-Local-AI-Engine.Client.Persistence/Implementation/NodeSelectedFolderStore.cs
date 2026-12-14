namespace XE_Local_AI_Engine.Client.Persistence.Implementation;

using System.Text;
using Microsoft.EntityFrameworkCore;
using XE_Local_AI_Engine.Client.Persistence.Entities;
using XE_Local_AI_Engine.Client.Persistence.Stores;

/// <summary>
///     Persistence boundary for node selected folder data.
/// </summary>
public sealed class NodeSelectedFolderStore : INodeSelectedFolderStore
{
    private readonly NodeChatDbContext _dbContext;
    private readonly TimeProvider _timeProvider;

    public NodeSelectedFolderStore(NodeChatDbContext dbContext, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        ArgumentNullException.ThrowIfNull(timeProvider);
        _dbContext = dbContext;
        _timeProvider = timeProvider;
    }

    public async Task<SelectedFolderRecord> AddAsync(string folderAlias, string hostPath, SelectedFolderMode mode, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folderAlias);
        ArgumentException.ThrowIfNullOrWhiteSpace(hostPath);

        var entity = CreateFolder(folderAlias, hostPath, mode, _timeProvider.GetUtcNow().ToUnixTimeMilliseconds());
        _ = _dbContext.SelectedFolders.Add(entity);
        try
        {
            _ = await _dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException exception)
        {
            // The unique alias index is the backstop when a concurrent registration races past the resolver's pre-check.
            throw new SelectedFolderAliasConflictException($"A selected folder with alias '{folderAlias}' is already registered.", exception);
        }

        return ToRecord(entity);
    }

    public async Task<SelectedFolderRecord?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var entity = await _dbContext.SelectedFolders
                                     .AsNoTracking()
                                     .FirstOrDefaultAsync(folder => folder.Id == id && folder.RevokedAtUtc == null, cancellationToken);

        return entity is null ? null : ToRecord(entity);
    }

    public async Task<SelectedFolderRecord?> GetByAliasAsync(string folderAlias, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folderAlias);

        var entity = await _dbContext.SelectedFolders
                                     .AsNoTracking()
                                     .FirstOrDefaultAsync(folder => folder.Alias == folderAlias && folder.RevokedAtUtc == null, cancellationToken);

        return entity is null ? null : ToRecord(entity);
    }

    public async Task<IReadOnlyList<SelectedFolderRecord>> ListAsync(CancellationToken cancellationToken = default)
    {
        var entities = await _dbContext.SelectedFolders
                                       .AsNoTracking()
                                       .Where(folder => folder.RevokedAtUtc == null)
                                       .OrderBy(folder => folder.CreatedAtUtc)
                                       .ToListAsync(cancellationToken);

        return entities.Select(ToRecord).ToArray();
    }

    public async Task<bool> RevokeAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var revokedAtUtc = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        var affected = await _dbContext.SelectedFolders
                                       .Where(folder => folder.Id == id && folder.RevokedAtUtc == null)
                                       .ExecuteUpdateAsync(setters => setters.SetProperty(folder => folder.RevokedAtUtc, revokedAtUtc), cancellationToken);

        return affected == 1;
    }

    internal static NodeSelectedFolder CreateFolder(string folderAlias, string hostPath, SelectedFolderMode mode, long createdAtUtc) =>
        new()
        {
            Id = Guid.NewGuid(),
            Alias = folderAlias,
            HostPath = Encoding.UTF8.GetBytes(hostPath),
            Mode = mode,
            CreatedAtUtc = createdAtUtc
        };

    private static SelectedFolderRecord ToRecord(NodeSelectedFolder entity)
    {
        return new SelectedFolderRecord
        {
            Id = entity.Id,
            Alias = entity.Alias,
            HostPath = Encoding.UTF8.GetString(entity.HostPath),
            Mode = entity.Mode,
            CreatedAtUtc = entity.CreatedAtUtc,
            RevokedAtUtc = entity.RevokedAtUtc
        };
    }
}
