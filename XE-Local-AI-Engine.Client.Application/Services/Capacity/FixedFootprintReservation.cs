namespace XE_Local_AI_Engine.Client.Services.Capacity;

/// <summary>The answer of <see cref="ICapacityService.TryReserveFixedFootprintAsync" />: a held reservation, or a user-safe refusal.</summary>
public sealed class FixedFootprintReservation
{
    /// <summary>The pending-footprint booking to dispose once the load is ready or failed; <see langword="null" /> on a refusal.</summary>
    public IDisposable? Reservation { get; init; }

    /// <summary>Why nothing was reserved, with the needed and free figures when they were measured; <see langword="null" /> when reserved.</summary>
    public string? Refusal { get; init; }

    public static FixedFootprintReservation Refused(string refusal) =>
        new()
        {
            Refusal = refusal
        };
}
