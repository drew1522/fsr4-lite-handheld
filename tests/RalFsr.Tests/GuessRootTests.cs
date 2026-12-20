using RalFsrHelper.Core;
using Xunit;

namespace RalFsr.Tests;

/// <summary>Where a running game's folder starts when no launcher knows the game (GameAnalyzer.GuessRoot).</summary>
public class GuessRootTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ralfsr-guessroot-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { /* temp folder */ }
    }

    private string Dir(params string[] parts)
    {
        var d = Path.Combine(new[] { _root }.Concat(parts).ToArray());
        Directory.CreateDirectory(d);
        return d;
    }

    [Fact]
    public void Usual_unreal_layout_is_three_levels_up()
    {
        var game = Dir("Game");
        var bin = Dir("Game", "Project", "Binaries", "Win64");
        Assert.Equal(game, GameAnalyzer.GuessRoot(bin));
    }

    [Fact]
    public void Phantom_blade_zero_epic_folder_finds_the_engine_folder_above()
    {
        var pbz = Dir("PBZ");
        Dir("PBZ", "Engine");
        Dir("PBZ", "ProjectPBZ");
        var exeDir = Dir("PBZ", "epicgamestore");
        Assert.Equal(pbz, GameAnalyzer.GuessRoot(exeDir));
    }

    [Fact]
    public void Phantom_blade_zero_steam_folder_two_levels_down_finds_it_too()
    {
        var pbz = Dir("PBZ");
        Dir("PBZ", "Engine");
        var exeDir = Dir("PBZ", "platform", "steam");
        Assert.Equal(pbz, GameAnalyzer.GuessRoot(exeDir));
    }

    [Fact]
    public void Other_games_keep_their_own_folder()
    {
        var exeDir = Dir("Games", "SomeGame");
        Assert.Equal(exeDir, GameAnalyzer.GuessRoot(exeDir));
    }
}
