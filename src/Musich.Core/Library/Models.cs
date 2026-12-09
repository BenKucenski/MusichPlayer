namespace Musich.Core.Library;

/// <summary>What Immich and the PMI manifest say about one song, keyed by the SHA-256 of the MP3.</summary>
public sealed record TrackRecord(
    string Hash,
    string AssetId,
    string Title,
    string Artist,
    string Album,
    long DurationMs,
    int Disc,
    int Number,
    string? PayloadSha256,
    long AudioBytes);

/// <summary>A song at one place in the virtual folder tree. The same song can sit in several folders.</summary>
public sealed record LibraryTrack(
    string Path,
    string Hash,
    string Title,
    string Artist,
    string Album,
    int Seconds,
    int Disc,
    int Number);

public sealed class LibraryException(string message) : Exception(message);
