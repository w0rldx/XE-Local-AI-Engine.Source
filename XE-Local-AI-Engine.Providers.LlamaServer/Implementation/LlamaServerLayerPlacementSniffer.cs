namespace XE_Local_AI_Engine.Providers.LlamaServer.Implementation;

using System.Globalization;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;

/// <summary>Captures the first complete llama.cpp layer-placement banner from concurrent output streams.</summary>
/// <remarks>
///     llama.cpp prints the banner from the requested layer count even when no GPU backend loaded (a CUDA build missing
///     its companion DLLs falls back to the CPU and still says "offloaded 41/41 layers to GPU"). The model buffer lines
///     name the device that really holds the weights, so a load whose buffers are all host buffers reports 0 offloaded.
/// </remarks>
internal sealed class LlamaServerLayerPlacementSniffer
{
    private readonly Lock _gate = new();
    private int _offloaded;
    private int _total;
    private bool _sawModelBuffer;
    private bool _sawGpuModelBuffer;
    private bool _fitFailed;
    private int _sequences;
    private int _pool;
    private bool _unified;

    public bool MatchesPool(LlamaServerLaunchProjection? launch, int? effectiveWindow)
    {
        lock (_gate)
        {
            return !_fitFailed && _unified && _sawGpuModelBuffer
                   && launch is { Parallel: > LlamaServerChatSlots.Count and <= LlamaServerChatSlots.Maximum, SlotContextTokens: > 0 }
                   && _sequences == launch.Parallel && _pool == launch.ContextTokens && effectiveWindow == launch.SlotContextTokens
                   && _pool == LlamaServerChatSlots.PoolTokens(launch.SlotContextTokens.Value, _sequences);
        }
    }

    /// <summary>Whether llama.cpp reported that its <c>--fit</c> could not fit the params to free device memory (it keeps loading regardless).</summary>
    public bool FitFailed
    {
        get
        {
            lock (_gate)
            {
                return _fitFailed;
            }
        }
    }

    public void Add(string line)
    {
        // Only the context actually created by the child can confirm what survived fitting and flag negotiation.
        const string prefix = "llama_context:";
        var index = line.IndexOf(prefix, StringComparison.Ordinal);
        if (index >= 0 && line.IndexOf('=', index) is var separator && separator > index + prefix.Length)
        {
            var name = line.AsSpan(index + prefix.Length, separator - index - prefix.Length).Trim();
            var value = line.AsSpan(separator + 1).Trim();
            lock (_gate)
            {
                switch (name)
                {
                    case "n_seq_max" when int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var sequences):
                        _sequences = sequences;
                        break;
                    case "n_ctx" when int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var pool):
                        _pool = pool;
                        break;
                    case "kv_unified":
                        _unified = value is "true";
                        break;
                }
            }

            return;
        }

        // common_fit_params' failure and error lines (common/fit.cpp); both fall through to an unfitted load.
        if (line.Contains("failed to fit params to free device memory", StringComparison.Ordinal)
            || line.Contains("error while trying to fit params to free device memory", StringComparison.Ordinal))
        {
            lock (_gate)
            {
                _fitFailed = true;
            }

            return;
        }

        if (LlamaLayerOffloadBanner.TryParseModelBufferDevice(line, out var device))
        {
            var isGpu = !LlamaLayerOffloadBanner.IsHostBuffer(device);
            lock (_gate)
            {
                _sawModelBuffer = true;
                _sawGpuModelBuffer |= isGpu;
            }

            return;
        }

        if (!LlamaLayerOffloadBanner.TryParse(line, out var offloaded, out var total))
        {
            return;
        }

        lock (_gate)
        {
            if (_total > 0)
            {
                return;
            }

            _offloaded = offloaded;
            _total = total;
        }
    }

    public bool TryGetObservation(out int offloaded, out int total)
    {
        lock (_gate)
        {
            offloaded = _sawModelBuffer && !_sawGpuModelBuffer ? 0 : _offloaded;
            total = _total;
            return total > 0;
        }
    }
}
