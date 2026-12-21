namespace XE_Local_AI_Engine.Providers.LlamaServer.Implementation;

using System.Runtime.InteropServices;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;
using XE_Local_AI_Engine.Providers.LlamaServer.Options;

/// <summary>
///     Selects a configured override first, then a source build or operator pin from the shared installation, then
///     the host vendor rule. The binary manager validates the selected build at launch.
/// </summary>
public sealed class GpuVariantSelector : IGpuVariantSelector
{
    private readonly Architecture _arch;
    private readonly IInstalledRuntimeStore? _installedRuntimeStore;
    private readonly ICudaManagedBuildSignal _managedCudaSignal;
    private readonly OSPlatform _os;
    private readonly LlamaServerRuntimeOverrideOptions _overrideOptions;
    private readonly Lock _refresh = new();
    private long _observedGeneration = -1;
    private readonly IGpuVendorProbe _vendorProbe;

    /// <summary>Creates a selector over the supplied vendor probe + override options + managed-CUDA signal, defaulting OS detection to the live host.</summary>
    public GpuVariantSelector(IGpuVendorProbe vendorProbe,
        LlamaServerRuntimeOverrideOptions overrideOptions,
        ICudaManagedBuildSignal managedCudaSignal,
        IInstalledRuntimeStore installedRuntimeStore)
        : this(vendorProbe, CurrentOsPlatform(), RuntimeInformation.ProcessArchitecture, overrideOptions, managedCudaSignal, installedRuntimeStore)
    {
    }

    /// <summary>
    ///     Test seam: pins the OS and architecture so the NVIDIA→CUDA/Vulkan split runs on any host. The override options
    ///     default to inactive and the signal to cleared, keeping the vendor-rule path.
    /// </summary>
    internal GpuVariantSelector(IGpuVendorProbe vendorProbe,
        OSPlatform os,
        Architecture arch,
        LlamaServerRuntimeOverrideOptions? overrideOptions = null,
        ICudaManagedBuildSignal? managedCudaSignal = null,
        IInstalledRuntimeStore? installedRuntimeStore = null)
    {
        ArgumentNullException.ThrowIfNull(vendorProbe);
        _vendorProbe = vendorProbe;
        _os = os;
        _arch = arch;
        _overrideOptions = overrideOptions ?? new LlamaServerRuntimeOverrideOptions();
        _managedCudaSignal = managedCudaSignal ?? new CudaManagedBuildSignal();
        _installedRuntimeStore = installedRuntimeStore;
    }

    /// <inheritdoc />
    public async Task<GpuVariant> SelectVariantAsync(CancellationToken ct)
    {
        // Override short-circuit: an operator-supplied binary is served as the configured variant and the vendor probe is skipped entirely, the live host possibly
        // reporting a different or absent GPU. The path is NOT validated here — the binary manager is the single path-validator — and no await reaches the probe.
        if (_overrideOptions.IsActive)
        {
            return _overrideOptions.Variant;
        }

        if (_installedRuntimeStore is not null)
        {
            await RefreshAsync(_installedRuntimeStore, ct).ConfigureAwait(false);
        }

        if (_managedCudaSignal.ActiveVariant is { } activeVariant)
        {
            return activeVariant;
        }

        var vendor = await _vendorProbe.DetectVendorAsync(ct).ConfigureAwait(false);

        return SelectForVendor(vendor, _os, _arch);
    }

    // A cached signal alone misses another node's switch or pin clear. A local write during the read wins.
    private async Task RefreshAsync(IInstalledRuntimeStore store, CancellationToken ct)
    {
        var before = _managedCudaSignal.Version;
        InstalledRuntimeState? state;
        try
        {
            state = await store.ReadInventoryAsync(ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Status remains readable. Launch and mutation perform the strict inventory check.
            return;
        }

        if (state is null)
        {
            return;
        }

        lock (_refresh)
        {
            if (_managedCudaSignal.Version != before || state.Generation <= _observedGeneration)
            {
                return;
            }

            var recorded = state.Removed ? null : CudaBuildStartupService.RecordedPinnedVariant(state);
            if (recorded is { } variant && _managedCudaSignal.ActiveVariant != variant)
            {
                _managedCudaSignal.SetActive(variant);
            }
            else if (recorded is null && (_observedGeneration >= 0 || state.Removed) && _managedCudaSignal.ActiveVariant is not null)
            {
                _managedCudaSignal.Clear();
            }
            else if (_observedGeneration >= 0)
            {
                _managedCudaSignal.NotifyBinaryChanged();
            }

            _observedGeneration = state.Generation;
        }
    }

    /// <summary>Pure selection rule, exposed for direct assertion in tests.</summary>
    internal static GpuVariant SelectForVendor(DetectedGpuVendor vendor, OSPlatform os, Architecture arch)
    {
        return vendor switch
        {
            // No automatic Vulkan fallback when CUDA enumerates no device: the device audit reports that instead.
            DetectedGpuVendor.Nvidia => LlamaCppReleasePins.HasPin(os, arch, GpuVariant.Cuda) ? GpuVariant.Cuda : GpuVariant.Vulkan,
            DetectedGpuVendor.Amd or DetectedGpuVendor.Intel => GpuVariant.Vulkan,
            _ => GpuVariant.Cpu
        };
    }

    private static OSPlatform CurrentOsPlatform()
    {
        if (OperatingSystem.IsWindows())
        {
            return OSPlatform.Windows;
        }

        return OperatingSystem.IsMacOS() ? OSPlatform.OSX : OSPlatform.Linux;
    }
}
