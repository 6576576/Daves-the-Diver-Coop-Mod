using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using BepInEx.Configuration;
using Unity.Collections;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.DualShock;
using UnityEngine.InputSystem.LowLevel;
using UnityEngine.InputSystem.Switch;
using UnityEngine.InputSystem.XInput;

namespace DaveTheDiverCoop;

// Player 2's controller, supporting two backends:
//   1. XInput (xinput1_4.dll) for Xbox controllers and Steam Input virtual pads.
//      The matching Unity InputSystem device is disabled so P2 never moves P1.
//   2. Native Unity InputSystem HID (InputSystem.onEvent interception) for PS5
//      DualSense, PS4 DualShock, Nintendo Switch Pro, and other non-XInput HID
//      gamepads. Unity runs IEventPreProcessor first (normalizing USB & Bluetooth
//      DualSense/Switch Pro reports), then our onEvent listener decodes the
//      controls via ReadValueFromEvent and marks eventPtr.handled = true so zero
//      input leaks to P1 or switches P1's keyboard/mouse prompts.
internal static class P2Pad
{
    [StructLayout(LayoutKind.Sequential)]
    private struct XInputGamepad
    {
        public ushort Buttons;
        public byte LeftTrigger, RightTrigger;
        public short LeftX, LeftY, RightX, RightY;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XInputState
    {
        public uint Packet;
        public XInputGamepad Pad;
    }

    [DllImport("xinput1_4.dll", EntryPoint = "XInputGetState")]
    private static extern uint GetState(uint user, out XInputState state);

    private const ushort DpadUp = 0x0001, DpadDown = 0x0002, DpadLeft = 0x0004, DpadRight = 0x0008;
    private const ushort Start = 0x0010, View = 0x0020, LeftStick = 0x0040;
    private const ushort LB = 0x0100, RB = 0x0200, A = 0x1000, B = 0x2000, X = 0x4000, Y = 0x8000;
    private const float Deadzone = 0.3f;
    private const float ButtonThreshold = 0.5f;
    private const float TriggerThreshold = 0.24f; // ~60/255, matches XInput

    private struct HidClaimTrack
    {
        public bool LeftShoulder;
        public bool RightShoulder;
        public bool Both;
    }

    private static ConfigEntry<string> _setting;
    private static ConfigEntry<bool> _p1Keyboard;
    private static ConfigEntry<bool> _switchProNintendoFace;

    // XInput state
    private static int _slot = -1;
    private static XInputState _state;
    private static bool _connected;
    private static ushort _previousButtons;
    private static float _nextScan;
    private static bool _available = true;
    private static readonly ushort[] _lastButtons = new ushort[4];
    private static readonly List<InputDevice> _hiddenPads = new();
    private static float _claimedAt;
    private static bool _lent;

    // Native Unity InputSystem HID state (PS5 DualSense / PS4 DualShock / Switch Pro / generic HID)
    private static Gamepad _hidPad;
    private static ushort _hidButtons;
    private static Vector2 _hidLeftStick;
    private static Vector2 _hidRightStick;
    private static float _hidLeftTrigger;
    private static float _hidRightTrigger;
    private static bool _hidIsSwitchPro;
    private static bool _hidHooked;
    private static bool _pendingHidReset;
    private static bool _pendingHidJoin;
    private static readonly Dictionary<int, HidClaimTrack> _hidClaimState = new();

    // Mutation-test switch: when true, HID event interception is bypassed so
    // automated tests prove the test fails without HID isolation.
    internal static bool HidTestOff;

    internal static bool Connected => _connected;
    internal static int Slot => _slot;
    internal static bool IsHidMode => _hidPad != null;
    internal static bool Lent => _lent;

    internal static string ControllerLabel
    {
        get
        {
            if (_hidPad != null)
                return FriendlyHidName(_hidPad);
            if (_slot >= 0)
                return $"Controller {_slot + 1}";
            return "Controller";
        }
    }

