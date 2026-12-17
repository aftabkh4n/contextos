namespace ContextOS.Core;

/// <summary>Canonical values for <see cref="Memory.ArchiveReason"/>.</summary>
public static class ArchiveReasons
{
    /// <summary>Archived by the decay pass because it was not recalled in time.</summary>
    public const string Decayed = "decayed";

    /// <summary>Archived by the forget tool.</summary>
    public const string Forgotten = "forgotten";

    /// <summary>Archived because a newer memory replaced it.</summary>
    public const string Superseded = "superseded";
}
