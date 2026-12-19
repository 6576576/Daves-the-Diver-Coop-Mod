using System;
using HarmonyLib;
using SushiBar;
using SushiBar.QTE;
using UnityEngine;

namespace DaveTheDiverCoop;

// Problem: Previously, only one mini-game or dialogue screen could be open at
// a time in the Sushi Bar (SushiBar.QTE.QTEController is a single-slot
// singleton that takes over Handler_QTE and the QTE camera). Whenever one
// player started pouring tea/beer/cocktail, grating wasabi, cleaning, or
// talking, the other player was blocked from starting any mini-game.
//
// Fix: Hook QTEController.Execute(QTEType, Action<QTEResult, int>).
//  - If the native QTE screen and dialogue are free, let the first player use
//    the game's full native mini-game as before.
//  - If a mini-game, clean screen, or dialogue is ALREADY open for the other
//    player, intercept the second player's QTEController.Execute call and run
//    an independent, real-time side-by-side mini-game HUD on that player's side
//    of the screen (left for P1, right for P2), driven purely by that player's
//    own keys/controller. When finished, invoke the real onActionResult callback
//    with the real QTEResult and authentic gold payout from QTECoreLiquidSettings.
internal static class SushiParallelQTE
{
    internal static bool TestOff;
    internal static bool ForceParallelForTest;

    internal enum Mode
    {
        Pour,   // GreenTea, Beer, Cocktail, Coconut: hold to pour into sweet spot, release
        Mash,   // Wasabi, CocktailShaker, MangoShake: alternate Up/Down or mash to 100%
    }

    internal sealed class Session
    {
        internal bool ForP2;
        internal QTEType Type;
        internal Mode Mode;
        internal QTEController Controller;
        internal Action<QTEResult, int> OnResult;
        internal float Fill;         // 0..1
        internal bool StartedPour;
        internal float StartedAt;
        internal int LastDir;        // -1 down, +1 up for Wasabi alternation
        internal int Strokes;
        internal bool PrevAct, PrevUp, PrevDown;
    }

    private static Session _p1, _p2;
    private static GUIStyle _titleStyle, _hintStyle, _zoneStyle;

    internal static bool Player1Active => _p1 != null;
    internal static bool Player2Active => _p2 != null;
    internal static bool AnyActive => _p1 != null || _p2 != null;

    internal static void Reset()
    {
        Cancel(ref _p1, "reset");
        Cancel(ref _p2, "reset");
    }

    internal static bool ShouldIntercept(QTEController controller, QTEType type, bool forP2, out string reason)
    {
        reason = "";
        if (TestOff || !SushiCoop.Active)
            return false;
        if (ForceParallelForTest)
        {
            reason = "test";
            return true;
        }
        try
        {
            if (QTEController.IsPlaying()) { reason = "native QTE busy"; return true; }
            if (Singleton<DialogueManager>.hasInstance && Singleton<DialogueManager>.Instance.IsPlaying)
            {
                reason = "dialogue open";
                return true;
            }
            if (SushiCoop.CleanPanelOpen()) { reason = "clean screen open"; return true; }
            if (!forP2 && SushiCoop.Player2ScreenOpen) { reason = "P2 owns native screen"; return true; }
            if (forP2 && _p1 != null) { reason = "P1 parallel QTE active"; return true; }
        }
        catch { }
        return false;
    }

    internal static bool Start(QTEController controller, QTEType type, Action<QTEResult, int> onResult, bool forP2, string reason)
    {
        ref var slot = ref (forP2 ? ref _p2 : ref _p1);
        if (slot != null)
            return false; // this player is already in a parallel QTE

        var mode = (type == QTEType.WasabiGraters || type == QTEType.CocktailShaker || type == QTEType.MangoShake)
            ? Mode.Mash
            : Mode.Pour;

        slot = new Session
        {
            ForP2 = forP2,
            Type = type,
            Mode = mode,
            Controller = controller,
            OnResult = onResult,
            StartedAt = Time.realtimeSinceStartup,
            PrevAct = true, // require fresh press/hold after trigger
        };
        Plugin.Logger.LogInfo($"Parallel QTE started for {(forP2 ? "P2" : "P1")}: {type} ({mode}, because {reason})");
        CoopTest.Record($"parallel QTE started: {(forP2 ? "P2" : "P1")} {type} ({reason})");
        return true;
    }

    internal static void Tick()
    {
        if (_p1 != null) TickSession(ref _p1);
        if (_p2 != null) TickSession(ref _p2);
    }

    // Helper for automated tests: advance a running parallel QTE session deterministically.
    internal static bool StepForTest(bool forP2, float targetFill = 0.84f)
    {
        ref var slot = ref (forP2 ? ref _p2 : ref _p1);
        if (slot == null)
            return false;
        slot.Fill = targetFill;
        slot.StartedPour = true;
        Finish(ref slot, Evaluate(slot));
        return true;
    }

