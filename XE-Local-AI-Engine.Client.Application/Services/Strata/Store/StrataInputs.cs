namespace XE_Local_AI_Engine.Client.Services.Strata.Store;

internal sealed class StrataInputs : IAsyncDisposable
{
    private readonly FileStream _hold;
    private FileStream? _weight;

    internal StrataInputs(FileStream hold, string stamp)
    {
        _hold = hold;
        Stamp = stamp;
    }

    internal string Stamp { get; }
    internal string SourcePath => _weight!.Name;

    internal void Pin(string source) =>
        _weight = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);

    public async ValueTask DisposeAsync()
    {
        await using var hold = _hold;
        await using var weight = _weight;
    }
}
