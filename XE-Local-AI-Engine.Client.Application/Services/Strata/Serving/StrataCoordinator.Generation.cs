namespace XE_Local_AI_Engine.Client.Services.Strata.Serving;

using XE_Local_AI_Engine.Client.Services.Capacity;
using XE_Local_AI_Engine.Client.Services.Strata.Store;
using XE_Local_AI_Engine.Providers.Abstractions.External;
using XE_Local_AI_Engine.Providers.Strata.Contracts;

internal sealed partial class StrataCoordinator
{
    private enum Job { Prepare, Verify, Serve }

    // Only the owning worker releases these resources, after a verified exit.
    private sealed class Generation : IGpuIdleHolder, IAsyncDisposable
    {
        private readonly StrataCoordinator _owner;

        internal Generation(StrataCoordinator owner, StrataRecipe recipe, long id, Job job)
        {
            _owner = owner;
            Recipe = recipe;
            Id = id;
            Work = job;
            Started = owner._time.GetUtcNow();
            Leased = job == Job.Serve;
            Phase = job == Job.Prepare ? "Preparing" : "Starting";
        }

        internal StrataRecipe Recipe { get; }
        internal long Id { get; }
        internal Job Work { get; }
        internal DateTimeOffset Started { get; }
        internal CancellationTokenSource Stop { get; } = new();
        internal TaskCompletionSource<bool> Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task<bool> Completion { get; set; } = Task.FromResult(false);
        internal string Phase { get; set; }
        internal string? Error { get; set; }
        internal bool Leased { get; set; }
        internal bool Demand { get; set; }
        internal long IdleSince { get; set; }
        internal StrataRuntimeLease? Runtime { get; set; }
        internal StrataInputs? Inputs { get; set; }
        internal IAsyncDisposable? Gpu { get; set; }
        internal IStrataSession? Session { get; set; }
        internal StrataRegistration? Pending { get; set; }

        public bool IsIdle
        {
            get
            {
                lock (_owner._sync)
                {
                    return _owner._current == this && Phase == "Ready" && !Leased;
                }
            }
        }

        public void RequestPreemption()
        {
            lock (_owner._sync)
            {
                if (_owner._current == this)
                {
                    Demand = true;
                    if (IsIdle)
                    {
                        RequestStop();
                    }
                }
            }
        }

        internal void RequestStop()
        {
            if (Phase is not ("Draining" or "StopUnverified"))
            {
                Phase = "Draining";
                _ = Stop.CancelAsync();
            }
        }

        public async Task<bool> WaitForReleaseAsync(TimeSpan bound, CancellationToken ct)
        {
            Task<bool> done;
            lock (_owner._sync)
            {
                if (_owner._current != this)
                {
                    return true;
                }

                RequestPreemption();
                if (Phase != "Draining")
                {
                    return false;
                }

                done = Completion;
            }

            try
            {
                return await done.WaitAsync(bound, _owner._time, ct);
            }
            catch (TimeoutException)
            {
                return false;
            }
        }

        public async ValueTask DisposeAsync()
        {
            // Reverse-order disposal also releases the GPU if a file close fails.
            await using var gpu = Gpu;
            await using var runtime = Runtime;
            await using var inputs = Inputs;
            await using var session = Session;
            Stop.Dispose();
        }
    }

    private sealed class TurnLease : IManagedExternalLease
    {
        private StrataCoordinator? _owner;
        public long Generation { get; }

        internal TurnLease(StrataCoordinator owner, long generation)
        {
            _owner = owner;
            Generation = generation;
        }

        public ValueTask DisposeAsync()
        {
            Interlocked.Exchange(ref _owner, null)?.Release(Generation);
            return ValueTask.CompletedTask;
        }
    }
}
