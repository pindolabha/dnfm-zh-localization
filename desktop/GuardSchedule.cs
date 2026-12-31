internal sealed class GuardSchedule
{
    internal enum Action { None, WaitForUpdater, WaitForGame, Refresh, RefreshBeforeGame, RefreshAfterUpdater, RequireRestart }
    private string settled;
    private bool sawUpdater;
    private bool sawUpdaterWindow;
    private bool appliedBeforeGame;
    private bool canLaunch;
    private string idleSnapshot;

    internal bool Armed => canLaunch;
    internal bool IsSettled(string snapshot) => !sawUpdater && idleSnapshot == null && settled == snapshot;

    internal Action Observe(bool updating, bool playing, string snapshot, bool updaterWindow = false)
    {
        if (canLaunch)
        {
            // A file changed before the launcher even started. Keep the ready
            // UI, but remember the last idle observation separately from the
            // verified preparation. Only a further change counts as patching.
            if (!updating && !sawUpdater && !playing)
            {
                if (snapshot != null && (idleSnapshot != null || snapshot != settled))
                    idleSnapshot = snapshot;
                return Action.None;
            }
            if (snapshot != null && snapshot != (idleSnapshot ?? settled)) return Action.RequireRestart;

            // If the launcher did not repair an external change, the old batch
            // still cannot be used at handoff. Never adopt that change as valid.
            if (idleSnapshot != null && (playing || !updating || (sawUpdaterWindow && !updaterWindow)))
                return Action.RequireRestart;
        }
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
                // A visible window just closed with unchanged resources.
                // Start the verified rename batch before the client reads it.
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
        idleSnapshot = null;
        sawUpdater = sawUpdaterWindow = appliedBeforeGame = false;
    }

    internal void Reset() => Settle(null, prepared: false);
}
