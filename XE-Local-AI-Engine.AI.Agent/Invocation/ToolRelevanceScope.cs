namespace XE_Local_AI_Engine.AI.Agent.Invocation;

using System.Collections.Concurrent;

/// <summary>
///     Per-turn state for the tool-relevance offer, flowed as an <see cref="AsyncLocal{T}" /> in the same shape as
///     <c>ToolResultBudgetScope</c> and <c>ProviderCallBudget</c>.
/// </summary>
/// <remarks>
///     The invocation runner seeds exactly one scope per turn, and the send-time hop several awaited frames below reads
///     it without a parameter on the MAF/<c>IChatClient</c> surface. <b>The slot holds a mutable holder, not a
///     value</b>, because an <see cref="AsyncLocal{T}" /> assignment made in a callee never propagates back out.
///     See docs/wiki/04-agent-mode.md ("The per-turn relevance scope").
/// </remarks>
public static class ToolRelevanceScope
{
    // The single ambient slot. AsyncLocal flows the holder into every continuation the turn awaits, including the
    // function-invocation pipeline's inner provider rounds and any nested sub-agent send.
    private static readonly AsyncLocal<ToolRelevanceState?> AmbientState = new();

    /// <summary>The turn's relevance state, or <see langword="null" /> when no scope was seeded (no filtering).</summary>
    internal static ToolRelevanceState? Current => AmbientState.Value;

    /// <summary>
    ///     Seeds the turn's relevance state and returns a scope whose disposal restores the prior ambient value (rather
    ///     than clearing it, so a nested seed cannot leak into an outer turn).
    /// </summary>
    /// <param name="active">
    ///     Whether filtering may engage at all. <see langword="false" /> — the shipped default — makes the hop a
    ///     reference-equality pass-through and suppresses the <c>list_tools</c> append.
    /// </param>
    /// <param name="coreNames">The node's always-on tool names, from <c>IToolRelevanceCoreSet</c>.</param>
    /// <param name="fittedOffer">Set only when the full offer does not fit the launched window.</param>
    public static IDisposable BeginScope(bool active, IReadOnlySet<string> coreNames, FittedToolOffer? fittedOffer = null)
    {
        ArgumentNullException.ThrowIfNull(coreNames);

        var previous = AmbientState.Value;
        AmbientState.Value = new ToolRelevanceState
        {
            Active = active,
            CoreNames = coreNames,
            FittedOffer = fittedOffer
        };
        return new Scope(previous);
    }

    // Restores the prior ambient state when disposed. Idempotent: a double-dispose re-restores the same value.
    private sealed class Scope : IDisposable
    {
        private readonly ToolRelevanceState? _previous;

        public Scope(ToolRelevanceState? previous)
        {
            _previous = previous;
        }

        public void Dispose()
        {
            AmbientState.Value = _previous;
        }
    }
}

/// <summary>
///     Identity of one outbound <c>tools</c> array: a 64-bit ordinal FNV-1a hash of the name sequence, in order, AND
///     the name sequence itself.
/// </summary>
/// <remarks>
///     Equality compares the hash first and then the names, so two arrays that hash alike are two DISTINCT keys with
///     two distinct decisions rather than one silently shared one — a collision costs one extra decision, never a
///     wrong answer.
/// </remarks>
internal readonly struct ArrayKey : IEquatable<ArrayKey>
{
    private const ulong FnvOffsetBasis = 14695981039346656037;
    private const ulong FnvPrime = 1099511628211;

    /// <summary>Builds a key over <paramref name="names" />, hashing the sequence in order.</summary>
    public ArrayKey(IReadOnlyList<string> names)
        : this(ComputeHash(names), [.. names])
    {
    }

    /// <summary>Builds a key with an explicit hash.</summary>
    /// <remarks>
    ///     Exists so a test can force two distinct name sequences to share a hash and prove the collision path keeps
    ///     two decisions.
    /// </remarks>
    internal ArrayKey(ulong hash, string[] names)
    {
        Hash = hash;
        Names = names;
    }

    /// <summary>The 64-bit ordinal FNV-1a hash of the name sequence.</summary>
    public ulong Hash { get; }

    /// <summary>The name sequence itself, kept for the compare; never mutated after construction.</summary>
    public string[] Names { get; }

    public static bool operator ==(ArrayKey left, ArrayKey right) =>
        left.Equals(right);

    public static bool operator !=(ArrayKey left, ArrayKey right) =>
        !left.Equals(right);

    public bool Equals(ArrayKey other)
    {
        return Hash == other.Hash
               && (Names ?? []).AsSpan().SequenceEqual((other.Names ?? []).AsSpan(), StringComparer.Ordinal);
    }

    public override bool Equals(object? obj)
    {
        return obj is ArrayKey other && Equals(other);
    }

    public override int GetHashCode()
    {
        return Hash.GetHashCode();
    }

    private static ulong ComputeHash(IReadOnlyList<string> names)
    {
        ArgumentNullException.ThrowIfNull(names);

        var hash = FnvOffsetBasis;
        foreach (var name in names)
        {
            foreach (var character in name ?? string.Empty)
            {
                hash = (hash ^ character) * FnvPrime;
            }

            // Separator byte, so ["ab","c"] and ["a","bc"] cannot hash alike through concatenation alone.
            hash = (hash ^ 0xFF) * FnvPrime;
        }

        return hash;
    }
}

