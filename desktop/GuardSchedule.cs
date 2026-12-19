internal sealed class GuardSchedule
{
    internal enum Action { None, WaitForUpdater, WaitForGame, Refresh, RefreshBeforeGame, RefreshAfterUpdater }
    private string settled;
    private bool sawUpdater;
    private bool sawUpdaterWindow;
    private bool appliedBeforeGame;
    private bool canLaunch;

    internal bool IsSettled(string snapshot) => !sawUpdater && settled == snapshot;

    internal Action Observe(bool updating, bool playing, string snapshot, bool updaterWindow = false)
    {
        if (updating)
        {
            // An early updater must not pick up an old plan from disk while
            // this run is waiting for its first complete preparation.
            UpdaterStarted();
            if (!canLaunch) return Action.WaitForUpdater;
            if (updaterWindow)
            {
                sawUpdaterWindow = true;
                appliedBeforeGame = false;
            }
            else if (sawUpdaterWindow)
            {
                return appliedBeforeGame ? Action.None : Action.RefreshBeforeGame;
            }
            if (!updaterWindow && appliedBeforeGame) return Action.None;
            return Action.WaitForUpdater;
        }
        if (sawUpdater) return Action.RefreshAfterUpdater;
        if (snapshot == settled) return Action.None;
        Reset();
        return playing ? Action.WaitForGame : Action.Refresh;
    }

    internal void UpdaterStarted()
    {
        if (canLaunch) sawUpdater = true;
        else Reset();
    }

    internal void AppliedBeforeGame() => appliedBeforeGame = true;

    internal void Settle(string snapshot, bool prepared)
    {
        settled = snapshot;
        canLaunch = prepared;
        sawUpdater = sawUpdaterWindow = appliedBeforeGame = false;
    }

    internal void Reset() => Settle(null, prepared: false);
}