    internal static void Bind(ConfigFile config)
    {
        _setting = config.Bind("Player2", "Controller", "auto",
            "Player 2's controller: auto (press LB+RB / L1+R1 / L+R), off, 1-4 (XInput slot), hid (any PS5/PS4/Switch Pro), ps5, or switch");
        _p1Keyboard = config.Bind("Player2", "Player1UsesKeyboard", true,
            "With only one controller plugged in: true = it belongs to player 2 (player 1 plays on keyboard/mouse), " +
            "false = it belongs to player 1");
        _switchProNintendoFace = config.Bind("Player2", "SwitchProNintendoFaceButtons", true,
            "On Nintendo Switch Pro controllers, map physical A (right) = Confirm, B (bottom) = Back, X (top) = Interact, Y (left) = Item (matches the game's Switch layout).");
    }

    private static void EnsureHidHooks()
    {
        if (_hidHooked)
            return;
        _hidHooked = true;
        InputSystem.onEvent += OnInputEvent;
        InputSystem.onDeviceChange += OnDeviceChange;
    }

    private static bool IsHidCandidate(Gamepad pad)
    {
        if (pad == null || !pad.added || !pad.enabled)
            return false;
        if (P2VirtualPad.IsVirtualDevice(pad))
            return false;
        // XInput controllers are handled by the XInput backend (xinput1_4.dll).
        if (pad is XInputController)
            return false;
        var iface = pad.description.interfaceName ?? "";
        if (string.Equals(iface, "XInput", StringComparison.OrdinalIgnoreCase))
            return false;
        var layout = pad.layout ?? "";
        if (layout.IndexOf("XInput", StringComparison.OrdinalIgnoreCase) >= 0)
            return false;
        return true;
    }

