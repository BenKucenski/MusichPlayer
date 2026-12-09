namespace Musich.Core.Stems;

public static class StemStates
{
    public const string Idle = "idle", Working = "working", Done = "done", Failed = "failed";
}

/// <summary>One song's separation: where it is, and which stem files are saved.</summary>
public sealed class StemState
{
    public string State { get; set; } = StemStates.Idle;
    public string Message { get; set; } = "";
    public string Job { get; set; } = "";
    public Dictionary<string, string> Files { get; set; } = [];
    public List<string> Saved { get; set; } = [];

    /// <summary>The stems that can be played; empty until every one is saved.</summary>
    public IReadOnlyList<string> Stems => State == StemStates.Done ? Saved : [];
}

public sealed class StemException(string message, int status = 0) : Exception(message)
{
    public int Status { get; } = status;
}
