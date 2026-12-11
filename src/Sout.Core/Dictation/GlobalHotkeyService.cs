using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Channels;

namespace Sout.Core.Dictation;

public interface IGlobalHotkeyService : IDisposable
{
    event Action? DictationKeyDown;
    event Action? DictationKeyUp;
    event Action? DictationChordDetected;
    event Action? ToggleDictationTriggered;
    event Action? EditModeKeyDown;
    event Action? EditModeKeyUp;
    event Action? PasteLastTranscriptTriggered;
    event Action? CancelKeyPressed;

    HotkeyBindings Bindings { get; set; }
    bool IsCancelShortcutEnabled { get; set; }
    void Start();
    void Stop();
}

/// <summary>
/// Native Win32 low-level keyboard hook (WH_KEYBOARD_LL) providing system-wide hold-to-talk,
/// double-tap hands-free, chord detection, dynamic Esc cancel, Edit Mode, and Paste Last Transcript.
/// </summary>
public sealed class Win32GlobalHotkeyService : IGlobalHotkeyService
{
    private const int WH_KEYBOARD_LL = 13;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_KEYUP = 0x0101;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int WM_SYSKEYUP = 0x0105;

    private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    private enum HotkeySignal
    {
        DictationKeyDown,
        DictationKeyUp,
        DictationChordDetected,
        ToggleDictationTriggered,
        EditModeKeyDown,
        EditModeKeyUp,
        PasteLastTranscriptTriggered,
        CancelKeyPressed
    }

    private LowLevelKeyboardProc? _proc;
    private IntPtr _hookId = IntPtr.Zero;
    private Channel<HotkeySignal>? _dispatchChannel;
    private Thread? _dispatchThread;
    private bool _dictationHeld;
    private bool _toggleDictationHeld;
    private bool _editModeHeld;
    private bool _pasteLastArmed;
    private volatile bool _cancelEnabled;
    private volatile bool _cancelDisarmedByOtherInput;

    public event Action? DictationKeyDown;
    public event Action? DictationKeyUp;
    public event Action? DictationChordDetected;
    public event Action? ToggleDictationTriggered;
    public event Action? EditModeKeyDown;
    public event Action? EditModeKeyUp;
    public event Action? PasteLastTranscriptTriggered;
    public event Action? CancelKeyPressed;

    public HotkeyBindings Bindings { get; set; } = HotkeyBindings.CreateDefault();

    public bool IsCancelShortcutEnabled
    {
        get => _cancelEnabled;
        set
        {
            _cancelEnabled = value;
            if (value) _cancelDisarmedByOtherInput = false;
        }
    }

