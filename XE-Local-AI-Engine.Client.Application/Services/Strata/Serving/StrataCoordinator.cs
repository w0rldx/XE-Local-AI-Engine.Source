namespace XE_Local_AI_Engine.Client.Services.Strata.Serving;

using XE_Local_AI_Engine.Client.Services.Strata.Store;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.Abstractions.Capabilities;
using XE_Local_AI_Engine.Providers.Abstractions.External;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.OpenAICompat;
using XE_Local_AI_Engine.Providers.Strata.Contracts;

internal sealed partial class StrataCoordinator : IManagedExternalEndpoint, IHostedService, IAsyncDisposable
{
    internal const string Unverified = "Verify the current Strata model on the Models page before using it.";
    internal const string Busy = "Strata is busy. Wait for the current operation or stop the model.";
    private const string Unconfirmed = "XE could not confirm Strata exited. Stop it again before switching models or runtimes.";
    private readonly Lock _sync = new();
    private readonly StrataModelFiles _files;
    private readonly IStrataRuntimeService _runtime;
    private readonly IStrataSessionFactory _sessions;
    private readonly StrataGpuAdmission _gpu;
    private readonly IFreeSpaceProbe _space;
    private readonly IHardwareProfiler _hardware;
    private readonly TimeProvider _time;
    private readonly ILogger<StrataCoordinator> _logger;
    private Generation? _current;
    private long _nextGeneration;
    private bool _disposed;
    private string? _lastFailure;

    public StrataCoordinator(StrataModelFiles files, IStrataRuntimeService runtime, IStrataSessionFactory sessions,
        StrataGpuAdmission gpu, IFreeSpaceProbe space, IHardwareProfiler hardware, TimeProvider time, ILogger<StrataCoordinator> logger)
    {
        _files = files;
        _runtime = runtime;
        _sessions = sessions;
        _gpu = gpu;
        _space = space;
        _hardware = hardware;
        _time = time;
        _logger = logger;
    }

    internal RuntimeServerStatus Status
    {
        get
        {
            lock (_sync)
            {
                return new RuntimeServerStatus
                {
                    Phase = _current?.Phase ?? "Stopped",
                    RoutingModelId = _current is { } current ? StrataModelFiles.RoutingId(current.Recipe) : null,
                    ModelDisplayName = _current?.Recipe.Name,
                    StartedAtUtc = _current?.Started,
                    Leases = _current is { Leased: true } ? 1 : 0,
                    LastFailure = _lastFailure
                };
            }
        }
    }

    internal bool Verifying(StrataRecipe recipe)
    {
        lock (_sync)
        {
            return _current is { Work: Job.Verify, Phase: "Starting" } server && server.Recipe == recipe;
        }
    }

    internal bool Preparing(StrataRecipe recipe)
    {
        lock (_sync)
        {
            return _current is { Work: Job.Prepare, Phase: not "StopUnverified" } server && server.Recipe == recipe;
        }
    }

    internal static RuntimeActionResult Result(RuntimeActionOutcome outcome, string? message = null) =>
        new()
        {
            Outcome = outcome,
            Message = message
        };

    private Generation Begin(StrataRecipe recipe, Job work, GgufModelRegistryEntry? source = null, string? consent = null)
    {
        var job = new Generation(this, recipe, ++_nextGeneration, work);
        _lastFailure = null;
        _current = job;
        job.Completion = Task.Run(() => RunAsync(job, source, consent), CancellationToken.None);
        return job;
    }

    private Task ReleaseIdleAsync(StrataRecipe? keep, CancellationToken ct)
    {
        lock (_sync)
        {
            if (_current is { Phase: "Draining" } draining)
            {
                return draining.Completion.WaitAsync(ct);
            }

            if (_current is { IsIdle: true } idle && idle.Recipe != keep)
            {
                idle.RequestStop();
                return idle.Completion.WaitAsync(ct);
            }

            return Task.CompletedTask;
        }
    }

    internal Task YieldIdleAsync(StrataRecipe recipe, CancellationToken ct)
    {
        lock (_sync)
        {
            return _current?.Recipe == recipe ? ReleaseIdleAsync(null, ct) : Task.CompletedTask;
        }
    }

    internal async Task<RuntimeActionResult> BeginVerificationAsync(StrataRecipe recipe, CancellationToken ct)
    {
        if (await _files.RegistrationAsync(recipe, ct) is not { State: RuntimeArtifactState.Downloaded })
        {
            return Result(RuntimeActionOutcome.NotFound, "Prepare the model first.");
        }

        await ReleaseIdleAsync(null, ct);
        lock (_sync)
        {
            if (_current is not null || _disposed)
            {
                return Result(RuntimeActionOutcome.Busy, Busy);
            }

            _ = Begin(recipe, Job.Verify);
            return Result(RuntimeActionOutcome.Started);
        }
    }

