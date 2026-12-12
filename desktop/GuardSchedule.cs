internal sealed class GuardSchedule
{
    internal enum Action { None, WaitForUpdater, WaitForGame, Refresh, RefreshBeforeGame, RefreshAfterUpdater }
    private string settled;
    private bool sawUpdater;
    private bool sawUpdaterWindow;
    private bool appliedBeforeGame;

    internal bool IsSettled(string snapshot) => !sawUpdater && settled == snapshot;

    internal Action Observe(bool updating, bool playing, string snapshot, bool updaterWindow = false)
    {
        if (updating)
        {
            UpdaterStarted();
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
        return playing ? Action.WaitForGame : Action.Refresh;
    }

    internal void UpdaterStarted() => sawUpdater = true;

    internal void AppliedBeforeGame() => appliedBeforeGame = true;

    internal void Settle(string snapshot)
    {
        settled = snapshot;
        sawUpdater = sawUpdaterWindow = appliedBeforeGame = false;
    }

    internal void Reset() => Settle(null);
}
