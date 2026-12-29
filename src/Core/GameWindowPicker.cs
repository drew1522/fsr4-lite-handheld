namespace RalFsrHelper.Core;

/// <summary>
/// Which of the large windows under Game Bar is the game. Normally the top one, but tools that draw over a game (frame
/// generation overlays) can sit on top of it. Game Bar still names the game underneath, so before 1.1.48 the tool was
/// taken for the game and OptiScaler was installed into the tool's folder (Ally FrameGen over DEATH STRANDING, 2026-12-29).
/// </summary>
public static class GameWindowPicker
{
    /// <param name="Index">The window to use, counted from the top.</param>
    /// <param name="TrustGameBar">False when Game Bar's "this is a game" is about another program than this window.</param>
    public readonly record struct Choice(int Index, bool TrustGameBar);

    /// <param name="exes">Exe paths of the large windows, top one first. At least one.</param>
    /// <param name="targetName">The game's name according to Game Bar.</param>
    /// <param name="launcherGames">Every game the launchers know: its name and folder.</param>
    public static Choice Pick(IReadOnlyList<string> exes, string? targetName, bool targetIsGame,
        IReadOnlyList<(string Name, string Root)> launcherGames)
    {
        if (launcherGames.Any(g => Inside(exes[0], g.Root))) return new Choice(0, targetIsGame);
        if (!targetIsGame || string.IsNullOrWhiteSpace(targetName)) return new Choice(0, targetIsGame);

        var key = CompatList.Key(targetName);
        var named = key.Length == 0 ? new() : launcherGames.Where(g => CompatList.Key(g.Name) == key).ToList();
        if (named.Count == 0) return new Choice(0, true); // no launcher knows the game: the top window is the best guess

        for (var i = 1; i < exes.Count; i++)
            if (named.Any(g => Inside(exes[i], g.Root))) return new Choice(i, true);

        // The game Game Bar names is installed somewhere else, so its word says nothing about this program.
        return new Choice(0, false);
    }

    private static bool Inside(string exe, string root) =>
        exe.StartsWith(root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
}
