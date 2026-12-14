namespace XE_Local_AI_Engine.Client.Persistence.Implementation;

using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using XE_Local_AI_Engine.Client.Persistence.Entities;
using XE_Local_AI_Engine.Client.Persistence.Stores;

public sealed class DevelopmentTemplateStore : IDevelopmentTemplateStore
{
    private readonly NodeChatDbContext _dbContext;
    private readonly TimeProvider _timeProvider;

    public DevelopmentTemplateStore(NodeChatDbContext dbContext, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        ArgumentNullException.ThrowIfNull(timeProvider);
        _dbContext = dbContext;
        _timeProvider = timeProvider;
    }

    public async Task<IReadOnlyList<DevelopmentTemplateSnapshot>> ListAsync(CancellationToken cancellationToken = default)
    {
        var templates = await _dbContext.DevelopmentTemplates.AsNoTracking()
                                        .OrderBy(entity => entity.Alias)
                                        .ToListAsync(cancellationToken);
        return templates.Select(Snapshot).ToArray();
    }

    public async Task<DevelopmentTemplateSnapshot> GetAsync(Guid templateId, CancellationToken cancellationToken = default)
    {
        var template = await _dbContext.DevelopmentTemplates.AsNoTracking()
                                       .SingleOrDefaultAsync(entity => entity.Id == templateId, cancellationToken)
                       ?? throw new DevelopmentNotFoundException($"Development template '{templateId}' was not found.");
        return Snapshot(template);
    }

    public async Task<DevelopmentTemplateSnapshot> AddAsync(string templateAlias,
        string hostPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(templateAlias);
        ArgumentException.ThrowIfNullOrWhiteSpace(hostPath);

        var template = new DevelopmentTemplate
        {
            Id = Guid.NewGuid(),
            Alias = templateAlias,
            HostPath = Encoding.UTF8.GetBytes(hostPath),
            CreatedAtUtc = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds(),
            Version = 1
        };
        _dbContext.DevelopmentTemplates.Add(template);
        try
        {
            _ = await _dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException exception)
        {
            // The unique alias index is the authority; a pre-check would still race two concurrent adds.
            throw new DevelopmentTemplateAliasInUseException($"A Development template named '{templateAlias}' already exists.", exception);
        }

        return Snapshot(template);
    }

    public async Task<bool> RemoveAsync(Guid templateId, CancellationToken cancellationToken = default)
    {
        var template = await _dbContext.DevelopmentTemplates
                                       .SingleOrDefaultAsync(entity => entity.Id == templateId, cancellationToken);
        if (template is null)
        {
            return false;
        }

        // Materialization rows deliberately survive: they carry their own copy of the template path and commit, so a
        // project created from this template keeps its provenance after the template is unregistered.
        _dbContext.DevelopmentTemplates.Remove(template);
        _ = await _dbContext.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<Guid> RegisterMaterializationAsync(string repositoryAlias,
        string destination,
        DevelopmentTemplateSnapshot sourceTemplate,
        string templateCommit,
        Action publish,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryAlias);
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);
        ArgumentNullException.ThrowIfNull(sourceTemplate);
        ArgumentException.ThrowIfNullOrWhiteSpace(templateCommit);
        ArgumentNullException.ThrowIfNull(publish);

        var now = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        var folder = NodeSelectedFolderStore.CreateFolder(repositoryAlias, destination, SelectedFolderMode.Copy, now);
        var provenance = new DevelopmentTemplateMaterialization
        {
            SelectedFolderId = folder.Id,
            TemplateId = sourceTemplate.Id,
            TemplateAlias = sourceTemplate.Alias,
            TemplatePath = Encoding.UTF8.GetBytes(sourceTemplate.HostPath),
            TemplateCommit = templateCommit,
            CreatedAtUtc = now
        };

        await using var transaction = await _dbContext.Database.BeginTransactionAsync(cancellationToken);
        _dbContext.SelectedFolders.Add(folder);
        _dbContext.DevelopmentTemplateMaterializations.Add(provenance);
        try
        {
            _ = await _dbContext.SaveChangesAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            publish();
            // Once the repository is visible, a disconnected caller must not strand it without its registration.
            await transaction.CommitAsync(CancellationToken.None);
            return folder.Id;
        }
        catch (DbUpdateException exception) when (exception.InnerException is SqliteException { SqliteExtendedErrorCode: 2067 })
        {
            throw new SelectedFolderAliasConflictException($"A selected folder with alias '{repositoryAlias}' is already registered.", exception);
        }
        finally
        {
            _dbContext.Entry(provenance).State = EntityState.Detached;
            _dbContext.Entry(folder).State = EntityState.Detached;
        }
    }

    public async Task<DevelopmentTemplateMaterializationSnapshot?> FindMaterializationAsync(Guid selectedFolderId,
        CancellationToken cancellationToken = default)
    {
        var materialization = await _dbContext.DevelopmentTemplateMaterializations.AsNoTracking()
                                              .SingleOrDefaultAsync(entity => entity.SelectedFolderId == selectedFolderId, cancellationToken);
        return materialization is null
            ? null
            : new DevelopmentTemplateMaterializationSnapshot
            {
                SelectedFolderId = materialization.SelectedFolderId,
                TemplateId = materialization.TemplateId,
                TemplateAlias = materialization.TemplateAlias,
                TemplatePath = Encoding.UTF8.GetString(materialization.TemplatePath),
                TemplateCommit = materialization.TemplateCommit,
                CreatedAtUtc = materialization.CreatedAtUtc
            };
    }

    private static DevelopmentTemplateSnapshot Snapshot(DevelopmentTemplate template) =>
        new()
        {
            Id = template.Id,
            Alias = template.Alias,
            HostPath = Encoding.UTF8.GetString(template.HostPath),
            CreatedAtUtc = template.CreatedAtUtc,
            Version = template.Version
        };
}
