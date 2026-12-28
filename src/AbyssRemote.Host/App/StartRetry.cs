namespace AbyssRemote.Host.App;

/// <summary>Decides when a start that failed is tried again without anyone asking. Abyss Remote
/// starts with Windows, often with nobody at the PC, and what stops it then usually passes by
/// itself: a file the antivirus still holds, a port another program has not let go of yet.
/// Without this, one bad moment after a restart left it switched off until someone clicked
/// "Try again", which nobody away from home can do.</summary>
internal sealed class StartRetry
{
    /// <summary>Soon at first, then once a minute for as long as it takes.</summary>
    internal static readonly TimeSpan[] FirstWaits = [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30)];
    internal static readonly TimeSpan LaterWait = TimeSpan.FromSeconds(60);

    private DateTimeOffset? _due;
    private int _failed; // starts that failed since the server last ran
    private HostStatus? _counted;

    /// <summary>A part of the program that is missing does not come back by waiting. Everything
    /// else can pass, or can be put right by the user while the tries go on.</summary>
    public static bool CanPass(StartProblemKind kind) => kind != StartProblemKind.WebUiMissing;

    /// <summary>The server reported a new status.</summary>
    public void Seen(HostStatus status, DateTimeOffset now)
    {
        switch (status.Phase)
        {
            case HostPhase.Running:
                _failed = 0;
                _due = null;
                break;
            case HostPhase.Failed when status.Problem is { } problem && CanPass(problem.Kind):
                if (ReferenceEquals(status, _counted)) break; // the same failure, reported again
                _counted = status;
                _due = now + (_failed < FirstWaits.Length ? FirstWaits[_failed] : LaterWait);
                _failed++;
                break;
            default:
                // Stopped or starting: a try is under way, or the user is changing something.
                // A failure that cannot pass ends the tries as well.
                _due = null;
                break;
        }
    }

    /// <summary>Asked once a second. True exactly once per failed start, when its wait is over.</summary>
    public bool Due(DateTimeOffset now)
    {
        if (_due is not { } due || now < due) return false;
        _due = null;
        return true;
    }

    /// <summary>How many starts have failed in a row.</summary>
    public int Failed => _failed;
}
