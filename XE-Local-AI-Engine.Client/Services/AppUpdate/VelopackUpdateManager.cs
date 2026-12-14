namespace XE_Local_AI_Engine.Client.Services.AppUpdate;

using System.Net;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Text.Json;
using Velopack;
using Velopack.Exceptions;

/// <summary>
///     The real Velopack-backed <see cref="IVelopackUpdateManager" />, wrapping an <see cref="UpdateManager" /> over a
///     <see cref="PaginatingGithubSource" /> for the baked public repo and one resolved feed, with a null access token.
/// </summary>
/// <remarks>
///     All Velopack types stay inside this class. Check failures are reduced to sanitized categories so transport
///     outages can be distinguished from malformed feeds, integrity failures and unexpected faults without retaining
///     their potentially sensitive exception messages.
/// </remarks>
public sealed class VelopackUpdateManager : IVelopackUpdateManager
{
    private readonly Action<UpdateManager, VelopackAsset, string[]> _scheduleApplyAfterExit;
    private readonly UpdateManager _updateManager;

    private readonly PaginatingGithubSource? _source;

    internal VelopackUpdateManager(UpdateManager updateManager, PaginatingGithubSource? source = null) : this(updateManager,
        static (manager, release, restartArgs) =>
            manager.WaitExitThenApplyUpdates(release, silent: false, restart: true, restartArgs),
        source)
    {
    }

    internal VelopackUpdateManager(UpdateManager updateManager,
        Action<UpdateManager, VelopackAsset, string[]> scheduleApplyAfterExit,
        PaginatingGithubSource? source = null)
    {
        ArgumentNullException.ThrowIfNull(updateManager);
        _updateManager = updateManager;
        ArgumentNullException.ThrowIfNull(scheduleApplyAfterExit);
        _scheduleApplyAfterExit = scheduleApplyAfterExit;
        _source = source;
    }

    public bool IsInstalled => _updateManager.IsInstalled;

    public string CurrentVersion => _updateManager.CurrentVersion?.ToString() ?? "0.0.0";

    public async Task<VelopackCheckResult> CheckForUpdateAsync(CancellationToken ct)
    {
        // A raw-exe / dev run is not a Velopack install — there is nothing to check against. Report up-to-date so the
        // status endpoint degrades gracefully instead of throwing inside Velopack.
        if (!_updateManager.IsInstalled)
        {
            return new VelopackCheckResult
            {
                Outcome = VelopackCheckOutcome.UpToDate,
                AvailableVersion = null
            };
        }

        try
        {
            // The pinned Velopack feed check is parameterless.
            var updateInfo = await _updateManager.CheckForUpdatesAsync();

            // Read AFTER the check: the source only captures the feed while serving it, and no extra request is made.
            var recommended = _source is null ? null : AppUpdateVersions.NewestStable(_source.LastFeedAssets);
            var releaseNotes = AppUpdateVersions.ReleaseNotes(_source?.LastFeedAssets ?? []);
            if (updateInfo is null)
            {
                return new VelopackCheckResult
                {
                    Outcome = VelopackCheckOutcome.UpToDate,
                    AvailableVersion = null,
                    RecommendedVersion = recommended,
                    ReleaseNotes = releaseNotes
                };
            }

            var version = updateInfo.TargetFullRelease.Version.ToString();
            return new VelopackCheckResult
            {
                Outcome = VelopackCheckOutcome.UpdateAvailable,
                AvailableVersion = version,
                RecommendedVersion = recommended,
                ReleaseNotes = releaseNotes
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            var (outcome, reason) = ClassifyFailure(exception);
            return new VelopackCheckResult
            {
                Outcome = outcome,
                AvailableVersion = null,
                FailureReason = reason
            };
        }
    }

    public async Task<string?> PrepareUpdateAndRestartAsync(IReadOnlyList<string> restartArgs, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(restartArgs);

        if (!_updateManager.IsInstalled)
        {
            return null;
        }

        var updateInfo = await _updateManager.CheckForUpdatesAsync();
        if (updateInfo is null)
        {
            return null;
        }

        await _updateManager.DownloadUpdatesAsync(updateInfo, progress: null, ct);

        // The endpoint must finish its response before the host exits. Schedule the exact downloaded asset.
        var release = updateInfo.TargetFullRelease;
        var version = release.Version.ToString();
        _scheduleApplyAfterExit(_updateManager, release, [.. restartArgs]);
        return version;
    }

    internal static ClassifiedFailure ClassifyFailure(Exception exception)
    {
        return exception switch
        {
            OperationCanceledException or TimeoutException => new ClassifiedFailure(VelopackCheckOutcome.Offline, AppUpdateFailureReason.Timeout),
            ChecksumFailedException => new ClassifiedFailure(VelopackCheckOutcome.Failed, AppUpdateFailureReason.Integrity),
            AuthenticationException => new ClassifiedFailure(VelopackCheckOutcome.Failed, AppUpdateFailureReason.Tls),
            JsonException or FormatException or InvalidDataException =>
                new ClassifiedFailure(VelopackCheckOutcome.Failed, AppUpdateFailureReason.MalformedFeed),
            HttpRequestException httpException => ClassifyHttpFailure(httpException),
            _ => new ClassifiedFailure(VelopackCheckOutcome.Failed, AppUpdateFailureReason.Unexpected)
        };
    }

    private static ClassifiedFailure ClassifyHttpFailure(HttpRequestException exception)
    {
        if (exception.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.GatewayTimeout)
        {
            return new ClassifiedFailure(VelopackCheckOutcome.Offline, AppUpdateFailureReason.Timeout);
        }

        return exception.HttpRequestError switch
        {
            HttpRequestError.NameResolutionError or
                HttpRequestError.ConnectionError or
                HttpRequestError.ProxyTunnelError or
                HttpRequestError.ResponseEnded => new ClassifiedFailure(VelopackCheckOutcome.Offline, AppUpdateFailureReason.Transport),
            HttpRequestError.SecureConnectionError => new ClassifiedFailure(VelopackCheckOutcome.Failed, AppUpdateFailureReason.Tls),
            HttpRequestError.InvalidResponse => new ClassifiedFailure(VelopackCheckOutcome.Failed, AppUpdateFailureReason.MalformedFeed),
            _ => new ClassifiedFailure(VelopackCheckOutcome.Failed, AppUpdateFailureReason.Http)
        };
    }

    /// <summary>An update-check failure mapped to the reported outcome and the stable failure reason.</summary>
    [StructLayout(LayoutKind.Auto)]
    internal readonly record struct ClassifiedFailure(VelopackCheckOutcome Outcome, AppUpdateFailureReason Reason);
}
