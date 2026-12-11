using System;
using System.Collections.Generic;
using System.Text;

namespace Sout.Core.Dictation;

[Flags]
public enum HotkeyModifiers
{
    None = 0,
    Ctrl = 1,
    Alt = 2,
    Shift = 4,
    Win = 8
}

/// <summary>
/// Represents a Windows virtual-key shortcut (either a single hold key like Right Alt / Right Ctrl or a modifier+key combo).
/// </summary>
public sealed record HotkeyConfiguration(int VirtualKeyCode, HotkeyModifiers Modifiers = HotkeyModifiers.None)
{
    // Windows default: Right Alt (VK_RMENU = 0xA5) for instant one-key hold-to-talk / double-tap hands-free!
    public const int VkRMenu = 0xA5;
    public const int VkLMenu = 0xA4;
    public const int VkRControl = 0xA3;
    public const int VkLControl = 0xA2;
    public const int VkRShift = 0xA1;
    public const int VkLShift = 0xA0;
    public const int VkLWin = 0x5B;
    public const int VkRWin = 0x5C;
    public const int VkEscape = 0x1B;
    public const int VkSpace = 0x20;
    public const int VkV = 0x56;
    public const int VkE = 0x45;

    public static HotkeyConfiguration DefaultDictation => new(VkRMenu, HotkeyModifiers.None);
    public static HotkeyConfiguration DefaultPasteLast => new(VkV, HotkeyModifiers.Ctrl | HotkeyModifiers.Alt);

    public bool IsSingleModifierKey =>
        Modifiers == HotkeyModifiers.None &&
        VirtualKeyCode is VkRMenu or VkLMenu or VkRControl or VkLControl or VkRShift or VkLShift or VkLWin or VkRWin;

    public string DisplayString
    {
        get
        {
            var parts = new List<string>();
            if (Modifiers.HasFlag(HotkeyModifiers.Ctrl)) parts.Add("Ctrl");
            if (Modifiers.HasFlag(HotkeyModifiers.Alt)) parts.Add("Alt");
            if (Modifiers.HasFlag(HotkeyModifiers.Shift)) parts.Add("Shift");
            if (Modifiers.HasFlag(HotkeyModifiers.Win)) parts.Add("Win");
            parts.Add(FormatVirtualKey(VirtualKeyCode));
            return string.Join(" + ", parts);
        }
    }

    public static string FormatVirtualKey(int vk) => vk switch
    {
        VkRMenu => "Right Alt",
        VkLMenu => "Left Alt",
        VkRControl => "Right Ctrl",
        VkLControl => "Left Ctrl",
        VkRShift => "Right Shift",
        VkLShift => "Left Shift",
        VkLWin => "Left Win",
        VkRWin => "Right Win",
        VkSpace => "Space",
        VkEscape => "Esc",
        0x14 => "Caps Lock",
        0x70 => "F1", 0x71 => "F2", 0x72 => "F3", 0x73 => "F4",
        0x74 => "F5", 0x75 => "F6", 0x76 => "F7", 0x77 => "F8",
        0x78 => "F9", 0x79 => "F10", 0x7A => "F11", 0x7B => "F12",
        >= 0x30 and <= 0x39 => ((char)vk).ToString(),
        >= 0x41 and <= 0x5A => ((char)vk).ToString(),
        _ => $"Key 0x{vk:X2}"
    };
}

public sealed class HotkeyBindings
{
    public HotkeyConfiguration Dictation { get; set; } = HotkeyConfiguration.DefaultDictation;
    public HotkeyConfiguration? ToggleDictation { get; set; } = null;
    public HotkeyConfiguration PasteLastTranscript { get; set; } = HotkeyConfiguration.DefaultPasteLast;
    public HotkeyConfiguration? EditMode { get; set; } = null;

    public static HotkeyBindings CreateDefault() => new();

    public bool TrySetDictation(HotkeyConfiguration next, out string? error)
    {
        if (next == PasteLastTranscript)
        {
            error = "Push-to-talk shortcut cannot match Paste Last Transcript.";
            return false;
        }
        Dictation = next;
        if (ToggleDictation == next) ToggleDictation = null;
        if (EditMode == next) EditMode = null;
        error = null;
        return true;
    }

    public bool TrySetToggleDictation(HotkeyConfiguration? next, out string? error)
    {
        if (next is not null && (next == Dictation || next == PasteLastTranscript || next == EditMode))
        {
            error = "Toggle dictation shortcut collides with another binding.";
            return false;
        }
        ToggleDictation = next;
        error = null;
        return true;
    }