/// <summary>
///     The decision for one tool array: which names were offered, which were held back, and which of the held-back
///     ones a <c>list_tools</c> call has since revealed.
/// </summary>
/// <remarks>
///     The decision OBJECT, not a key, is what the <c>list_tools</c> instance is bound to, so a reveal always lands on
///     the array the model was actually looking at.
/// </remarks>
internal sealed class ArrayDecision
{
    private readonly ConcurrentDictionary<string, byte> _revealed = new(StringComparer.Ordinal);

    private string? _requestedName;

    public required IReadOnlyList<string> OfferedNames { get; init; }

    public required IReadOnlyList<string> HiddenNames { get; init; }

    /// <summary>The window-fitted offer this decision was made under, or <see langword="null" />.</summary>
    public FittedToolOffer? FittedOffer { get; init; }

    /// <summary>With <see cref="FittedOffer" />: every rankable name, offered or hidden, in rank order.</summary>
    public IReadOnlyList<string> RankOrder { get; init; } = [];

    public bool TrySelect(string name)
    {
        if (FittedOffer is not { } fitted)
        {
            if (!HiddenNames.Contains(name, StringComparer.Ordinal) && !OfferedNames.Contains(name, StringComparer.Ordinal))
            {
                return false;
            }

            Reveal([name]);
            return true;
        }

        if (!RankOrder.Contains(name, StringComparer.Ordinal) || !fitted.TokenCosts.TryGetValue(name, out var cost)
                                                              || cost < 0 || cost > fitted.RankedTokenBudget)
        {
            return false;
        }

        Volatile.Write(ref _requestedName, name);
        return true;
    }

    /// <summary>
    ///     The hidden names <c>list_tools</c> may reveal: all of them, or under a fitted offer those that fit its budget
    ///     together, in rank order. A revealed tool must be sendable, or the next round would overflow the window.
    /// </summary>
    public IReadOnlyList<string> RevealableNames()
    {
        if (FittedOffer is not { } fitted)
        {
            return HiddenNames;
        }

        var room = fitted.RankedTokenBudget;
        var revealable = new List<string>();
        foreach (var name in RankOrder.Where(name => HiddenNames.Contains(name, StringComparer.Ordinal)))
        {
            if (fitted.TokenCosts.TryGetValue(name, out var cost) && cost >= 0 && cost <= room)
            {
                room -= cost;
                revealable.Add(name);
            }
        }

        return revealable;
    }

    /// <summary>
    ///     The names to send this round: the offer plus what <c>list_tools</c> revealed. Under a fitted offer the revealed
    ///     tools come first and the offered ranked tools fill what budget they leave, in rank order; the pinned tools stay.
    /// </summary>
    public IReadOnlySet<string> SentNames()
    {
        var sent = new HashSet<string>(OfferedNames, StringComparer.Ordinal);
        if (FittedOffer is not { } fitted)
        {
            sent.UnionWith(_revealed.Keys);
            return sent;
        }

        var requested = Volatile.Read(ref _requestedName);
        if (_revealed.IsEmpty && requested is null)
        {
            return sent;
        }

        // The pinned tools carry no cost; every ranked tool competes for the budget again, the ones the model asked for first.
        sent.ExceptWith(fitted.TokenCosts.Keys);
        var room = fitted.RankedTokenBudget;
        if (requested is not null)
        {
            _ = sent.Add(requested);
            room -= fitted.TokenCosts[requested];
        }

        foreach (var name in RankOrder.Where(IsRevealed).Concat(RankOrder.Where(name => OfferedNames.Contains(name, StringComparer.Ordinal))))
        {
            if (!sent.Contains(name) && fitted.TokenCosts.TryGetValue(name, out var cost) && cost >= 0 && cost <= room)
            {
                room -= cost;
                _ = sent.Add(name);
            }
        }

        return sent;
    }

    /// <summary>Lock-free union; idempotent, so a model calling <c>list_tools</c> twice reveals the same set.</summary>
    public void Reveal(IEnumerable<string> names)
    {
        ArgumentNullException.ThrowIfNull(names);
        Volatile.Write(ref _requestedName, null);

        foreach (var name in names)
        {
            _revealed[name] = 0;
        }
    }

