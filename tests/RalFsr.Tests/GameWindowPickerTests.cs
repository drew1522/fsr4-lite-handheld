using RalFsrHelper.Core;
using Xunit;

namespace RalFsr.Tests;

/// <summary>Picking the game when another program's window is on top of it.</summary>
public class GameWindowPickerTests
{
    private const string Overlay = @"C:\Users\p\Downloads\Some-Overlay\overlay.exe";
    private const string Ds = @"C:\Steam\steamapps\common\DEATH STRANDING DIRECTORS CUT\ds.exe";
    private const string DsName = "DEATH STRANDING DIRECTOR'S CUT";

    private static readonly (string, string)[] Games =
    {
        (DsName, @"C:\Steam\steamapps\common\DEATH STRANDING DIRECTORS CUT"),
        ("Palworld", @"C:\Steam\steamapps\common\Palworld"),
    };

    private static GameWindowPicker.Choice Pick(string[] exes, string? name, bool isGame) =>
        GameWindowPicker.Pick(exes, name, isGame, Games);

    [Fact]
    public void Overlay_on_top_gives_the_game_underneath() =>
        Assert.Equal(new(1, true), Pick(new[] { Overlay, Ds }, DsName, true));

    [Fact]
    public void Overlay_alone_is_not_the_game_game_bar_names() =>
        Assert.Equal(new(0, false), Pick(new[] { Overlay }, DsName, true));

    [Fact]
    public void Another_game_underneath_is_not_picked_instead() =>
        Assert.Equal(new(0, false), Pick(new[] { Overlay, @"C:\Steam\steamapps\common\Palworld\Palworld.exe" }, DsName, true));

    [Fact]
    public void Game_on_top_stays_the_choice() =>
        Assert.Equal(new(0, true), Pick(new[] { Ds, Overlay }, DsName, true));

    [Fact]
    public void Game_no_launcher_knows_still_trusts_game_bar() =>
        Assert.Equal(new(0, true), Pick(new[] { @"D:\Games\Odd\odd.exe", Ds }, "Odd Game", true));

    [Fact]
    public void Without_game_bar_the_top_window_is_used() =>
        Assert.Equal(new(0, false), Pick(new[] { Overlay, Ds }, null, false));
}