    private static bool IsPlayStationPad(Gamepad pad)
    {
        if (pad == null)
            return false;
        if (pad is DualShockGamepad)
            return true;
        var layout = pad.layout ?? "";
        var name = pad.displayName ?? "";
        return layout.IndexOf("DualSense", StringComparison.OrdinalIgnoreCase) >= 0 ||
               layout.IndexOf("DualShock", StringComparison.OrdinalIgnoreCase) >= 0 ||
               name.IndexOf("DualSense", StringComparison.OrdinalIgnoreCase) >= 0 ||
               name.IndexOf("DualShock", StringComparison.OrdinalIgnoreCase) >= 0 ||
               name.IndexOf("PlayStation", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private static bool IsSwitchProPad(Gamepad pad)
    {
        if (pad == null)
            return false;
        if (pad is SwitchProControllerHID)
            return true;
        var layout = pad.layout ?? "";
        var name = pad.displayName ?? "";
        return layout.IndexOf("SwitchPro", StringComparison.OrdinalIgnoreCase) >= 0 ||
               name.IndexOf("Switch Pro", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private static string FriendlyHidName(Gamepad pad)
    {
        if (pad is DualSenseGamepadHID || (pad.layout ?? "").IndexOf("DualSense", StringComparison.OrdinalIgnoreCase) >= 0)
            return "PS5 DualSense";
        if (pad is DualShock4GamepadHID || (pad.layout ?? "").IndexOf("DualShock4", StringComparison.OrdinalIgnoreCase) >= 0)
            return "PS4 DualShock";
        if (IsSwitchProPad(pad))
            return "Switch Pro";
        if (pad is DualShockGamepad)
            return "PlayStation Controller";
        return string.IsNullOrEmpty(pad.displayName) ? "HID Controller" : pad.displayName;
    }

    private static bool SettingWantsAutoHid(string setting, Gamepad pad)
    {
        return setting switch
        {
            "hid" => true,
            "ps5" or "ps4" or "ps" or "playstation" or "dualsense" or "ds4" or "dualshock" => IsPlayStationPad(pad),
            "switch" or "switchpro" or "pro" or "nintendo" => IsSwitchProPad(pad),
            _ => false,
        };
    }

    private static void OnDeviceChange(InputDevice device, InputDeviceChange change)
    {
        if (device == null)
            return;
        if (change == InputDeviceChange.Removed || change == InputDeviceChange.Disconnected)
        {
            _hidClaimState.Remove(device.deviceId);
            if (_hidPad != null && device.deviceId == _hidPad.deviceId)
                Release($"{FriendlyHidName(_hidPad)} disconnected");
        }
    }

    private static void OnInputEvent(InputEventPtr eventPtr, InputDevice device)
    {
        if (HidTestOff || !eventPtr.valid || device == null)
            return;
        if (!eventPtr.IsA<StateEvent>() && !eventPtr.IsA<DeltaStateEvent>())
            return;
        if (device is not Gamepad pad)
            return;
        if (P2VirtualPad.IsVirtualDevice(device))
            return;

        // Already claimed this HID gamepad for Player 2.
        if (_hidPad != null && device.deviceId == _hidPad.deviceId)
        {
            ReadHidEvent(pad, eventPtr);
            if (!_lent)
                eventPtr.handled = true;
            return;
        }

        // Only try auto-claiming via L1+R1 / L+R if P2 has no controller yet.
        if (_slot >= 0 || _hidPad != null)
            return;
        var setting = (_setting?.Value ?? "auto").Trim().ToLowerInvariant();
        if (setting != "auto")
            return;
        if (!IsHidCandidate(pad))
            return;

        _hidClaimState.TryGetValue(device.deviceId, out var track);
        if (pad.leftShoulder != null && pad.leftShoulder.ReadValueFromEvent(eventPtr, out float ls))
            track.LeftShoulder = ls >= ButtonThreshold;
        if (pad.rightShoulder != null && pad.rightShoulder.ReadValueFromEvent(eventPtr, out float rs))
            track.RightShoulder = rs >= ButtonThreshold;

        var nowBoth = track.LeftShoulder && track.RightShoulder;
        var triggered = nowBoth && !track.Both;
        track.Both = nowBoth;
        _hidClaimState[device.deviceId] = track;

        if (triggered)
        {
            // If Steam Input or DS4Windows is also exposing this same controller
            // as an XInput pad with LB+RB held right now, defer to the XInput
            // backend so HideMatchingPads disables both copies cleanly.
            if (AnyXInputHasBothShoulders())
                return;
            ClaimHid(pad, IsSwitchProPad(pad) ? "L + R pressed" : "L1 + R1 pressed");
            ReadHidEvent(pad, eventPtr);
            _previousButtons = 0xFFFF; // ignore buttons already held while claiming
            eventPtr.handled = true;
        }
    }

    private static bool AnyXInputHasBothShoulders()
    {
        if (!_available)
            return false;
        const ushort both = LB | RB;
        for (var i = 0; i < 4; i++)
        {
            if (Read(i, out var st) && (st.Pad.Buttons & both) == both)
                return true;
        }
        return false;
    }

    private static void ReadHidEvent(Gamepad pad, InputEventPtr eventPtr)
    {
        void ReadBtn(UnityEngine.InputSystem.Controls.ButtonControl control, ushort mask)
        {
            if (control == null)
                return;
            if (control.ReadValueFromEvent(eventPtr, out float v))
            {
                if (v >= ButtonThreshold)
                    _hidButtons |= mask;
                else
                    _hidButtons = (ushort)(_hidButtons & ~mask);
            }
        }

        if (pad.dpad != null)
        {
            ReadBtn(pad.dpad.up, DpadUp);
            ReadBtn(pad.dpad.down, DpadDown);
            ReadBtn(pad.dpad.left, DpadLeft);
            ReadBtn(pad.dpad.right, DpadRight);
        }
        ReadBtn(pad.startButton, Start);
        ReadBtn(pad.selectButton, View);
        ReadBtn(pad.leftStickButton, LeftStick);
        ReadBtn(pad.leftShoulder, LB);
        ReadBtn(pad.rightShoulder, RB);
        ReadBtn(pad.buttonSouth, A);
        ReadBtn(pad.buttonEast, B);
        ReadBtn(pad.buttonWest, X);
        ReadBtn(pad.buttonNorth, Y);

        if (pad.leftStick != null && pad.leftStick.ReadValueFromEvent(eventPtr, out Vector2 ls))
            _hidLeftStick = ls;
        if (pad.rightStick != null && pad.rightStick.ReadValueFromEvent(eventPtr, out Vector2 rs))
            _hidRightStick = rs;
        if (pad.leftTrigger != null && pad.leftTrigger.ReadValueFromEvent(eventPtr, out float lt))
            _hidLeftTrigger = lt;
        if (pad.rightTrigger != null && pad.rightTrigger.ReadValueFromEvent(eventPtr, out float rt))
            _hidRightTrigger = rt;
    }

    private static void ClaimHid(Gamepad pad, string why)
    {
        _hidPad = pad;
        _hidIsSwitchPro = IsSwitchProPad(pad);
        _hidButtons = 0;
        _hidLeftStick = Vector2.zero;
        _hidRightStick = Vector2.zero;
        _hidLeftTrigger = 0f;
        _hidRightTrigger = 0f;
        _connected = true;
        _lent = false;
        _claimedAt = Time.realtimeSinceStartup;
        _previousButtons = 0xFFFF;
        _pendingHidReset = true;
        _pendingHidJoin = !P2Keys.Joined;
        Plugin.Logger.LogInfo($"Player 2 HID controller: {FriendlyHidName(pad)} (#{pad.deviceId}, layout={pad.layout}) ({why})");
        LogDevices("claimed HID");
    }

    private static void SafeResetDevice(InputDevice device)
    {
        if (device == null || !device.added)
            return;
        try
        {
            InputSystem.ResetDevice(device, false);
        }
        catch (Exception exception)
        {
            Plugin.Logger.LogWarning($"Could not reset controller {device.displayName}: {exception.Message}");
        }
    }

    private static bool Read(int slot, out XInputState state)
    {
        state = default;
        if (!_available)
            return false;
        try
        {
            return GetState((uint)slot, out state) == 0;
        }
        catch (Exception exception)
        {
            _available = false;
            Plugin.Logger.LogWarning($"Controller support unavailable: {exception.Message}");
            return false;
        }
    }

    // Which controller is player 2's (XInput helper).
    private static int ChooseSlot()
    {
        var setting = (_setting?.Value ?? "auto").Trim().ToLowerInvariant();
        if (setting == "off")
            return -1;
        if (int.TryParse(setting, out var number) && number >= 1 && number <= 4)
            return Read(number - 1, out _) ? number - 1 : -1;
        int first = -1, last = -1, count = 0;
        for (var i = 0; i < 4; i++)
        {
            if (!Read(i, out _))
                continue;
            count++;
            if (first < 0)
                first = i;
            last = i;
        }
        if (count >= 2)
            return last; // player 1 keeps the first controller
        if (count == 1 && _p1Keyboard.Value)
            return first;
        return -1;
    }

    internal static void Tick()
    {
        EnsureHidHooks();

        var setting = (_setting?.Value ?? "auto").Trim().ToLowerInvariant();
        if (setting == "off")
        {
            Release("controller turned off");
            return;
        }

        // Complete any deferred HID actions on the main Update thread (outside InputSystem.onEvent).
        if (_pendingHidReset)
        {
            _pendingHidReset = false;
            SafeResetDevice(_hidPad);
        }
        if (_pendingHidJoin)
        {
            _pendingHidJoin = false;
            if (_hidPad != null && !P2Keys.Joined)
                P2Keys.JoinFromController();
        }

        // Active HID controller path (PS5 / PS4 / Switch Pro / generic HID).
        if (_hidPad != null)
        {
            if (!_hidPad.added || !_hidPad.enabled)
            {
                Release($"{FriendlyHidName(_hidPad)} removed");
                return;
            }
            _previousButtons = _connected ? _hidButtons : (ushort)0;
            _connected = true;
            return;
        }

        // No controller claimed yet: scan XInput and config-pinned HID modes.
        if (_slot < 0)
            FindSlot(setting);

        if (_hidPad != null)
        {
            _connected = true;
            return;
        }

        _previousButtons = _connected ? _state.Pad.Buttons : (ushort)0;
        _connected = _slot >= 0 && Read(_slot, out _state);
        if (_slot >= 0 && !_connected)
        {
            Release($"controller {_slot + 1} disconnected");
            return;
        }
        if (_connected)
            HideMatchingPads();
    }

    // auto: player 2 claims an XInput controller with LB+RB (handled here) or
    // a PS5/PS4/Switch Pro HID controller with L1+R1 / L+R (handled in OnInputEvent).
    // Fixed config values (1-4, hid, ps5, switch) claim directly.
    private static void FindSlot(string setting)
    {
        if (int.TryParse(setting, out var number) && number >= 1 && number <= 4)
        {
            if (Time.realtimeSinceStartup < _nextScan)
                return;
            _nextScan = Time.realtimeSinceStartup + 2f;
            if (Read(number - 1, out _))
                Claim(number - 1, "set in config");
            return;
        }

        if (setting is "hid" or "ps5" or "ps4" or "ps" or "playstation" or "dualsense" or "ds4" or "dualshock"
            or "switch" or "switchpro" or "pro" or "nintendo")
        {
            if (Time.realtimeSinceStartup < _nextScan)
                return;
            _nextScan = Time.realtimeSinceStartup + 2f;
            var pads = Gamepad.all;
            for (var i = 0; i < pads.Count; i++)
            {
                var pad = pads[i];
                if (!IsHidCandidate(pad) || !SettingWantsAutoHid(setting, pad))
                    continue;
                ClaimHid(pad, $"set in config ({setting})");
                SafeResetDevice(pad);
                if (!P2Keys.Joined)
                    P2Keys.JoinFromController();
                _pendingHidReset = false;
                _pendingHidJoin = false;
                return;
            }
            return;
        }

        for (var i = 0; i < 4; i++)
        {
            if (!Read(i, out var state))
            {
                _lastButtons[i] = 0;
                continue;
            }
            var both = (ushort)(LB | RB);
            var now = (state.Pad.Buttons & both) == both;
            var before = (_lastButtons[i] & both) == both;
            _lastButtons[i] = state.Pad.Buttons;
            if (now && !before)
            {
                Claim(i, "LB + RB pressed");
                return;
            }
        }
    }

    private static void Claim(int slot, string why)
    {
        _slot = slot;
        _claimedAt = Time.realtimeSinceStartup;
        _previousButtons = 0xFFFF; // ignore buttons already held while claiming
        Plugin.Logger.LogInfo($"Player 2 controller: number {slot + 1} ({why})");
        LogDevices("claimed");
        if (!P2Keys.Joined)
            P2Keys.JoinFromController();
    }

    // Restaurant mini-games / photo zones read "the" controller directly: while
    // player 2 plays one, hand player 2's controller to the game, then take it back.
    internal static void Lend(bool lend, string why)
    {
        if (lend == _lent)
            return;
        if (_hidPad != null)
        {
            _lent = lend;
            if (!lend)
                SafeResetDevice(_hidPad);
            Plugin.Logger.LogInfo($"Player 2 HID controller ({FriendlyHidName(_hidPad)}) {(lend ? "lent to the game" : "taken back")}: {why}");
            return;
        }
        if (_hiddenPads.Count == 0)
            return;
        _lent = lend;
        foreach (var pad in _hiddenPads)
        {
            try
            {
                if (lend)
                    InputSystem.EnableDevice(pad);
                else
                    InputSystem.DisableDevice(pad, false);
            }
            catch
            {
            }
        }
        Plugin.Logger.LogInfo($"Player 2 controller {(lend ? "lent to the game" : "taken back")}: {why}");
    }

    private static void Release(string why)
    {
        _lent = false;
        _pendingHidReset = false;
        _pendingHidJoin = false;
        if (_hidPad != null)
        {
            var pad = _hidPad;
            _hidPad = null;
            _hidIsSwitchPro = false;
            _hidButtons = 0;
            _hidLeftStick = Vector2.zero;
            _hidRightStick = Vector2.zero;
            _hidLeftTrigger = 0f;
            _hidRightTrigger = 0f;
            SafeResetDevice(pad);
            Plugin.Logger.LogInfo($"Player 2 HID controller ({FriendlyHidName(pad)}) released: {why}");
        }
        if (_slot >= 0)
            Plugin.Logger.LogInfo($"Player 2 controller released: {why}");
        _slot = -1;
        _connected = false;
        _state = default;
        foreach (var pad in _hiddenPads)
        {
            try
            {
                InputSystem.EnableDevice(pad);
            }
            catch
            {
            }
        }
        if (_hiddenPads.Count > 0)
            Plugin.Logger.LogInfo($"Gave {_hiddenPads.Count} controller(s) back to player 1");
        _hiddenPads.Clear();
    }

    // Windows can show one physical controller to the game more than once
    // (Steam Input adds a virtual copy). Whenever player 2 presses face or
    // shoulder buttons, switch off every game controller showing exactly
    // those buttons, so player 2's presses never reach player 1.
    private const ushort Watched = A | B | X | Y | LB | RB;

    private static float _nextDeviceLog;

    // Diagnostics: every device the game sees, and which ones currently show
    // player 2's stick movement.
    private static void LogDevices(string why)
    {
        try
        {
            var stick = LeftStickValue;
            var who = _hidPad != null
                ? $"HID #{_hidPad.deviceId} {FriendlyHidName(_hidPad)}"
                : $"XInput {_slot + 1}";
            var text = new System.Text.StringBuilder($"Controllers ({why}); player 2 = {who}, stick {stick}:");
            var all = InputSystem.devices;
            for (var i = 0; i < all.Count; i++)
            {
                var device = all[i];
                if (device == null)
                    continue;
                var pad = device.TryCast<Gamepad>();
                var extra = pad != null ? $" leftStick={pad.leftStick.ReadValue()}" : "";
                var caps = device.description.capabilities ?? "";
                var index = caps.IndexOf("\"userIndex\":", StringComparison.Ordinal);
                var user = index >= 0 ? caps.Substring(index + 12, 1) : "-";
                text.Append($"\n   #{device.deviceId} {device.displayName} [{device.layout}] enabled={device.enabled} userIndex={user}{extra}");
            }
            Plugin.Logger.LogInfo(text.ToString());
        }
        catch (Exception exception)
        {
            Plugin.Logger.LogWarning($"Controller list failed: {exception.Message}");
        }
    }

    private static void HideMatchingPads()
    {
        var stick = LeftStickValue;
        if (stick.magnitude > 0.6f)
        {
            if (Time.realtimeSinceStartup >= _nextDeviceLog)
            {
                _nextDeviceLog = Time.realtimeSinceStartup + 20f;
                LogDevices("player 2 moving");
            }
        }
        // Match only until player 2's controller has been found (plus a short
        // window right after claiming, for duplicate copies of it). Matching
        // later risked catching player 1 pressing the same buttons.
        if (_hiddenPads.Count > 0 && Time.realtimeSinceStartup > _claimedAt + 1.5f)
            return;
        var pressed = (ushort)(_state.Pad.Buttons & Watched);
        if (pressed == 0)
            return;
        try
        {
            var pads = Gamepad.all;
            for (var i = 0; i < pads.Count; i++)
            {
                var pad = pads[i];
                if (pad == null || !pad.enabled || P2VirtualPad.IsVirtualDevice(pad))
                    continue;
                ushort shown = 0;
                if (pad.buttonSouth.isPressed) shown |= A;
                if (pad.buttonEast.isPressed) shown |= B;
                if (pad.buttonWest.isPressed) shown |= X;
                if (pad.buttonNorth.isPressed) shown |= Y;
                if (pad.leftShoulder.isPressed) shown |= LB;
                if (pad.rightShoulder.isPressed) shown |= RB;
                if (shown != pressed)
                    continue;
                InputSystem.DisableDevice(pad, false);
                _hiddenPads.Add(pad);
                Plugin.Logger.LogInfo($"Player 2's controller hidden from player 1: {pad.displayName} ({pad.description.capabilities})");
            }
        }
        catch (Exception exception)
        {
            if (_hideLogs++ < 3)
                Plugin.Logger.LogWarning($"Could not hide player 2's controller from player 1: {exception.Message}");
        }
    }

    private static int _hideLogs;

    internal static void ShowToGame() => Release("player 2 left");

    private static ushort CurrentButtons => _hidPad != null ? _hidButtons : _state.Pad.Buttons;

    private static bool Button(ushort mask) => _connected && (CurrentButtons & mask) != 0;

    internal static bool StartPressed => _connected && (CurrentButtons & Start) != 0 && (_previousButtons & Start) == 0;

    internal static bool Down(P2Keys.Action action)
    {
        if (!_connected)
            return false;

        var nintendoSwap = _hidPad != null && _hidIsSwitchPro && (_switchProNintendoFace?.Value ?? true);
        return action switch
        {
            P2Keys.Action.Up => Button(DpadUp),
            P2Keys.Action.Down => Button(DpadDown),
            P2Keys.Action.Left => Button(DpadLeft),
            P2Keys.Action.Right => Button(DpadRight),
            P2Keys.Action.Interact => Button(nintendoSwap ? Y : X),
            P2Keys.Action.Ok => Button(nintendoSwap ? B : A),
            P2Keys.Action.Back => Button(nintendoSwap ? A : B),
            P2Keys.Action.Fire => _hidPad != null ? _hidRightTrigger > TriggerThreshold : _state.Pad.RightTrigger > 60,
            P2Keys.Action.Dash => _hidPad != null ? _hidLeftTrigger > TriggerThreshold : _state.Pad.LeftTrigger > 60,
            P2Keys.Action.ShortDash => Button(LeftStick),
            P2Keys.Action.Item => Button(nintendoSwap ? X : Y),
            P2Keys.Action.SwitchItem => Button(LB),
            P2Keys.Action.SwitchWeapon => Button(RB),
            _ => false,
        };
    }

    private static Vector2 ApplyDeadzone(Vector2 v)
    {
        var m = v.magnitude;
        if (m < Deadzone)
            return Vector2.zero;
        // Rescale so movement starts gently just outside the dead zone.
        return v / m * Mathf.Clamp01((m - Deadzone) / (1f - Deadzone));
    }

    private static Vector2 Stick(short x, short y) => ApplyDeadzone(new Vector2(x / 32767f, y / 32767f));

    internal static Vector2 LeftStickValue
    {
        get
        {
            if (!_connected)
                return Vector2.zero;
            return _hidPad != null ? ApplyDeadzone(_hidLeftStick) : Stick(_state.Pad.LeftX, _state.Pad.LeftY);
        }
    }

    internal static Vector2 RightStickValue
    {
        get
        {
            if (!_connected)
                return Vector2.zero;
            return _hidPad != null ? ApplyDeadzone(_hidRightStick) : Stick(_state.Pad.RightX, _state.Pad.RightY);
        }
    }

    // Automated QA test + mutation check for native PS5 DualSense and Nintendo Switch Pro support.
    internal static void RunAutomatedTest(Action<bool, string, string> result)
    {
        EnsureHidHooks();
        var prevSetting = _setting?.Value ?? "auto";
        var prevSwap = _switchProNintendoFace?.Value ?? true;
        var prevTestOff = HidTestOff;
        var prevHid = _hidPad;
        var prevSlot = _slot;

        DualSenseGamepadHID ds5 = null;
        SwitchProControllerHID switchPro = null;
        try
        {
            Release("automated HID test");
            if (_setting != null) _setting.Value = "auto";
            if (_switchProNintendoFace != null) _switchProNintendoFace.Value = true;
            HidTestOff = false;

            static void QueueState(Gamepad pad, Action<InputEventPtr> write)
            {
                using var buf = StateEvent.FromDefaultStateFor(pad, out var ptr, Allocator.Temp);
                write(ptr);
                InputSystem.QueueEvent(ptr);
                InputSystem.Update();
            }

            // 1. PS5 DualSense: claim via L1+R1, read Cross + R2 + left stick, verify zero leak to P1, verify Lend()
            ds5 = InputSystem.AddDevice<DualSenseGamepadHID>("Test PS5 DualSense");
            QueueState(ds5, ptr =>
            {
                ds5.leftShoulder.WriteValueIntoEvent(1f, ptr);
                ds5.rightShoulder.WriteValueIntoEvent(1f, ptr);
            });
            Tick();
            var ds5Claimed = Connected && IsHidMode && _hidPad == ds5 && ControllerLabel == "PS5 DualSense";

            QueueState(ds5, ptr =>
            {
                ds5.buttonSouth.WriteValueIntoEvent(1f, ptr); // Cross -> Ok
                ds5.rightTrigger.WriteValueIntoEvent(1f, ptr); // R2 -> Fire
                ds5.leftStick.WriteValueIntoEvent(new Vector2(0.9f, 0f), ptr);
            });
            var ds5Ok = Down(P2Keys.Action.Ok);
            var ds5Fire = Down(P2Keys.Action.Fire);
            var ds5StickX = LeftStickValue.x;
            var ds5NoLeak = !ds5.buttonSouth.isPressed && ds5.rightTrigger.ReadValue() < 0.05f && ds5.leftStick.ReadValue().magnitude < 0.1f;

            // Lend to game UI: event must now pass through to Unity InputSystem, then reset on take-back.
            Lend(true, "HID test");
            QueueState(ds5, ptr => ds5.buttonSouth.WriteValueIntoEvent(1f, ptr));
            var ds5LentPassed = ds5.buttonSouth.isPressed;
            Lend(false, "HID test");
            var ds5ResetAfterReturn = !ds5.buttonSouth.isPressed;

            var passDs5 = ds5Claimed && ds5Ok && ds5Fire && ds5StickX > 0.5f && ds5NoLeak && ds5LentPassed && ds5ResetAfterReturn;
            result(passDs5, "PS5 DualSense native HID",
                $"claimed={ds5Claimed} ok={ds5Ok} fire={ds5Fire} stickX={ds5StickX:F2} noLeak={ds5NoLeak} lent={ds5LentPassed} reset={ds5ResetAfterReturn}");

            Release("switch test");
            InputSystem.RemoveDevice(ds5);
            ds5 = null;

            // 2. Switch Pro: claim via L+R, verify Nintendo A/B/X/Y swap + ZR + zero leak to P1
            switchPro = InputSystem.AddDevice<SwitchProControllerHID>("Test Switch Pro");
            QueueState(switchPro, ptr =>
            {
                switchPro.leftShoulder.WriteValueIntoEvent(1f, ptr);
                switchPro.rightShoulder.WriteValueIntoEvent(1f, ptr);
            });
            Tick();
            var swClaimed = Connected && IsHidMode && _hidPad == switchPro && ControllerLabel == "Switch Pro";

            QueueState(switchPro, ptr =>
            {
                switchPro.buttonEast.WriteValueIntoEvent(1f, ptr); // Physical A -> Ok
                switchPro.buttonNorth.WriteValueIntoEvent(1f, ptr); // Physical X -> Interact
                switchPro.rightTrigger.WriteValueIntoEvent(1f, ptr); // ZR -> Fire
            });
            var swAisOk = Down(P2Keys.Action.Ok) && !Down(P2Keys.Action.Back);
            var swXisInteract = Down(P2Keys.Action.Interact) && !Down(P2Keys.Action.Item);
            var swFire = Down(P2Keys.Action.Fire);
            var swNoLeak = !switchPro.buttonEast.isPressed && !switchPro.buttonNorth.isPressed && switchPro.rightTrigger.ReadValue() < 0.05f;

            QueueState(switchPro, ptr =>
            {
                switchPro.buttonSouth.WriteValueIntoEvent(1f, ptr); // Physical B -> Back
            });
            var swBisBack = Down(P2Keys.Action.Back) && !Down(P2Keys.Action.Ok);

            var passSw = swClaimed && swAisOk && swBisBack && swXisInteract && swFire && swNoLeak;
            result(passSw, "Switch Pro native HID",
                $"claimed={swClaimed} A=Ok({swAisOk}) B=Back({swBisBack}) X=Interact({swXisInteract}) ZR=Fire({swFire}) noLeak={swNoLeak}");

            Release("mutation test");
            InputSystem.RemoveDevice(switchPro);
            switchPro = null;

            // 3. Mutation check: disable HID interception -> DualSense must NOT be claimed and L1+R1 MUST leak to P1.
            HidTestOff = true;
            ds5 = InputSystem.AddDevice<DualSenseGamepadHID>("Test PS5 Mutation");
            QueueState(ds5, ptr =>
            {
                ds5.leftShoulder.WriteValueIntoEvent(1f, ptr);
                ds5.rightShoulder.WriteValueIntoEvent(1f, ptr);
            });
            var mutNotClaimed = !Connected && !IsHidMode;
            var mutLeakedToP1 = ds5.leftShoulder.isPressed && ds5.rightShoulder.isPressed;
            result(mutNotClaimed && mutLeakedToP1, "HID controller mutation check",
                $"with interception disabled: p2Claimed={!mutNotClaimed}, leakedToP1={mutLeakedToP1}");
        }
        catch (Exception exception)
        {
            result(false, "PS5 / Switch Pro HID test", $"exception: {exception.Message}");
        }
        finally
        {
            HidTestOff = prevTestOff;
            Release("HID test cleanup");
            if (ds5 != null && ds5.added) InputSystem.RemoveDevice(ds5);
            if (switchPro != null && switchPro.added) InputSystem.RemoveDevice(switchPro);
            if (_setting != null) _setting.Value = prevSetting;
            if (_switchProNintendoFace != null) _switchProNintendoFace.Value = prevSwap;
            if (prevHid != null && prevHid.added)
                ClaimHid(prevHid, "restored after test");
            else if (prevSlot >= 0)
                _slot = prevSlot;
        }
    }
}
