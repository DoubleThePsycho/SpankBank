namespace SpankBank.Worker.Progress;

/// <summary>The wake-up calls between the command server and the loops that do the work.</summary>
public sealed class WorkerSignals
{
    /// <summary>Something for the scheduler: a run-now request or changed watches.</summary>
    public Signal Scheduler { get; } = new();

    /// <summary>New posts may be waiting to download.</summary>
    public Signal Downloads { get; } = new();

    /// <summary>Something for the rubbish bin: a delete, restore or empty request.</summary>
    public Signal Bin { get; } = new();

    /// <summary>Files the user uploaded for missing posts are waiting to be put in place.</summary>
    public Signal Imports { get; } = new();

    /// <summary>The catalog may have changed the file of posts that are already here (an export was imported).</summary>
    public Signal Replacements { get; } = new();

    /// <summary>New image files arrived that need a picture hash (see <c>ImageHashService</c>).</summary>
    public Signal Hashes { get; } = new();
}
