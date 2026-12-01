namespace XE_Local_AI_Engine.Client.Services.Models.Implementation;

using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.LlamaServer;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;

/// <summary>Gracefully evicts a model from its runtime's memory: every llama-server role that holds a GGUF, or another runtime's serving facet.</summary>
/// <remarks>
///     An in-flight generation completes before the model is evicted, so unload never interrupts a running turn.
/// </remarks>
public sealed class ModelUnloadCoordinator
{
    private readonly InferenceRuntimeRegistry _runtimes;
    private readonly ILlamaServerProcessSupervisor _supervisor;

    public ModelUnloadCoordinator(ILlamaServerProcessSupervisor supervisor, InferenceRuntimeRegistry runtimes)
    {
        ArgumentNullException.ThrowIfNull(supervisor);
        ArgumentNullException.ThrowIfNull(runtimes);
        _supervisor = supervisor;
        _runtimes = runtimes;
    }

    /// <summary>
    ///     Unloads <paramref name="modelName" />: another runtime's routing id through that runtime; a llama.cpp routing id or bare artifact
    ///     key by gracefully ejecting every role-specific llama-server process.
    /// </summary>
    /// <remarks>
    ///     The roles come from <see cref="Enum.GetValues{TEnum}" />, so a future <see cref="ModelRole" /> is ejected too. Every role is an
    ///     operator eject, even one not running, so Background work cannot reload any of them; a role not running reports <c>NotRunning</c>,
    ///     which is success. Only a process still busy after the drain window (left running, as force is not set) makes the unload unsuccessful.
    /// </remarks>
    /// <exception cref="StaleModelReferenceException"><paramref name="modelName" /> is runtime-reserved but names no registered runtime's model.</exception>
    /// <returns>
    ///     <see langword="false" /> only when a llama-server process was still busy when the bounded drain window elapsed and was left running.
    /// </returns>
    public async Task<bool> UnloadAsync(string modelName, CancellationToken cancellationToken = default)
    {
        if (_runtimes.TryFindForModel(modelName, out var runtime, out var artifactKey))
        {
            if (runtime.RuntimeId != RuntimeIds.LlamaCpp)
            {
                // shortcut: the serving facet reports no busy outcome, so a model a turn still holds answers true; upgrade when IRuntimeServing.UnloadAsync returns one.
                await runtime.Get<IRuntimeServing>().UnloadAsync(artifactKey, cancellationToken);
                return true;
            }
        }
        else if (StaleModelReference.IsRuntimeReserved(modelName))
        {
            throw new StaleModelReferenceException("this request", modelName);
        }

        var unloaded = true;
        foreach (var role in Enum.GetValues<ModelRole>())
        {
            var outcome = await _supervisor.EjectAsync(artifactKey ?? modelName, role, force: false, cancellationToken, operatorRequested: true);
            unloaded &= outcome is not LlamaServerEjectOutcome.TimedOutStillBusy;
        }

        return unloaded;
    }
}
