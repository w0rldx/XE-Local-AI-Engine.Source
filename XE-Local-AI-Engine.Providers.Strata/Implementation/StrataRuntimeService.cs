namespace XE_Local_AI_Engine.Providers.Strata.Implementation;

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.Strata.Contracts;

internal sealed partial class StrataRuntimeService : IStrataRuntimeService, IAsyncDisposable
{
    private const string NoKey = "No XE runtime catalog key is provisioned in this build.";
    private const string Damaged = "The Strata files changed. Repair this version or select another verified version.";
    private const string Failed = "Strata could not complete the operation. Check network access, permissions, free space and the runtime files.";
    private const string Cleanup = "Strata has an interrupted operation. Retry installation or removal to reclaim pending files.";
    private readonly StrataStore _store;
    private readonly StrataHostProbe _probe;
    private readonly IFreeSpaceProbe _space;
    private readonly TimeProvider _clock;
    private readonly StrataAssets _assets;
    private readonly Lock _sync = new();
    private Task _job = Task.CompletedTask;
    private CancellationTokenSource? _cancel;
    private bool _disposed;
    private DateTimeOffset _observationExpires;
    private StrataDevice? _observedDevice;

    private RuntimeInstallProgress _progress = new()
    {
        Phase = "Idle",
        IsRunning = false,
        LogLines = []
    };

    internal StrataRuntimeService(StrataStore store, StrataHostProbe probe, IFreeSpaceProbe space, TimeProvider clock, StrataAssets assets)
    {
        _store = store;
        _probe = probe;
        _space = space;
        _clock = clock;
        _assets = assets;
    }

    public event EventHandler? StateChanged;

    public string RuntimeId => RuntimeIds.Strata;
    public bool IsBusy => Progress.IsRunning;

    internal Task Completion
    {
        get
        {
            lock (_sync)
            {
                return _job;
            }
        }
    }