    internal async Task<RuntimeActionResult> BeginPreparationAsync(StrataRecipe recipe, GgufModelRegistryEntry source, string consent, CancellationToken ct)
    {
        await ReleaseIdleAsync(null, ct);
        lock (_sync)
        {
            if (_current is not null || _disposed)
            {
                return Result(RuntimeActionOutcome.Busy, Busy);
            }

            _ = Begin(recipe, Job.Prepare, source, consent);
            return Result(RuntimeActionOutcome.Started);
        }
    }

    public async ValueTask<IManagedExternalLease> AcquireAsync(string wireId, CancellationToken ct)
    {
        var recipe = StrataRecipe.All.FirstOrDefault(entry => entry.WireId == wireId)
                     ?? throw new ExternalProviderModelUnavailableException(Unverified);
        await ReleaseIdleAsync(recipe, ct);
        Generation job;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_current is null)
            {
                job = Begin(recipe, Job.Serve);
            }
            else if (_current is { IsIdle: true } existing && existing.Recipe == recipe)
            {
                job = existing;
                job.Leased = true;
            }
            else
            {
                throw new ExternalProviderModelUnavailableException(Busy);
            }
        }

        try
        {
            if (!await job.Ready.Task.WaitAsync(ct))
            {
                throw new ExternalProviderModelUnavailableException(job.Error ?? Unverified);
            }

            if (!await _files.VerifiedAsync(recipe, _runtime, ct))
            {
                job.RequestPreemption();
                throw new ExternalProviderModelUnavailableException(Unverified);
            }

            lock (_sync)
            {
                if (_current != job || job.Phase != "Ready")
                {
                    throw new ExternalProviderModelUnavailableException(Unverified);
                }
            }

            return new TurnLease(this, job.Id);
        }
        catch
        {
            Release(job.Id);
            throw;
        }
    }

    public ValueTask<Stream> ConnectAsync(long generation, CancellationToken ct)
    {
        lock (_sync)
        {
            if (_current is not { Leased: true, Phase: "Ready", Session: { } session } job || job.Id != generation)
            {
                throw new ExternalProviderModelUnavailableException("The selected Strata server stopped.");
            }

            return session.ConnectAsync(ct);
        }
    }

    private void Release(long id)
    {
        lock (_sync)
        {
            if (_current is { } job && job.Id == id)
            {
                job.Leased = false;
                job.IdleSince = _time.GetTimestamp();
                if (job.Demand || job.Phase == "Starting")
                {
                    job.RequestStop();
                }
            }
        }
    }

    internal async Task<RuntimeActionResult> StopAsync(bool force, CancellationToken ct, string? key = null, bool preparationOnly = false)
    {
        Task<bool> done;
        lock (_sync)
        {
            if (_current is not { } job || key is not null && job.Recipe.ArtifactKey != key || preparationOnly && job.Work != Job.Prepare)
            {
                return Result(RuntimeActionOutcome.Completed);
            }

            if (job.Phase == "StopUnverified")
            {
                job.Phase = "Draining";
                job.Completion = Task.Run(() => FinishAsync(job), CancellationToken.None);
            }
            else if (!force && job.Leased)
            {
                return Result(RuntimeActionOutcome.Busy, Busy);
            }
            else
            {
                job.RequestStop();
            }

            done = job.Completion;
        }

        return await done.WaitAsync(ct) ? Result(RuntimeActionOutcome.Completed) : Result(RuntimeActionOutcome.Failed, Unconfirmed);
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        _sessions.RecoverAfterReaping();
        foreach (var recipe in StrataRecipe.All)
        {
            try
            {
                await _files.RecoverAsync(recipe, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning("Strata recovery for {Model} needs attention ({ExceptionType}).", recipe.WireId, ex.GetType().Name);
            }
        }

        _runtime.StateChanged += OnRuntimeChanged;
        await _files.SyncToolsAsync(cancellationToken);
    }

    private void OnRuntimeChanged(object? sender, EventArgs args)
    {
        lock (_sync)
        {
            if (_current is { Runtime: { } lease, Phase: not "StopUnverified" } job && !_runtime.IsAuthorized(lease.ProfileId))
            {
                job.RequestStop();
                return;
            }
        }

        _ = _files.SyncToolsAsync(CancellationToken.None);
    }

    async Task IHostedService.StopAsync(CancellationToken cancellationToken)
    {
        _runtime.StateChanged -= OnRuntimeChanged;
        _ = await StopAsync(force: true, cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        lock (_sync)
        {
            _disposed = true;
            _runtime.StateChanged -= OnRuntimeChanged;
        }

        _ = await StopAsync(force: true, CancellationToken.None);
    }
}