    public bool TrySetPasteLast(HotkeyConfiguration next, out string? error)
    {
        if (next.Modifiers == HotkeyModifiers.None)
        {
            error = "Paste Last Transcript requires at least one modifier key (Ctrl, Alt, Shift, or Win).";
            return false;
        }
        if (next == Dictation || next == ToggleDictation || next == EditMode)
        {
            error = "Shortcut collides with another binding.";
            return false;
        }
        PasteLastTranscript = next;
        error = null;
        return true;
    }

    public bool TrySetEditMode(HotkeyConfiguration? next, out string? error)
    {
        if (next is not null && (next == Dictation || next == ToggleDictation || next == PasteLastTranscript))
        {
            error = "Edit Mode shortcut collides with another binding.";
            return false;
        }
        EditMode = next;
        error = null;
        return true;
    }
}

public enum GestureReleaseAction
{
    None,
    Finish,
    WaitForSecondTap,
    LockHandsFree,
    Discard
}

/// <summary>
/// Exact port of Sout's DictationShortcutGesture:
/// - Recording begins immediately on first press (zero lost audio).
/// - Hold >= 0.3s and release -> Finish (transcribe & paste).
/// - Tap < 0.3s and release -> WaitForSecondTap (0.3s window).
///   - Second tap within 0.3s (and release < 0.3s) -> LockHandsFree.
///   - No second tap within 0.3s -> Discard silently.
/// - While locked hands-free, next press + release -> Finish.
/// - Chord (another key pressed while hotkey held) -> Discard.
/// </summary>
public sealed class DictationShortcutGesture
{
    public const double TapIntervalSeconds = 0.3;

    private DateTime? _pressStartedAt;
    private DateTime? _firstTapReleasedAt;
    private bool _isChord;
    private bool _isLocked;
    private bool _isPressActive;

    public bool IsLocked => _isLocked;
    public bool IsWaitingForSecondTap => _firstTapReleasedAt.HasValue;

    public void Reset()
    {
        _pressStartedAt = null;
        _firstTapReleasedAt = null;
        _isChord = false;
        _isLocked = false;
        _isPressActive = false;
    }

    public bool OnKeyDown(DateTime nowUtc, out bool shouldStartRecording)
    {
        shouldStartRecording = false;
        if (_isPressActive) return false;

        _isPressActive = true;
        _pressStartedAt = nowUtc;
        _isChord = false;

        if (_isLocked)
        {
            // Next press while locked will finish on release.
            return true;
        }

        if (_firstTapReleasedAt.HasValue && (nowUtc - _firstTapReleasedAt.Value).TotalSeconds <= TapIntervalSeconds)
        {
            // Second tap arrived in time; recording is already running!
            return true;
        }

        _firstTapReleasedAt = null;
        shouldStartRecording = true;
        return true;
    }

    public void OnChordKeyPressed()
    {
        if (_isPressActive) _isChord = true;
    }

    public GestureReleaseAction OnKeyUp(DateTime nowUtc)
    {
        if (!_isPressActive) return GestureReleaseAction.None;
        _isPressActive = false;

        var heldSeconds = _pressStartedAt.HasValue ? (nowUtc - _pressStartedAt.Value).TotalSeconds : 0.0;
        _pressStartedAt = null;

        if (_isChord)
        {
            _isChord = false;
            if (_isLocked) return GestureReleaseAction.None;
            _firstTapReleasedAt = null;
            return GestureReleaseAction.Discard;
        }

        if (_isLocked)
        {
            _isLocked = false;
            _firstTapReleasedAt = null;
            return GestureReleaseAction.Finish;
        }

        if (_firstTapReleasedAt.HasValue)
        {
            _firstTapReleasedAt = null;
            if (heldSeconds < TapIntervalSeconds)
            {
                _isLocked = true;
                return GestureReleaseAction.LockHandsFree;
            }
            return GestureReleaseAction.Finish;
        }

        if (heldSeconds >= TapIntervalSeconds)
        {
            return GestureReleaseAction.Finish;
        }

        _firstTapReleasedAt = nowUtc;
        return GestureReleaseAction.WaitForSecondTap;
    }

    public bool CheckSecondTapExpired(DateTime nowUtc)
    {
        if (_firstTapReleasedAt.HasValue && !_isPressActive &&
            (nowUtc - _firstTapReleasedAt.Value).TotalSeconds >= TapIntervalSeconds)
        {
            _firstTapReleasedAt = null;
            return true;
        }
        return false;
    }
}