    public bool IsRevealed(string name)
    {
        return _revealed.ContainsKey(name);
    }
}

/// <summary>The mutable holder in the ambient slot, one per turn.</summary>
/// <remarks>
///     The per-array decisions under it are computed exactly once each and reused across the turn's rounds, so a
///     tool-calling loop pays one selection rather than one per round — which is also what keeps the prompt prefix and
///     the compiled GBNF grammar stable within the turn.
/// </remarks>
internal sealed class ToolRelevanceState
{
    private readonly ConcurrentDictionary<ArrayKey, Lazy<Task<ArrayDecision>>> _byArray = new();

    /// <summary>
    ///     Hidden-tool count awaiting the runner's notice drain, from the most recently computed decision.
    ///     <see cref="Interlocked" />-exchanged inside the single-flight factory, so it always describes ONE array.
    /// </summary>
    public int PendingNoticeHiddenCount;

    /// <summary>
    ///     Eligible-tool total for the same decision as <see cref="PendingNoticeHiddenCount" />, so the drained pair is
    ///     always the "N of M" of a single array rather than a sum across two.
    /// </summary>
    public int PendingNoticeTotalCount;

    private int _lastRoundWithheldCount;

    /// <summary>
    ///     How many tools the most recent provider round of this turn left out of its array; zero when it sent the whole
    ///     array. A count only: read by the budget hop for the round's context snapshot, apart from the notice drain.
    /// </summary>
    public int LastRoundWithheldCount => Volatile.Read(ref _lastRoundWithheldCount);

    internal void RecordRoundWithheld(int count)
    {
        Volatile.Write(ref _lastRoundWithheldCount, Math.Max(count, 0));
    }

    public required bool Active { get; init; }

    public required IReadOnlySet<string> CoreNames { get; init; }

    /// <summary>The window-fitted offer, replacing the configured threshold; null when the full offer fits.</summary>
    public FittedToolOffer? FittedOffer { get; init; }

    /// <summary>Whether this array already has a decision, computed or in flight.</summary>
    /// <remarks>
    ///     The send-time hop asks before deciding whether it still needs a relevance query: one decision per array per
    ///     turn means a round carrying no text of its own — an approval resume — must reuse the decision rather than
    ///     fall through to the full array.
    /// </remarks>
    public bool HasDecision(ArrayKey key)
    {
        return _byArray.ContainsKey(key);
    }

    /// <summary>
    ///     Returns this array's decision, running <paramref name="factory" /> at most once per distinct key even under
    ///     concurrent callers.
    /// </summary>
    /// <remarks>
    ///     <see cref="LazyThreadSafetyMode.ExecutionAndPublication" /> is exactly-once by contract, so every caller
    ///     after the first awaits the same task. <b>The shared computation takes no caller token</b>, and eviction is
    ///     keyed to the SHARED task's terminal state, never to a caller's cancelled wait. See
    ///     docs/wiki/04-agent-mode.md ("The per-turn relevance scope") for why both matter.
    /// </remarks>
    public async Task<ArrayDecision> GetOrComputeAsync(ArrayKey key, Func<Task<ArrayDecision>> factory, CancellationToken callerToken)
    {
        ArgumentNullException.ThrowIfNull(factory);

        var lazy = _byArray.GetOrAdd(key, _ => new Lazy<Task<ArrayDecision>>(factory, LazyThreadSafetyMode.ExecutionAndPublication));

        // GetOrAdd may build more than one Lazy under contention, but only the published one is ever materialized here,
        // so the factory still runs exactly once per key.
        var shared = lazy.Value;

        // Eviction cannot depend on a waiter being present, so this hangs off the SHARED task and fires even when
        // nobody awaits; the finally stays as the belt. Observing Exception keeps an unawaited fault off the scheduler.
        _ = shared.ContinueWith(task =>
            {
                _ = task.Exception;
                _ = _byArray.TryRemove(KeyValuePair.Create(key, lazy));
            },
            CancellationToken.None,
            TaskContinuationOptions.NotOnRanToCompletion | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        try
        {
            return await shared.WaitAsync(callerToken).ConfigureAwait(false);
        }
        finally
        {
            // TERMINAL-but-unsuccessful, not merely faulted: a computation ending Canceled is not IsFaulted and caching
            // it would poison the key. An INCOMPLETE task fails IsCompleted, so a cancelled caller wait evicts nothing.
            if (shared.IsCompleted && !shared.IsCompletedSuccessfully)
            {
                // Value-comparing overload, so a racing recompute that already replaced this entry is not clobbered.
                _ = _byArray.TryRemove(KeyValuePair.Create(key, lazy));
            }
        }
    }
}
