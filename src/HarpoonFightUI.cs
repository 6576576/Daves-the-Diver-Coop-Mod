using HarmonyLib;
using UnityEngine;

namespace DaveTheDiverCoop;

// Reeling in a strong fish shows a mash / stick-shake gauge that follows "the
// player" (player 1). Remember which diver is fighting a fish, and while it's
// player 2, place the gauge over player 2.
internal static class HarpoonFight
{
    private static PlayerCharacter _fighter;

    internal static bool Player2Fighting
    {
        get
        {
            var p2 = SecondDiver.Player2;
            return p2 != null && _fighter != null && _fighter.Ptr() == p2.Ptr();
        }
    }

    internal static void Started(PlayerCharacter who)
    {
        _fighter = who;
        Plugin.Logger.LogInfo($"Harpoon fight started by {(SecondDiver.IsPlayer2(who) ? "player 2" : "player 1")}");
    }

    internal static void Ended(PlayerCharacter who)
    {
        if (_fighter != null && who != null && _fighter.Ptr() == who.Ptr())
            _fighter = null;
    }
}

[HarmonyPatch(typeof(PlayerCharacter), nameof(PlayerCharacter.Event_OnFightnHarpoonProjectile))]
internal static class HarpoonFightStart
{
    private static void Postfix(PlayerCharacter __instance) => HarpoonFight.Started(__instance);
}

[HarmonyPatch(typeof(PlayerCharacter), nameof(PlayerCharacter.OnEndFightHarpoonProjectile))]
internal static class HarpoonFightEnd
{
    private static void Postfix(PlayerCharacter __instance) => HarpoonFight.Ended(__instance);
}

[HarmonyPatch(typeof(StickShakeFightUI), nameof(StickShakeFightUI.LateUpdate))]
internal static class HarpoonFightGaugeOverP2
{
    private static void Prefix(ref bool __state)
    {
        __state = HarpoonFight.Player2Fighting && !SecondDiver.InPlayer2Turn;
        if (__state)
            SecondDiver.BeginPlayer2Turn(SecondDiver.Player2);
    }

    private static void Postfix(StickShakeFightUI __instance, bool __state)
    {
        try
        {
            if (SplitScreenCamera.Active && __instance != null && __instance.transform.parent != null)
            {
                var p2Fight = HarpoonFight.Player2Fighting;
                var fighter = p2Fight ? SecondDiver.Player2 : SecondDiver.Player1;
                var pos = fighter != null
                    ? fighter.transform.position
                    : (Singleton<InGameManager>.hasInstance ? Singleton<InGameManager>.Instance.playerCharacterPosition : Vector3.zero);
                var cam = p2Fight
                    ? (SplitScreenCamera.CameraForPlayer2 ?? SplitScreenCamera.CameraForPlayer1)
                    : SplitScreenCamera.CameraForPlayer1;
                var v = SplitScreenCamera.WorldToFullViewport(cam, pos);
                var rt = __instance.transform.parent.rectTransform();
                if (rt != null)
                {
                    rt.anchorMin = v;
                    rt.anchorMax = v;
                }
            }
        }
        catch { }
        if (__state)
            SecondDiver.EndPlayer2Turn(SecondDiver.Player2);
    }
}
