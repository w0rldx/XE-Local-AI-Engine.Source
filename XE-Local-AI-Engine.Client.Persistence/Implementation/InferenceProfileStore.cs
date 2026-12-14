namespace XE_Local_AI_Engine.Client.Persistence.Implementation;

using Microsoft.EntityFrameworkCore;
using XE_Local_AI_Engine.Client.Persistence.Entities;
using XE_Local_AI_Engine.Client.Persistence.Stores;

/// <summary>
///     Persistence boundary for llama-server inference profiles, one live config per
///     <c>(machine_key, model_name, role, backend)</c> key.
/// </summary>
/// <remarks>
///     An explore upsert overwrites the single config (latest explore wins), and freeze/stale transitions move its
///     status. The freeze transition runs inside a single transaction, gated on the row being
///     <see cref="InferenceProfileStatus.Explored" />, mirroring the transactional promotion of
///     <see cref="ModelFitSnapshotStore" />. All columns are plaintext, so no encryption interceptor is involved.
/// </remarks>
public sealed class InferenceProfileStore : IInferenceProfileStore
{
    private readonly NodeChatDbContext _dbContext;
    private readonly TimeProvider _timeProvider;

    public InferenceProfileStore(NodeChatDbContext dbContext, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        ArgumentNullException.ThrowIfNull(timeProvider);
        _dbContext = dbContext;
        _timeProvider = timeProvider;
    }

    public async Task<InferenceProfileRecord> CreateOrUpdateExploredAsync(InferenceProfileInput input, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);

        await using var transaction = await _dbContext.Database.BeginTransactionAsync(cancellationToken);
        var now = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();

        var existing = await _dbContext.InferenceProfiles
                                       .FirstOrDefaultAsync(profile =>
                                               profile.MachineKey == input.MachineKey &&
                                               profile.ModelName == input.ModelName &&
                                               profile.Role == input.Role &&
                                               profile.Backend == input.Backend,
                                           cancellationToken);

        if (existing is null)
        {
            existing = new InferenceProfile
            {
                Id = Guid.NewGuid(),
                CreatedAtUtc = now
            };
            _ = _dbContext.InferenceProfiles.Add(existing);
        }

        // Re-explore: overwrite the single config and reset to Explored, clearing any prior freeze justification so a
        // stale/frozen profile drops back to a fresh draft that the next benchmark must re-justify.
        existing.Status = InferenceProfileStatus.Explored;
        existing.BenchmarkSnapshotId = null;
        existing.GlobalFreeVramAtFreezeBytes = null;
        existing.ProcessBudgetVramAtFreezeBytes = null;
        ApplyExploredFields(existing, input, now);

        var result = await SaveAsync(existing, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    public async Task<InferenceProfileFreezeResult> MarkFrozenAsync(InferenceProfileRecord expected,
        Guid benchmarkSnapshotId,
        long? globalFreeVramAtFreezeBytes,
        long? processBudgetVramAtFreezeBytes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expected);
        await using var transaction = await _dbContext.Database.BeginTransactionAsync(cancellationToken);
        var entity = await _dbContext.InferenceProfiles.AsNoTracking()
                                     .FirstOrDefaultAsync(profile => profile.Id == expected.Id, cancellationToken);

        if (entity is null)
        {
            return new InferenceProfileFreezeResult.NotFound();
        }

        if (entity.Status != InferenceProfileStatus.Explored)
        {
            return new InferenceProfileFreezeResult.NotExplored();
        }

        // A re-explore can change every launch argument while retaining both the ID and Explored status.
        if (ToRecord(entity) != expected)
        {
            return new InferenceProfileFreezeResult.DraftChanged();
        }

        _dbContext.InferenceProfiles.Attach(entity);
        entity.Status = InferenceProfileStatus.Frozen;
        entity.BenchmarkSnapshotId = benchmarkSnapshotId;
        entity.GlobalFreeVramAtFreezeBytes = globalFreeVramAtFreezeBytes;
        entity.ProcessBudgetVramAtFreezeBytes = processBudgetVramAtFreezeBytes;
        entity.UpdatedAtUtc = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();

        var frozen = await SaveAsync(entity, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new InferenceProfileFreezeResult.Frozen
        {
            Profile = frozen
        };
    }

    public async Task<InferenceProfileRecord?> MarkStaleAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var entity = await _dbContext.InferenceProfiles
                                     .FirstOrDefaultAsync(profile => profile.Id == id, cancellationToken);

        if (entity is null)
        {
            return null;
        }

        entity.Status = InferenceProfileStatus.Stale;
        entity.UpdatedAtUtc = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();

        return await SaveAsync(entity, cancellationToken);
    }

