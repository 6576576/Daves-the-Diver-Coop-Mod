using System;
using DRInput;

namespace DaveTheDiverCoop;

// The game keeps "which controls are in use" (keyboard+mouse or controller)
// in one slot on the input asset (_currentScheme). Once player 2 joins, that slot
// can end up empty: the game then thinks nobody uses a mouse (player 1's mouse
// aim breaks) and helper items such as the booster crash when they read it.
// On Mono we read and write DRInputAsset._currentScheme directly.
internal static class SchemeGuard
{
    private static bool _verified;
    private static DRInputAsset.SchemeName _lastGood = DRInputAsset.SchemeName.KeyboardMouse;
    private static int _logs;

    private static DRInputAsset Asset(PlayerCharacter p1)
    {
        try
        {
            return p1?.inputAsset;
        }
        catch
        {
            return null;
        }
    }

    internal static void Verify(PlayerCharacter p1)
    {
        if (_verified)
            return;
        var asset = Asset(p1);
        if (asset == null)
            return;
        var cur = asset._currentScheme;
        if (!cur.HasValue)
            return;
        _verified = true;
        _lastGood = cur.Value;
        Plugin.Logger.LogInfo($"Control mode slot verified (mode {_lastGood}, keyboard={p1.IsKeyboardMouse()})");
    }

    internal static void Repair(PlayerCharacter p1)
    {
        var asset = Asset(p1);
        if (asset == null)
            return;
        var cur = asset._currentScheme;
        if (cur.HasValue)
        {
            _verified = true;
            if (!_swapped)
                _lastGood = cur.Value;
            return;
        }
        asset._currentScheme = _lastGood;
        if (_logs++ < 10)
            Plugin.Logger.LogInfo($"Control mode slot was empty; restored mode {_lastGood}");
    }

    private static bool _swapped;
    private static DRInputAsset.SchemeName? _saved;

    // During player 2's turn the game should see a controller (stick aiming).
    internal static void BeginPlayer2(PlayerCharacter p1)
    {
        if (_swapped)
            return;
        var asset = Asset(p1);
        if (asset == null)
            return;
        _saved = asset._currentScheme;
        asset._currentScheme = DRInputAsset.SchemeName.GamePad;
        _swapped = true;
    }

    internal static void EndPlayer2(PlayerCharacter p1)
    {
        if (!_swapped)
            return;
        _swapped = false;
        var asset = Asset(p1);
        if (asset == null)
            return;
        asset._currentScheme = _saved ?? _lastGood;
    }
}