    private static void TickSession(ref Session s)
    {
        var age = Time.realtimeSinceStartup - s.StartedAt;
        if (age > 25f)
        {
            Finish(ref s, QTEResult.Bad);
            return;
        }

        bool actDown, upDown, downDown, cancelPressed;
        if (s.ForP2)
        {
            var mv = P2Keys.Move;
            actDown = P2Keys.Held(P2Keys.Action.Ok) || P2Keys.Held(P2Keys.Action.Interact) || mv.y < -0.35f;
            upDown = mv.y > 0.35f;
            downDown = mv.y < -0.35f;
            cancelPressed = P2Keys.Pressed(P2Keys.Action.Back);
        }
        else
        {
            var mv = SushiP1Drive.CurrentMove();
            actDown = SushiP1Drive.ActionDown("Sushi_QTE") || SushiP1Drive.ActionDown("Sushi_Serve") || mv.y < -0.35f;
            upDown = mv.y > 0.35f;
            downDown = mv.y < -0.35f;
            cancelPressed = SushiP1Drive.ActionEdge("Sushi_Trash");
        }

        var actPressed = actDown && !s.PrevAct;
        var upPressed = upDown && !s.PrevUp;
        var downPressed = downDown && !s.PrevDown;
        s.PrevAct = actDown;
        s.PrevUp = upDown;
        s.PrevDown = downDown;

        if (cancelPressed && age > 0.3f)
        {
            Finish(ref s, QTEResult.Bad);
            return;
        }

        if (s.Mode == Mode.Pour)
        {
            if (age < 0.2f)
                return;
            if (actDown)
            {
                s.StartedPour = true;
                s.Fill += Time.deltaTime * 0.42f;
                if (s.Fill >= 1.02f)
                {
                    s.Fill = 1.02f;
                    Finish(ref s, QTEResult.Bad);
                }
            }
            else if (s.StartedPour && s.Fill >= 0.12f)
            {
                Finish(ref s, Evaluate(s));
            }
        }
        else
        {
            var hit = false;
            if (upPressed && s.LastDir != 1) { s.LastDir = 1; hit = true; }
            else if (downPressed && s.LastDir != -1) { s.LastDir = -1; hit = true; }
            else if (actPressed) { hit = true; }

            if (hit)
            {
                s.Strokes++;
                s.Fill = Mathf.Clamp01(s.Strokes / 10f);
                if (s.Fill >= 1f)
                    Finish(ref s, QTEResult.Perfect);
            }
        }
    }

    private static QTEResult Evaluate(Session s)
    {
        if (s.Mode == Mode.Mash)
            return s.Fill >= 0.99f ? QTEResult.Perfect : (s.Fill >= 0.6f ? QTEResult.Good : QTEResult.Bad);
        if (s.Fill >= 0.76f && s.Fill <= 0.91f)
            return QTEResult.Perfect;
        if (s.Fill >= 0.60f && s.Fill <= 0.97f)
            return QTEResult.Good;
        return QTEResult.Bad;
    }

    private static void Finish(ref Session slot, QTEResult result)
    {
        var s = slot;
        slot = null;
        if (s == null)
            return;

        var pay = 0;
        try
        {
            if (s.Type == QTEType.WasabiGraters)
            {
                if (result != QTEResult.Bad)
                {
                    var graters = SushiBarContext.Operation?.WasabiGraters(Place.Main);
                    if (graters != null)
                    {
                        graters.Use(9010006);
                        graters.Release();
                    }
                }
            }
            else if (s.Controller != null)
            {
                var liquid = s.Controller.GetCore<QTECoreLiquid>(s.Type);
                if (liquid?.m_Settings != null)
                    pay = liquid.m_Settings.GetTotalPay(s.Type, result);
            }
        }
        catch (Exception exception)
        {
            Plugin.Logger.LogWarning($"Parallel QTE payout calc ({s.Type}): {exception.Message}");
        }

        Plugin.Logger.LogInfo($"Parallel QTE finished for {(s.ForP2 ? "P2" : "P1")}: {s.Type} -> {result} (pay={pay})");
        CoopTest.Record($"parallel QTE finished: {(s.ForP2 ? "P2" : "P1")} {s.Type} -> {result} pay={pay}");

        if (s.ForP2)
            SushiCoop.BeginTurnExternal();
        try
        {
            s.OnResult?.Invoke(result, pay);
        }
        catch (Exception exception)
        {
            Plugin.Logger.LogWarning($"Parallel QTE callback ({s.Type}): {exception.Message}");
        }
        finally
        {
            if (s.ForP2)
                SushiCoop.EndTurnExternal();
        }
    }

