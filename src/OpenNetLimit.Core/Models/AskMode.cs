namespace OpenNetLimit.Core.Models;

/// <summary>What to do about a program Ask mode held back.</summary>
public enum AskChoice
{
    /// <summary>An Allow rule: it's never asked about again.</summary>
    Allow,

    /// <summary>Let it through until it exits. A new start of the program is asked about again.</summary>
    AllowOnce,

    /// <summary>A Block rule.</summary>
    Block,

    /// <summary>A Limit rule with the rates in the answer.</summary>
    Limit
}

/// <summary>
/// A program that tried to reach the network while Ask mode was on and no rule named it. Its
/// traffic is dropped until someone answers.
/// </summary>
public sealed class AskPrompt
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string ProcessName { get; init; } = string.Empty;
    public string? ProcessPath { get; init; }

    /// <summary>
    /// Suggested segment-wildcard path when a versioned folder is detected (e.g. app-*), or the
    /// whole temp folder (ending in \*) for a signed program that runs from one.
    /// </summary>
    public string? SuggestedWildcardPath { get; set; }

    /// <summary>Verified Authenticode publisher name of the executable, if validly signed.</summary>
    public string? VerifiedPublisher { get; set; }

    /// <summary>Every running copy of the program that's been held, so Allow once covers them all.</summary>
    public uint[] ProcessIds { get; set; } = [];

    /// <summary>Where its first held connection went.</summary>
    public string Protocol { get; init; } = string.Empty;
    public string RemoteAddress { get; init; } = string.Empty;
    public int RemotePort { get; init; }

    /// <summary>The name it looked up for <see cref="RemoteAddress"/>, when a DNS answer gave one.</summary>
    public string? RemoteHost { get; init; }

    public DateTime FirstAttemptAt { get; init; }
    public DateTime LastAttemptAt { get; set; }

    /// <summary>Packets held back so far.</summary>
    public long HeldPackets { get; set; }

    public AskPrompt Copy() => new()
    {
        Id = Id,
        ProcessName = ProcessName,
        ProcessPath = ProcessPath,
        SuggestedWildcardPath = SuggestedWildcardPath,
        VerifiedPublisher = VerifiedPublisher,
        ProcessIds = ProcessIds.ToArray(),
        Protocol = Protocol,
        RemoteAddress = RemoteAddress,
        RemotePort = RemotePort,
        RemoteHost = RemoteHost,
        FirstAttemptAt = FirstAttemptAt,
        LastAttemptAt = LastAttemptAt,
        HeldPackets = HeldPackets
    };
}

/// <summary>An answer to an <see cref="AskPrompt"/>.</summary>
public sealed class AskAnswer
{
    public Guid Id { get; set; }
    public AskChoice Choice { get; set; }

    /// <summary>For <see cref="AskChoice.Limit"/>: 0 leaves that direction unlimited.</summary>
    public long DownloadBytesPerSecond { get; set; }
    public long UploadBytesPerSecond { get; set; }

    /// <summary>Optional UTC expiration for the rule created by Allow, Block, or Limit.</summary>
    public DateTime? ActiveUntil { get; set; }

    /// <summary>Use <see cref="AskPrompt.SuggestedWildcardPath"/> when creating the rule.</summary>
    public bool UseWildcardPath { get; set; }

    /// <summary>Optional verified Authenticode publisher constraint to attach to the created rule.</summary>
    public string? PublisherFilter { get; set; }
}

/// <summary>Whether Ask mode is on, and what's waiting for an answer.</summary>
public sealed class AskStatus
{
    public bool Enabled { get; init; }

    /// <summary>Whether Ask mode also comes on by itself while the connection is metered.</summary>
    public bool AskWhenMetered { get; init; }

    /// <summary>It's on only because the connection is metered, and goes off again when that ends.</summary>
    public bool OnForMetered { get; init; }

    public IReadOnlyList<AskPrompt> Pending { get; init; } = [];
}

/// <summary>One of an app's open connections, as the app list shows it.</summary>
public sealed class OpenConnection
{
    public uint ProcessId { get; init; }
    public string Protocol { get; init; } = string.Empty;
    public string LocalAddress { get; init; } = string.Empty;
    public int LocalPort { get; init; }
    public string RemoteAddress { get; init; } = string.Empty;
    public int RemotePort { get; init; }

    /// <summary>The name the PC looked up for the remote address, when a DNS answer gave one.</summary>
    public string? RemoteHost { get; init; }

    public long BytesReceived { get; init; }
    public long BytesSent { get; init; }
    public DateTime EstablishedAt { get; init; }
}