    public async Task<InferenceProfileRecord?> GetByKeyAsync(string machineKey,
        string modelName,
        int role,
        string backend,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(machineKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(modelName);
        ArgumentException.ThrowIfNullOrWhiteSpace(backend);

        var entity = await _dbContext.InferenceProfiles
                                     .AsNoTracking()
                                     .FirstOrDefaultAsync(profile =>
                                             profile.MachineKey == machineKey &&
                                             profile.ModelName == modelName &&
                                             profile.Role == role &&
                                             profile.Backend == backend,
                                         cancellationToken);

        return entity is null ? null : ToRecord(entity);
    }

    public async Task<IReadOnlyList<InferenceProfileRecord>> ListAsync(CancellationToken cancellationToken = default)
    {
        var entities = await _dbContext.InferenceProfiles
                                       .AsNoTracking()
                                       .OrderBy(profile => profile.ModelName)
                                       .ThenBy(profile => profile.Role)
                                       .ToListAsync(cancellationToken);

        return entities.Select(ToRecord).ToArray();
    }

    private async Task<InferenceProfileRecord> SaveAsync(InferenceProfile entity, CancellationToken cancellationToken)
    {
        try
        {
            _ = await _dbContext.SaveChangesAsync(cancellationToken);
            return ToRecord(entity);
        }
        finally
        {
            // A later operation in this scope must see transitions committed by other contexts.
            _dbContext.Entry(entity).State = EntityState.Detached;
        }
    }

    private static void ApplyExploredFields(InferenceProfile entity, InferenceProfileInput input, long now)
    {
        entity.MachineKey = input.MachineKey;
        entity.ModelName = input.ModelName;
        entity.Role = input.Role;
        entity.Backend = input.Backend;
        entity.LlamacppBuild = input.LlamacppBuild;
        entity.Quant = input.Quant;
        entity.CtxSize = input.CtxSize;
        entity.NGpuLayers = input.NGpuLayers;
        entity.TensorSplit = input.TensorSplit;
        entity.OverrideTensor = input.OverrideTensor;
        entity.KvTypeK = input.KvTypeK;
        entity.KvTypeV = input.KvTypeV;
        entity.FlashAttn = input.FlashAttn;
        entity.NParams = input.NParams;
        entity.IsMoe = input.IsMoe;
        entity.ExpertCount = input.ExpertCount;
        entity.LaunchPolicyFingerprintVersion = input.LaunchPolicyFingerprintVersion;
        entity.LaunchPolicyFingerprint = input.LaunchPolicyFingerprint;
        entity.UpdatedAtUtc = now;
    }

    private static InferenceProfileRecord ToRecord(InferenceProfile entity)
    {
        return new InferenceProfileRecord
        {
            Id = entity.Id,
            MachineKey = entity.MachineKey,
            ModelName = entity.ModelName,
            Role = entity.Role,
            Backend = entity.Backend,
            LlamacppBuild = entity.LlamacppBuild,
            Quant = entity.Quant,
            CtxSize = entity.CtxSize,
            NGpuLayers = entity.NGpuLayers,
            TensorSplit = entity.TensorSplit,
            OverrideTensor = entity.OverrideTensor,
            KvTypeK = entity.KvTypeK,
            KvTypeV = entity.KvTypeV,
            FlashAttn = entity.FlashAttn,
            NParams = entity.NParams,
            IsMoe = entity.IsMoe,
            ExpertCount = entity.ExpertCount,
            Status = entity.Status,
            BenchmarkSnapshotId = entity.BenchmarkSnapshotId,
            CreatedAtUtc = entity.CreatedAtUtc,
            UpdatedAtUtc = entity.UpdatedAtUtc,
            LaunchPolicyFingerprintVersion = entity.LaunchPolicyFingerprintVersion,
            LaunchPolicyFingerprint = entity.LaunchPolicyFingerprint,
            GlobalFreeVramAtFreezeBytes = entity.GlobalFreeVramAtFreezeBytes,
            ProcessBudgetVramAtFreezeBytes = entity.ProcessBudgetVramAtFreezeBytes
        };
    }
}