    private RuntimeInstallProgress Progress
    {
        get
        {
            lock (_sync)
            {
                return _progress;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_sync)
        {
            _disposed = true;
        }

        await CancelAsync(CancellationToken.None).ConfigureAwait(false);
        await Completion.ConfigureAwait(false);
    }

    public bool IsAuthorized(string profileId)
    {
        var state = _store.Read();
        return state.Saved.ActiveId == profileId && state.Blocked(profileId) is null;
    }

    // Status polling may reuse a brief observation. Installation and execution always probe again.
    private async Task<StrataDevice?> ObserveAsync(CancellationToken ct)
    {
        lock (_sync)
        {
            if (_observationExpires > _clock.GetUtcNow())
            {
                return _observedDevice;
            }
        }

        var device = await _probe.CheckAsync(ct).ConfigureAwait(false);
        lock (_sync)
        {
            _observationExpires = _clock.GetUtcNow().AddSeconds(5);
            _observedDevice = device;
        }

        return device;
    }

    public async Task<string?> GetEnvironmentAsync(CancellationToken ct)
    {
        var state = _store.Read();
        if (state.Saved.Find(state.Saved.ActiveId) is not { } installed || state.Blocked(installed.Id) is not null
                                                                        || await ObserveAsync(ct).ConfigureAwait(false) is not { } device
                                                                        || !await VerifyAsync(state.Profiles[installed.Id], installed, force: false, ct).ConfigureAwait(false))
        {
            return null;
        }

        return StrataRuntimeLease.Describe(installed.Id, _store.PathFor(installed.Slot), device.Identity);
    }

    public async Task<StrataRuntimeLease> AcquireAsync(CancellationToken ct)
    {
        var device = await _probe.CheckAsync(ct).ConfigureAwait(false) ?? throw new InvalidOperationException(StrataHostProbe.Requirements);
        var lease = _store.AcquireLeaseOrNull(readOnly: true) ?? throw new InvalidOperationException(StrataStore.Busy);
        try
        {
            var state = _store.Read();
            var installed = state.Saved.Find(state.Saved.ActiveId) ?? throw new InvalidOperationException("Install Strata first.");
            if (state.Blocked(installed.Id) is { } blocked)
            {
                throw new InvalidOperationException(blocked);
            }

            var directory = _store.PathFor(installed.Slot);
            await _assets.VerifyAsync(state.Profiles[installed.Id], directory, force: false, ct).ConfigureAwait(false);
            if (!IsAuthorized(installed.Id))
            {
                throw new InvalidOperationException(StrataStore.Stale);
            }

            return new StrataRuntimeLease(lease, directory, installed.Id, device);
        }
        catch
        {
            await lease.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task<RuntimeActionResult> ImportAsync(string document, CancellationToken ct)
    {
        if (!_store.CanImport || !StrataHostProbe.IsLinuxX64)
        {
            return Result(RuntimeActionOutcome.Unsupported, _store.CanImport ? StrataHostProbe.Requirements : NoKey);
        }

        try
        {
            var catalog = _store.Decode(document).Catalog ?? throw new InvalidDataException(StrataStore.Stale);
            var writer = await _store.AcquireWriterOrNullAsync(ct).ConfigureAwait(false);
            await using ((writer ?? Stream.Null).ConfigureAwait(false))
            {
                if (writer is null)
                {
                    return Busy();
                }

                var current = _store.Read();
                if (current.Broken)
                {
                    return Refused(StrataStore.Recovery);
                }

                var saved = current.Saved;
                var now = _clock.GetUtcNow();
                var revoked = catalog.RevocationsAfterImport(current.Catalog, saved.AcceptedAtUtc, [.. saved.Revoked], now);
                if (revoked is null)
                {
                    return Result(RuntimeActionOutcome.Completed);
                }

                await _store.SaveAsync(saved with
                {
                    Document = Encoding.UTF8.GetBytes(document),
                    Revoked = revoked,
                    AcceptedAtUtc = now,
                    Generation = saved.Generation + 1
                }, ct).ConfigureAwait(false);
            }

            StateChanged?.Invoke(this, EventArgs.Empty);
            return Result(RuntimeActionOutcome.Completed);
        }
        catch (Exception ex) when (ex is InvalidDataException or CryptographicException)
        {
            return Refused("Check the signed Strata catalog, its sequence, validity and the node clock.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Result(RuntimeActionOutcome.Failed, Failed);
        }
    }

    public async Task<RuntimeVersionList> ListVersionsAsync(CancellationToken ct)
    {
        var device = await ObserveAsync(ct).ConfigureAwait(false);
        var state = _store.Read();
        var saved = state.Saved;
        var choices = new List<RuntimeVersionChoice>();
        foreach (var profile in state.Profiles.Values)
        {
            var installed = saved.Find(profile.Id);
            var verified = installed is not null && await VerifyAsync(profile, installed, force: false, ct).ConfigureAwait(false);
            var reason = state.Blocked(profile.Id) ?? (device is null ? StrataHostProbe.Requirements : null);
            if (!verified)
            {
                reason ??= state.DownloadBlocked(profile.Id, _clock.GetUtcNow());
            }

            choices.Add(new RuntimeVersionChoice
            {
                Id = profile.Id,
                Version = profile.Version,
                Source = profile.Id == StrataProfile.BuiltIn.Id ? "XE" : "XE signed",
                Installed = installed is not null,
                InstallationVerified = verified,
                BlockedReason = reason,
                DownloadBytes = verified ? 0 : profile.DownloadBytes,
                InstalledBytes = installed is null ? null : profile.ExpandedBytes,
                RequiredFreeBytes = verified ? 0 : profile.RequiredFreeBytes,
                Components = profile.Components
            });
        }

        foreach (var unknown in saved.Installed.Select(static item => item.Id).Where(id => !state.Profiles.ContainsKey(id)))
        {
            choices.Add(new RuntimeVersionChoice
            {
                Id = unknown,
                Version = "Unknown",
                Source = "XE",
                Installed = true,
                BlockedReason = state.Blocked(unknown),
                Components = []
            });
        }

        var recommended = state.Recommended;
        return new RuntimeVersionList
        {
            Generation = saved.Generation,
            ActiveId = saved.ActiveId,
            PreviousId = saved.PreviousId,
            RecommendedId = choices.FirstOrDefault(row => row.Id == recommended && row.BlockedReason is null)?.Id,
            LatestStable = state.Catalog?.LatestStable ?? "0.2.36",
            ObservedAtUtc = state.Catalog?.IssuedAtUtc ?? new DateTimeOffset(2026, 12, 21, 0, 0, 0, TimeSpan.Zero),
            CanImport = _store.CanImport && !state.Broken && StrataHostProbe.IsLinuxX64,
            Notice = Notice(state),
            RetainedBytes = choices.Where(row => row.Id != saved.ActiveId).Sum(static row => row.InstalledBytes ?? 0),
            Choices = choices
        };
    }

    private string? Notice(StrataStore.State state)
    {
        if (state.Broken)
        {
            return StrataStore.Recovery;
        }

        if (state.Saved.Retiring.Count > 0 && !IsBusy)
        {
            return Cleanup;
        }

        return _store.CanImport ? null : NoKey;
    }

    public async Task<RuntimeSetupStatus> GetStatusAsync(RuntimeServerStatus? server, CancellationToken ct)
    {
        var device = await ObserveAsync(ct).ConfigureAwait(false);
        var state = _store.Read();
        var saved = state.Saved;
        var progress = Progress;
        var installed = saved.Find(saved.ActiveId);
        var profile = installed is null ? null : state.Profiles.GetValueOrDefault(installed.Id);
        var target = state.Profiles[state.Recommended ?? StrataProfile.BuiltIn.Id];
        var reason = state.Blocked(installed?.Id ?? target.Id);
        if (installed is not null && profile is not null && !await VerifyAsync(profile, installed, force: false, ct).ConfigureAwait(false))
        {
            reason ??= Damaged;
        }

        var status = installed is null ? RuntimeSetupState.NotInstalled : RuntimeSetupState.Ready;
        if (device is null)
        {
            reason ??= StrataHostProbe.Requirements;
            status = RuntimeSetupState.Unsupported;
        }
        else if (progress.IsRunning)
        {
            status = progress.Phase == "Removing" ? RuntimeSetupState.Removing : RuntimeSetupState.Installing;
        }
        else if (reason is not null && (installed is not null || state.Broken))
        {
            status = RuntimeSetupState.RepairRequired;
        }
        else if (progress.SanitizedError is not null && installed is null)
        {
            reason = progress.SanitizedError;
            status = RuntimeSetupState.Failed;
        }
        else if (installed is not null && installed.Id != target.Id && target.Id == state.Catalog?.RecommendedId
                 && state.DownloadBlocked(target.Id, _clock.GetUtcNow()) is null)
        {
            status = RuntimeSetupState.UpdateAvailable;
        }

        var room = device is not null && HasRoom(target);
        return new RuntimeSetupStatus
        {
            State = status,
            Reason = reason,
            Supported = device is not null,
            CanInstall = room && state.Recommended is not null && !progress.IsRunning && state.Blocked(target.Id) is null && state.DownloadBlocked(target.Id, _clock.GetUtcNow()) is null,
            DiskFootprint = string.Create(CultureInfo.InvariantCulture, $"{target.ExpandedBytes / 1073741824d:F2} GiB"),
            Gpu = device?.Gpu,
            Prerequisites =
            [
                new RuntimePrerequisite
                {
                    Key = "platform",
                    Satisfied = device is not null,
                    Detail = StrataHostProbe.Requirements
                },
                new RuntimePrerequisite
                {
                    Key = "free-disk",
                    Satisfied = room,
                    Detail = string.Create(CultureInfo.InvariantCulture, $"Allow {Math.Ceiling(target.RequiredFreeBytes * 100d / 1073741824d) / 100:F2} GiB during installation.")
                }
            ],
            Install = progress,
            InstalledVersion = profile?.Version,
            InstalledComponents = profile?.Components ?? [],
            Variant = target.Platform,
            Mismatches = reason is null || installed is null ? [] : [reason],
            ProbeIndeterminate = false,
            Server = server
        };
    }

    private bool HasRoom(StrataProfile profile)
    {
        try
        {
            return _space.GetAvailableFreeBytes(_store.Root) >= profile.RequiredFreeBytes;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private async Task<bool> VerifyAsync(StrataProfile profile, StrataStore.Installed installed, bool force, CancellationToken ct)
    {
        try
        {
            await _assets.VerifyAsync(profile, _store.PathFor(installed.Slot), force, ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static RuntimeActionResult Result(RuntimeActionOutcome outcome, string? message = null) =>
        new()
        {
            Outcome = outcome,
            Message = message
        };

    private static RuntimeActionResult Busy() =>
        Result(RuntimeActionOutcome.Busy, StrataStore.Busy);

    private static RuntimeActionResult Refused(string reason) =>
        Result(RuntimeActionOutcome.Refused, reason);
}