    public void Start()
    {
        if (_hookId != IntPtr.Zero) return;

        var channel = Channel.CreateUnbounded<HotkeySignal>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = true
        });
        _dispatchChannel = channel;
        _dispatchThread = new Thread(() => DispatchLoop(channel))
        {
            IsBackground = true,
            Name = "Sout.HotkeyDispatcher"
        };
        _dispatchThread.Start();

        _proc = HookCallback;
        using var curProcess = Process.GetCurrentProcess();
        using var curModule = curProcess.MainModule;
        _hookId = SetWindowsHookEx(WH_KEYBOARD_LL, _proc, GetModuleHandle(curModule?.ModuleName), 0);
    }

    public void Stop()
    {
        if (_hookId != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_hookId);
            _hookId = IntPtr.Zero;
        }
        if (_dispatchChannel is not null)
        {
            _dispatchChannel.Writer.TryComplete();
            _dispatchChannel = null;
        }
        _dispatchThread = null;
    }

    private void DispatchLoop(Channel<HotkeySignal> channel)
    {
        var reader = channel.Reader;
        while (reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult())
        {
            while (reader.TryRead(out var signal))
            {
                try
                {
                    switch (signal)
                    {
                        case HotkeySignal.DictationKeyDown: DictationKeyDown?.Invoke(); break;
                        case HotkeySignal.DictationKeyUp: DictationKeyUp?.Invoke(); break;
                        case HotkeySignal.DictationChordDetected: DictationChordDetected?.Invoke(); break;
                        case HotkeySignal.ToggleDictationTriggered: ToggleDictationTriggered?.Invoke(); break;
                        case HotkeySignal.EditModeKeyDown: EditModeKeyDown?.Invoke(); break;
                        case HotkeySignal.EditModeKeyUp: EditModeKeyUp?.Invoke(); break;
                        case HotkeySignal.PasteLastTranscriptTriggered: PasteLastTranscriptTriggered?.Invoke(); break;
                        case HotkeySignal.CancelKeyPressed: CancelKeyPressed?.Invoke(); break;
                    }
                }
                catch { }
            }
        }
    }

    private void PostSignal(HotkeySignal signal) => _dispatchChannel?.Writer.TryWrite(signal);

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            int msg = wParam.ToInt32();
            bool isKeyDown = msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN;
            bool isKeyUp = msg == WM_KEYUP || msg == WM_SYSKEYUP;

            if (isKeyDown || isKeyUp)
            {
                var info = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
                // Ignore injected synthetic events (e.g. our own Ctrl+V / Ctrl+C / Return)
                bool isInjected = (info.flags & 0x10) != 0;
                if (!isInjected)
                {
                    int vk = (int)info.vkCode;
                    if (isKeyDown)
                    {
                        if (HandleKeyDown(vk))
                        {
                            return (IntPtr)1; // Swallow Esc when canceling dictation
                        }
                    }
                    else
                    {
                        HandleKeyUp(vk);
                    }
                }
            }
        }
        return CallNextHookEx(_hookId, nCode, wParam, lParam);
    }

    private bool HandleKeyDown(int vk)
    {
        var bindings = Bindings;

        // Fast-path: only query GetAsyncKeyState if vk could actually match a bound shortcut
        bool isRelevantVk =
            (_cancelEnabled && vk == HotkeyConfiguration.VkEscape) ||
            vk == bindings.Dictation.VirtualKeyCode ||
            (bindings.ToggleDictation is not null && vk == bindings.ToggleDictation.VirtualKeyCode) ||
            (bindings.EditMode is not null && vk == bindings.EditMode.VirtualKeyCode) ||
            vk == bindings.PasteLastTranscript.VirtualKeyCode;

        if (!isRelevantVk)
        {
            if (_dictationHeld)
            {
                PostSignal(HotkeySignal.DictationChordDetected);
            }
            if (_cancelEnabled && vk != HotkeyConfiguration.VkEscape)
            {
                _cancelDisarmedByOtherInput = true;
            }
            return false;
        }

        var mods = CurrentModifiersExcluding(vk);

        // 1. Dynamic Esc cancel while recording
        if (_cancelEnabled && !_cancelDisarmedByOtherInput && vk == HotkeyConfiguration.VkEscape && mods == HotkeyModifiers.None)
        {
            _cancelEnabled = false;
            PostSignal(HotkeySignal.CancelKeyPressed);
            return true;
        }

        // 2. Dictation hotkey
        if (MatchesBinding(vk, mods, bindings.Dictation))
        {
            if (!_dictationHeld)
            {
                _dictationHeld = true;
                PostSignal(HotkeySignal.DictationKeyDown);
            }
            return false;
        }

        // Chord detection: another key pressed while dictation hotkey is held
        if (_dictationHeld && vk != bindings.Dictation.VirtualKeyCode)
        {
            PostSignal(HotkeySignal.DictationChordDetected);
        }

        // 2b. Toggle Dictation hotkey (press once to start, press again to stop)
        if (bindings.ToggleDictation is not null && MatchesBinding(vk, mods, bindings.ToggleDictation))
        {
            if (!_toggleDictationHeld)
            {
                _toggleDictationHeld = true;
                PostSignal(HotkeySignal.ToggleDictationTriggered);
            }
            return false;
        }

        // 3. Edit Mode hotkey
        if (bindings.EditMode is not null && MatchesBinding(vk, mods, bindings.EditMode))
        {
            if (!_editModeHeld)
            {
                _editModeHeld = true;
                PostSignal(HotkeySignal.EditModeKeyDown);
            }
            return false;
        }

        // 4. Paste Last Transcript (arm on down, fire on up so held modifiers don't clash with Ctrl+V)
        if (MatchesBinding(vk, mods, bindings.PasteLastTranscript))
        {
            _pasteLastArmed = true;
            return false;
        }

        // Another unrelated key pressed during recording disarms Esc cancel so user can dismiss dialogs in other apps
        if (_cancelEnabled && vk != HotkeyConfiguration.VkEscape)
        {
            _cancelDisarmedByOtherInput = true;
        }

        return false;
    }

    private void HandleKeyUp(int vk)
    {
        var bindings = Bindings;

        if (_dictationHeld && vk == bindings.Dictation.VirtualKeyCode)
        {
            _dictationHeld = false;
            PostSignal(HotkeySignal.DictationKeyUp);
        }

        if (_toggleDictationHeld && bindings.ToggleDictation is not null && vk == bindings.ToggleDictation.VirtualKeyCode)
        {
            _toggleDictationHeld = false;
        }

        if (_editModeHeld && bindings.EditMode is not null && vk == bindings.EditMode.VirtualKeyCode)
        {
            _editModeHeld = false;
            PostSignal(HotkeySignal.EditModeKeyUp);
        }

        if (_pasteLastArmed && vk == bindings.PasteLastTranscript.VirtualKeyCode)
        {
            _pasteLastArmed = false;
            PostSignal(HotkeySignal.PasteLastTranscriptTriggered);
        }
    }

    private static bool MatchesBinding(int vk, HotkeyModifiers activeMods, HotkeyConfiguration target)
    {
        if (vk != target.VirtualKeyCode) return false;
        if (target.IsSingleModifierKey) return activeMods == HotkeyModifiers.None;
        return activeMods == target.Modifiers;
    }

    private static HotkeyModifiers CurrentModifiersExcluding(int currentVk)
    {
        var mods = HotkeyModifiers.None;
        bool IsDown(int k) => k != currentVk && (GetAsyncKeyState(k) & 0x8000) != 0;

        if (IsDown(HotkeyConfiguration.VkLControl) || IsDown(HotkeyConfiguration.VkRControl)) mods |= HotkeyModifiers.Ctrl;
        if (IsDown(HotkeyConfiguration.VkLMenu) || IsDown(HotkeyConfiguration.VkRMenu)) mods |= HotkeyModifiers.Alt;
        if (IsDown(HotkeyConfiguration.VkLShift) || IsDown(HotkeyConfiguration.VkRShift)) mods |= HotkeyModifiers.Shift;
        if (IsDown(HotkeyConfiguration.VkLWin) || IsDown(HotkeyConfiguration.VkRWin)) mods |= HotkeyModifiers.Win;
        return mods;
    }

    public void Dispose() => Stop();
}
