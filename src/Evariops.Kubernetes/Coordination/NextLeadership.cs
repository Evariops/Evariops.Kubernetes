namespace Evariops.Kubernetes.Coordination;

/// <summary>A leadership to act under: its term, and the token of its end.</summary>
internal static class NextLeadership
{
    /// <summary>How long to wait when a leadership is announced and its term is not there: it ended meanwhile.</summary>
    private static readonly TimeSpan Between = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// Waits for a leadership, and gives its term and its end, which belong to one another: the end is read first, so
    /// that a leadership that replaces it before its term is read has cancelled it.
    /// </summary>
    /// <remarks>
    /// The pause is on the machine's clock, whatever the clock of the caller: it only keeps a loop from spinning between
    /// the renew deadline of a leadership and its end, which come one after the other.
    /// </remarks>
    public static async Task<(LeadershipTerm Term, CancellationToken Ended)> WaitAsync(ILeadership leadership, CancellationToken cancellationToken)
    {
        while (true)
        {
            await leadership.WaitForLeadershipAsync(cancellationToken).ConfigureAwait(false);
            CancellationToken ended = leadership.LeadershipEnded;
            if (leadership.Term is { } term && !ended.IsCancellationRequested)
            {
                return (term, ended);
            }
            await Task.Delay(Between, TimeProvider.System, cancellationToken).ConfigureAwait(false);
        }
    }
}