    private static void Cancel(ref Session slot, string why)
    {
        if (slot == null)
            return;
        Plugin.Logger.LogInfo($"Parallel QTE cancelled ({why}): {(slot.ForP2 ? "P2" : "P1")} {slot.Type}");
        slot = null;
    }

    internal static void Draw()
    {
        if (_p1 == null && _p2 == null)
            return;
        _titleStyle ??= new GUIStyle(GUI.skin.label) { alignment = TextAnchor.MiddleCenter, fontSize = 18, fontStyle = FontStyle.Bold, richText = true };
        _hintStyle ??= new GUIStyle(GUI.skin.label) { alignment = TextAnchor.MiddleCenter, fontSize = 13, richText = true };
        _zoneStyle ??= new GUIStyle(GUI.skin.label) { alignment = TextAnchor.MiddleRight, fontSize = 11, richText = true };

        if (_p1 != null) DrawPanel(_p1, 24f);
        if (_p2 != null) DrawPanel(_p2, Screen.width - 254f);
    }

    private static void DrawPanel(Session s, float x)
    {
        const float w = 230f, h = 210f;
        var y = Screen.height * 0.5f - h * 0.5f;
        var old = GUI.color;

        GUI.color = new Color(0.06f, 0.08f, 0.14f, 0.88f);
        GUI.DrawTexture(new Rect(x, y, w, h), Texture2D.whiteTexture);

        var accent = s.ForP2 ? new Color(0.78f, 0.56f, 1f, 1f) : new Color(0.35f, 0.85f, 1f, 1f);
        GUI.color = accent;
        GUI.DrawTexture(new Rect(x, y, w, 4f), Texture2D.whiteTexture);

        GUI.color = Color.white;
        var tag = s.ForP2 ? "<color=#C79BFF>P2</color>" : "<color=#66D9FF>P1</color>";
        GUI.Label(new Rect(x + 8f, y + 10f, w - 16f, 26f), $"{tag}  {s.Type}", _titleStyle);

        var barX = x + 76f;
        var barY = y + 46f;
        const float barW = 78f, barH = 112f;
        GUI.color = new Color(1f, 1f, 1f, 0.14f);
        GUI.DrawTexture(new Rect(barX, barY, barW, barH), Texture2D.whiteTexture);

        if (s.Mode == Mode.Pour)
        {
            // Good zone (60%..97%) and Perfect zone (76%..91%)
            DrawBand(barX, barY, barW, barH, 0.60f, 0.97f, new Color(0.3f, 0.9f, 0.4f, 0.30f));
            DrawBand(barX, barY, barW, barH, 0.76f, 0.91f, new Color(1f, 0.86f, 0.2f, 0.55f));
            GUI.color = Color.white;
            GUI.Label(new Rect(x + 6f, barY + barH * (1f - 0.91f), 64f, 20f), "<color=#FFE066>PERFECT</color>", _zoneStyle);
        }

        var clamped = Mathf.Clamp01(s.Fill);
        var fillH = barH * clamped;
        GUI.color = s.Type == QTEType.WasabiGraters ? new Color(0.45f, 0.88f, 0.32f, 0.92f)
            : s.Type == QTEType.Beer ? new Color(0.98f, 0.76f, 0.22f, 0.92f)
            : s.Type == QTEType.GreenTea ? new Color(0.55f, 0.86f, 0.38f, 0.92f)
            : accent;
        GUI.DrawTexture(new Rect(barX + 4f, barY + barH - fillH, barW - 8f, fillH), Texture2D.whiteTexture);

        GUI.color = Color.white;
        var hint = s.Mode == Mode.Pour
            ? (s.ForP2 ? "Hold <b>Down / A</b> to pour\nRelease in gold zone" : "Hold <b>S / Space</b> to pour\nRelease in gold zone")
            : (s.ForP2 ? "Alternate <b>Up / Down</b>\nor mash <b>A</b>!" : "Alternate <b>W / S</b>\nor mash <b>Space</b>!");
        GUI.Label(new Rect(x + 8f, y + 164f, w - 16f, 40f), hint, _hintStyle);

        GUI.color = old;
    }

    private static void DrawBand(float x, float y, float w, float h, float lo, float hi, Color c)
    {
        GUI.color = c;
        var top = y + h * (1f - hi);
        var bandH = h * (hi - lo);
        GUI.DrawTexture(new Rect(x, top, w, bandH), Texture2D.whiteTexture);
    }
}

[HarmonyPatch(typeof(QTEController), nameof(QTEController.Execute))]
internal static class ParallelQteExecutePatch
{
    private static bool Prefix(QTEController __instance, QTEType __0, Action<QTEResult, int> __1)
    {
        var forP2 = SushiCoop.InPlayer2Turn;
        if (!SushiParallelQTE.ShouldIntercept(__instance, __0, forP2, out var reason))
            return true;
        if (SushiParallelQTE.Start(__instance, __0, __1, forP2, reason))
            return false;
        return true;
    }
}
