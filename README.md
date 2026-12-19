# Daves the Divers: Local Co-op for Dave the Diver (`mono-port`, v0.4.2)

A BepInEx 5 mod that adds a **second, purple Dave** to *Dave the Diver* for local co-op on one PC — with **split-screen dual cameras**, **native Xbox / PS5 DualSense / Nintendo Switch Pro controller support**, **Bluehole + Jungle DLC** (surface, evening grill, and underwater lake), **Boss fights**, **Farm**, **Story cutscenes**, and **Sushi Bar parallel mini-games**.

> **Build target**: Steam **Mono** build (`buildid 27054572+`, Unity `6000.0.83`, **BepInEx 5.4.23.x x64**).  
> The older IL2CPP / BepInEx 6 build is preserved on the `main` branch.  
> Always back up your save before trying a mod.

This fork builds on [masonan777/Daves-the-Diver-Coop-Mod](https://github.com/masonan777/Daves-the-Diver-Coop-Mod) (MIT).

## What works (verified on Steam Mono build 27054572)

**Underwater Dives & Split-Screen**
- **Split-screen dual cameras (`F1` to toggle)**: P1 on the left half, P2 on the right half, with full-screen URP UI compositing, independent LOD / fish spawning, independent headlights/fog, full P1 camera isolation from P2 harpoon/weapon/zoom/shake requests, and automatic yield during cutscenes and menus.
- **Full 2-player dive gameplay**: P2 swims, dashes, uses harpoon, knife, guns, and helper items with their own purple oxygen/shield/depth HUD (bottom-right) and equipment bar (top-left of P2's right half, clearing both the center mission radar and top-right mission/target icons). Cargo weight is shared; if either diver runs out of O2, the dive ends.
- **Isolated bullet-time / aim focus**: P1's harpoon/gun aim uses a local slow-mo bubble instead of slowing global `Time.timeScale` for P2; P2 gets their own local slow-mo bubble + subtle aim assist (`[Player2Focus]`).
- **Shark grabs & Sawtooth sharks**: Sawtooth shark (`QTEAble`) and regular shark grabs work independently for both P1 and P2 without locking the other player, bleeding grab animations onto P2, teleporting clinging mobs from P2 to P1, or looping P2's hurt animation.
- **Flash isolation**: P1 taking damage no longer flashes P2 red.

**Jungle DLC Co-op**
- **Above-water Jungle surface** (`DR_Jungle_Lobby`, `DR_Jungle_Beach`, `DR_Jungle_RPG_*`): independently driven purple Spine P2 with walk, sprint, kickboard toggle, interactions, building interior sync, and floating `P2` badge.
- **Jungle evening grill / sushi bar** (`DR_Jungle_SushiBar`): purple P2 walks, dashes, whacks monkeys, fans the grill, and picks up / serves orders without disrupting P1's prompts.
- **Jungle underwater lake** (`DR_Jungle_Lake`, `DR_Jungle_Lake_Mahoni`): split-screen dive, properly docked P2 O2 + Jungle Hazard Shield + equipment HUD, isolated `InGameMetaGunSystem`, synced Hazard Shield & Sunang Emitter, and Mahoni net redirect to P2.

**Boss Fights, Boat, Farm, Story & Sushi Bar**
- **Bluehole Boat (`DR_Lobby`)** (`BoatDiver.cs`): P2 walks/dashes freely across Cobra's boat deck with independent animations, thumbs-up emote (`Item`), boat station/dive interactions (`Interact`), and strict deck-bounds clamping (`m_MoveArea`) so neither P2 nor P1 moving to the edges can place P2 outside the boat.
- **Boss fights** (`BossCoop.cs`): SA bosses (verified live on Great White Shark, Mantis Shrimp, Helicoprion) and legacy boss detection — aggro retargets to the nearest alive diver, boss invincibility flags sync to P2, cutscene camera handoff, Wolffish/Mantis Shrimp/Snapping Turtle/Sulong QTE fixes, and in-place retry sync.
- **Farm** (`FarmCoop.cs`): second purple Dave walks, dashes, waters, sows, fertilizes, harvests, weeds, refills water, and tends chickens alongside P1.
- **Story / cutscenes** (`StoryCoop.cs`): yields camera cleanly, protects P2 from O2 drain & damage, and brings P2 back beside P1 after cutscene teleports.
- **Sushi Bar (night) + Simultaneous Mini-Games** (`SushiCoop.cs`, `SushiParallelQTE.cs`): both players serve/clean/talk simultaneously, and if one player is already in a mini-game or dialogue, the other player's drink/wasabi mini-game opens in an independent side-by-side HUD instead of blocking.

**Controllers (Zero Leak to P1)**
- **Xbox / XInput**, **PS5 DualSense** (USB/BT native HID), and **Nintendo Switch Pro** (USB/BT native HID, optional Nintendo A/B/X/Y mapping via `[Player2] SwitchProNintendoFaceButtons`).
- Join/leave anytime with **`F9`** or **`LB + RB` / `L1 + R1` / `L + R`** on P2's controller.

**Known Untested / Remaining Gaps**
- Jungle DLC bosses (201–204) in-level combat, Jungle RPG dungeons (`DR_Jungle_RPG_*`), legacy boss active encounters (`Boss_000`–`Boss_002` on saves where those bosses are not yet cleared), and boss-death in-place retry flow have not been end-to-end automated yet.
- Physical USB/Bluetooth PS5 DualSense and Switch Pro hardware was verified via Unity InputSystem's native HID device/event pipeline (not physical hardware on the test machine).

## Install

1. Install **BepInEx 5 (Windows x64, Mono)**, e.g. `5.4.23.6` from [BepInEx releases](https://github.com/BepInEx/BepInEx/releases), into your *Dave the Diver* game folder. Run the game once so BepInEx initializes.
2. Put `DaveTheDiverLocalCoop.dll` in `<Dave the Diver>\BepInEx\plugins\DaveTheDiverLocalCoop\`.
3. Start the game and load a save. Press **`F9`**, or **`LB + RB` / `L1 + R1` / `L + R`** on P2's controller, to join or leave. Press **`F1`** in a dive to toggle split-screen / shared camera.

Settings are generated on first run in `BepInEx\config\dev.davethedivercoop.local.cfg`.

## Controls (Player 2, Defaults)

| Action | Keyboard | Xbox | PS5 DualSense | Switch Pro (Nintendo layout) |
|---|---|---|---|---|
| Move / Swim | Arrow keys | Left stick | Left stick | Left stick |
| Aim | — | Right stick | Right stick | Right stick |
| Interact / Pick up | Right Shift | X | Square | X |
| OK / Hold to aim | Enter | A | Cross | A |
| Back / Knife | Backspace | B | Circle | B |
| Fire harpoon / gun | Slash / Right Alt | RT | R2 | ZR |
| Long dash / Short dash | Period / Comma | LT / L3 | L2 / L3 | ZL / L3 |
| Use item / Switch item / Switch weapon | U / I / O | Y / LB / RB | Triangle / L1 / R1 | Y / L / R |

Other shortcuts:
- **`F1`**: Toggle split-screen dual cameras during dives.
- **`F9`** (or `LB+RB` / `L1+R1` / `L+R`): Add / remove Player 2.
- **Pause menu `RB` / `E`**: Switch Equipment view between P1 and P2.
- **Pause menu hold `Delete` / `View` (2s)**: Drop P2 and reload last save if stuck.
- **`Shift + F5`**: Run the live observable 6-scenario Boss & Jungle regression suite.

## Build

Requires **.NET 8 SDK** (targets `netstandard2.1` and publicizes the game's Mono assemblies via `BepInEx.AssemblyPublicizer.MSBuild`) and **BepInEx 5** installed in the game folder:

```powershell
dotnet build -c Release -p:GameInstallPath="<your Steam library>\steamapps\common\Dave the Diver"
```

Pass `-p:DeployPlugin=false` if you don't want MSBuild to copy the built DLL into the game folder automatically.

## Automated Regression Suites

- `[Test] AutoRun = true`: Dive grab suite (8/8 PASS + mutation pass) + extended 20-check suite (flash isolation, split-screen, P2 harpoon focus, P1 bullet-time isolation, P1 grab ownership, P2 hurt-loop recovery, PS5/Switch Pro HID interception, Farm, Sushi parallel QTE, Story guard).
- `[Test] RunBossJungleSuite = true` (or `Shift + F5`): Live observable 6-scenario suite covering Jungle Surface (`DR_Jungle_Lobby`), Jungle Night Grill (`DR_Jungle_SushiBar`), Jungle Underwater Lake (`DR_Jungle_Lake` + split-screen + P2 HUD screen-bounds assertions), Great White Shark, Mantis Shrimp, and Helicoprion (6/6 PASS).

## License

MIT; see [LICENSE](LICENSE). *Dave the Diver* belongs to MINTROCKET / NEXON. This repository contains no game code or assets.
