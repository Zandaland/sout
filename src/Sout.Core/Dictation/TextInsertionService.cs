using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Sout.Core.Dictation;

public sealed record ForegroundAppInfo(
    string ProcessName,
    string DisplayName,
    IntPtr WindowHandle,
    string? WindowTitle = null);

public sealed record CaretContext(char? PreviousChar, char? NextChar, string? SurroundingText = null);

public enum PasteStrategy
{
    CtrlV,
    CtrlShiftV,
    DirectUnicode,
    ElevatedBlocked
}

public interface ITextInsertionService
{
    ForegroundAppInfo? CaptureForegroundApp();
    Task<bool> InsertTextAsync(string text, bool autoSubmit, CancellationToken cancellationToken = default);
    Task<string?> CaptureSelectedTextAsync(CancellationToken cancellationToken = default);
    void CopyToClipboard(string text);
    (char? PreviousChar, char? NextChar) TryReadCaretNeighbors() => (null, null);
    CaretContext TryReadCaretContext()
    {
        var (prev, next) = TryReadCaretNeighbors();
        return new CaretContext(prev, next, null);
    }
    string? LastBlockedReason => null;
    Task<bool> SendCommandShortcutAsync(string commandName, CancellationToken cancellationToken = default) => Task.FromResult(false);
}

/// <summary>
/// Port of Sout's DictationInsertionTextFormatter: adjusts spacing & leading capitalization around the caret.
/// </summary>
public static class DictationInsertionTextFormatter
{
    public static string FormatForInsertion(string text, char? previousChar = null, char? nextChar = null)
    {
        if (string.IsNullOrEmpty(text)) return text;
        var result = text;

        // If inserting mid-sentence after a word character, lowercase the first word unless acronym / mixed-case / "I"
        if (previousChar is char prev && (char.IsLetterOrDigit(prev) || prev is ',' or ';' or ':'))
        {
            result = LowercaseFirstWordIfAppropriate(result);
        }

        // If followed by a word character, strip a single trailing period
        if (nextChar is char next && char.IsLetterOrDigit(next) && result.EndsWith('.') && !result.EndsWith(".."))
        {
            result = result[..^1];
        }

        // Add leading space when previous char is word-like or closing punctuation
        if (previousChar is char p && !char.IsWhiteSpace(p) && p is not ('(' or '[' or '{' or '"' or '\'' or '/' or '\n' or '\r'))
        {
            if (!char.IsWhiteSpace(result[0]) && result[0] is not ('.' or ',' or '!' or '?' or ';' or ':' or ')' or ']'))
            {
                result = " " + result;
            }
        }

        // Add trailing space when next char is word-like
        if (nextChar is char n && char.IsLetterOrDigit(n) && !char.IsWhiteSpace(result[^1]))
        {
            result += " ";
        }

        return result;
    }

    private static string LowercaseFirstWordIfAppropriate(string text)
    {
        if (string.IsNullOrEmpty(text) || !char.IsUpper(text[0])) return text;

        int end = 0;
        while (end < text.Length && char.IsLetter(text[end])) end++;
        if (end <= 1) return text; // Keep single-letter "I"

        var firstWord = text[..end];
        // Keep acronyms (e.g., "API") or interior uppercase (e.g., "iPhone", "MacBook")
        for (int i = 1; i < firstWord.Length; i++)
        {
            if (char.IsUpper(firstWord[i])) return text;
        }

        return char.ToLowerInvariant(text[0]) + text[1..];
    }
}

/// <summary>
/// Native Win32 text insertion: preserves clipboard, pastes via SendInput (Ctrl+V), restores clipboard after 450ms,
/// and optionally sends Return after 120ms. Also supports Edit Mode Ctrl+C selection capture.
/// </summary>
public sealed class Win32TextInsertionService : ITextInsertionService
{
    private const int ClipboardRestoreDelayMs = 450;
    private const int AutoSubmitDelayMs = 120;

    private const uint INPUT_KEYBOARD = 1;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint KEYEVENTF_UNICODE = 0x0004;
    private const ushort VK_CONTROL = 0x11;
    private const ushort VK_LCONTROL = 0xA2;
    private const ushort VK_MENU = 0x12;
    private const ushort VK_LMENU = 0xA4;
    private const ushort VK_RMENU = 0xA5;
    private const ushort VK_C = 0x43;
    private const ushort VK_V = 0x56;
    private const ushort VK_Z = 0x5A;
    private const ushort VK_A = 0x41;
    private const ushort VK_LSHIFT = 0xA0;
    private const ushort VK_RETURN = 0x0D;
    private const uint EM_GETSEL = 0x00B0;
    private const uint WM_GETTEXT = 0x000D;
    private const uint WM_GETTEXTLENGTH = 0x000E;
    private const uint SMTO_ABORTIFHUNG = 0x0002;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const uint TOKEN_QUERY = 0x0008;
    private const int TokenElevation = 20;
    private const int UnicodeChunkSize = 64;

    private static readonly System.Collections.Generic.HashSet<string> CtrlShiftVTerminals = new(StringComparer.OrdinalIgnoreCase)
    {
        "WindowsTerminal", "wt", "mintty", "alacritty", "wezterm-gui", "kitty", "ConEmu64", "ConEmu", "Hyper", "Tabby"
    };

    private static readonly System.Collections.Generic.HashSet<string> DirectUnicodeTerminals = new(StringComparer.OrdinalIgnoreCase)
    {
        "cmd", "powershell", "pwsh", "putty"
    };

    private static readonly Lazy<bool> CurrentProcessElevated = new(() => IsProcessElevated((uint)Environment.ProcessId));

    private readonly object _restoreLock = new();
    private long _insertionGeneration;
    private CancellationTokenSource? _pendingRestoreCts;
    private ClipboardSnapshot? _stashedOriginalSnapshot;
    private string? _lastInsertedText;
    public string? LastBlockedReason { get; private set; }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr ProcessHandle, uint DesiredAccess, out IntPtr TokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(
        IntPtr TokenHandle, int TokenInformationClass, out int TokenInformation, int TokenInformationLength, out int ReturnLength);

    public static PasteStrategy ResolvePasteStrategy(string? processName, bool isForegroundElevated, bool isCurrentProcessElevated)
    {
        if (isForegroundElevated && !isCurrentProcessElevated)
            return PasteStrategy.ElevatedBlocked;

        if (!string.IsNullOrWhiteSpace(processName))
        {
            var clean = processName.Trim();
            if (clean.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                clean = clean[..^4];
            if (CtrlShiftVTerminals.Contains(clean))
                return PasteStrategy.CtrlShiftV;
            if (DirectUnicodeTerminals.Contains(clean))
                return PasteStrategy.DirectUnicode;
        }

        return PasteStrategy.CtrlV;
    }

    private static bool IsProcessElevated(uint pid)
    {
        if (pid == 0) return false;
        IntPtr hProc = IntPtr.Zero;
        IntPtr hToken = IntPtr.Zero;
        try
        {
            hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (hProc == IntPtr.Zero) return false;
            if (!OpenProcessToken(hProc, TOKEN_QUERY, out hToken)) return false;
            if (!GetTokenInformation(hToken, TokenElevation, out int elevated, sizeof(int), out _)) return false;
            return elevated != 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (hToken != IntPtr.Zero) CloseHandle(hToken);
            if (hProc != IntPtr.Zero) CloseHandle(hProc);
        }
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, System.Text.StringBuilder text, int count);

    [DllImport("user32.dll")]
    private static extern int GetWindowTextLength(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern bool GetGUIThreadInfo(uint idThread, ref GUITHREADINFO lpgui);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageTimeout(
        IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam,
        uint fuFlags, uint uTimeout, out IntPtr lpdwResult);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageTimeout(
        IntPtr hWnd, uint msg, IntPtr wParam, System.Text.StringBuilder lParam,
        uint fuFlags, uint uTimeout, out IntPtr lpdwResult);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct GUITHREADINFO
    {
        public int cbSize;
        public int flags;
        public IntPtr hwndActive;
        public IntPtr hwndFocus;
        public IntPtr hwndCapture;
        public IntPtr hwndMenuOwner;
        public IntPtr hwndMoveSize;
        public IntPtr hwndCaret;
        public RECT rcCaret;
    }

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKey(uint uCode, uint uMapType);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [StructLayout(LayoutKind.Sequential)]
    internal struct INPUT
    {
        public uint type;
        public InputUnion u;
    }

    // Must include MOUSEINPUT so Marshal.SizeOf<INPUT>() is 40 bytes on x64 (28 on x86);
    // otherwise Win32 SendInput rejects the call with ERROR_INVALID_PARAMETER.
    [StructLayout(LayoutKind.Explicit)]
    internal struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
        [FieldOffset(0)] public HARDWAREINPUT hi;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct HARDWAREINPUT
    {
        public uint uMsg;
        public ushort wParamL;
        public ushort wParamH;
    }

    public static int NativeInputStructSize => Marshal.SizeOf<INPUT>();

    private static string? ReadWindowTitle(IntPtr hwnd)
    {
        try
        {
            int length = GetWindowTextLength(hwnd);
            if (length <= 0) return null;
            var sb = new System.Text.StringBuilder(length + 1);
            int copied = GetWindowText(hwnd, sb, sb.Capacity);
            return copied > 0 ? sb.ToString(0, copied) : null;
        }
        catch
        {
            return null;
        }
    }

    public ForegroundAppInfo? CaptureForegroundApp()
    {
        try
        {
            var hwnd = GetForegroundWindow();
            if (hwnd == IntPtr.Zero) return null;
            _ = GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0) return null;
            using var proc = Process.GetProcessById((int)pid);
            var procName = proc.ProcessName;
            string displayName = procName;
            try
            {
                var desc = proc.MainModule?.FileVersionInfo.FileDescription;
                if (!string.IsNullOrWhiteSpace(desc)) displayName = desc.Trim();
            }
            catch { }
            return new ForegroundAppInfo(procName, displayName, hwnd, ReadWindowTitle(hwnd));
        }
        catch
        {
            return null;
        }
    }

    public void CopyToClipboard(string text)
    {
        Interlocked.Increment(ref _insertionGeneration);
        CancelPendingRestore(discardStashedSnapshot: true);
        RunOnSta(() => Clipboard.SetText(text));
    }

    public (char? PreviousChar, char? NextChar) TryReadCaretNeighbors()
    {
        var ctx = TryReadCaretContext();
        return (ctx.PreviousChar, ctx.NextChar);
    }

    public CaretContext TryReadCaretContext()
    {
        try
        {
            var fg = GetForegroundWindow();
            if (fg == IntPtr.Zero) return new CaretContext(null, null, null);
            uint tid = GetWindowThreadProcessId(fg, out _);
            if (tid == 0) return new CaretContext(null, null, null);

            var gui = new GUITHREADINFO { cbSize = Marshal.SizeOf<GUITHREADINFO>() };
            if (!GetGUIThreadInfo(tid, ref gui) || gui.hwndFocus == IntPtr.Zero)
                return new CaretContext(null, null, null);

            var focusHwnd = gui.hwndFocus;
            if (SendMessageTimeout(focusHwnd, WM_GETTEXTLENGTH, IntPtr.Zero, IntPtr.Zero, SMTO_ABORTIFHUNG, 35, out var lenPtr) == IntPtr.Zero)
                return new CaretContext(null, null, null);

            int textLen = lenPtr.ToInt32();
            if (textLen <= 0 || textLen > 65_536) return new CaretContext(null, null, null);

            if (SendMessageTimeout(focusHwnd, EM_GETSEL, IntPtr.Zero, IntPtr.Zero, SMTO_ABORTIFHUNG, 35, out var selPtr) == IntPtr.Zero)
                return new CaretContext(null, null, null);

            long sel = selPtr.ToInt64();
            int start = (int)(sel & 0xFFFF);
            int end = (int)((sel >> 16) & 0xFFFF);
            if (start < 0 || end < start || end > textLen) return new CaretContext(null, null, null);

            var sb = new System.Text.StringBuilder(textLen + 1);
            if (SendMessageTimeout(focusHwnd, WM_GETTEXT, (IntPtr)(textLen + 1), sb, SMTO_ABORTIFHUNG, 40, out _) == IntPtr.Zero)
                return new CaretContext(null, null, null);

            if (sb.Length == 0) return new CaretContext(null, null, null);
            char? prev = start > 0 && start - 1 < sb.Length ? sb[start - 1] : null;
            char? next = end < sb.Length ? sb[end] : null;

            // Capture up to ~150 chars around the caret for optional Magic Format context
            int ctxStart = Math.Max(0, start - 100);
            int ctxEnd = Math.Min(sb.Length, end + 50);
            string? surrounding = ctxEnd > ctxStart ? sb.ToString(ctxStart, ctxEnd - ctxStart) : null;
            return new CaretContext(prev, next, surrounding);
        }
        catch
        {
            return new CaretContext(null, null, null);
        }
    }

    public async Task<bool> SendCommandShortcutAsync(string commandName, CancellationToken cancellationToken = default)
    {
        ReleaseLingeringAltKeys();
        return commandName.ToLowerInvariant() switch
        {
            "undo" => await SendCtrlComboAsync(VK_Z, cancellationToken),
            "select_all" => await SendCtrlComboAsync(VK_A, cancellationToken),
            "enter" => SendReturnKey(),
            _ => false
        };
    }

    private static bool SendReturnKey()
    {
        SendKey(VK_RETURN);
        return true;
    }

    public Settings.TextInsertionMode Mode { get; set; } = Settings.TextInsertionMode.ClipboardPaste;
    public int RestoreDelayMs { get; set; } = ClipboardRestoreDelayMs;

    private ClipboardSnapshot? CancelPendingRestore(bool discardStashedSnapshot)
    {
        lock (_restoreLock)
        {
            if (_pendingRestoreCts is not null)
            {
                try { _pendingRestoreCts.Cancel(); } catch { }
                try { _pendingRestoreCts.Dispose(); } catch { }
                _pendingRestoreCts = null;
            }
            var stashed = _stashedOriginalSnapshot;
            if (discardStashedSnapshot)
            {
                _stashedOriginalSnapshot = null;
                _lastInsertedText = null;
                stashed?.Dispose();
                return null;
            }
            return stashed;
        }
    }

    public async Task<bool> InsertTextAsync(string text, bool autoSubmit, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(text)) return false;
        LastBlockedReason = null;

        ReleaseLingeringAltKeys();

        // Detect foreground app elevation (UIPI) and terminal paste strategy
        var fgHwnd = GetForegroundWindow();
        string? fgProcName = null;
        bool fgElevated = false;
        if (fgHwnd != IntPtr.Zero)
        {
            GetWindowThreadProcessId(fgHwnd, out uint fgPid);
            if (fgPid != 0)
            {
                fgElevated = IsProcessElevated(fgPid);
                try { using var p = Process.GetProcessById((int)fgPid); fgProcName = p.ProcessName; } catch { }
            }
        }

        var strategy = ResolvePasteStrategy(fgProcName, fgElevated, CurrentProcessElevated.Value);
        if (strategy == PasteStrategy.ElevatedBlocked)
        {
            LastBlockedReason = "Elevated app — copied to clipboard, press Ctrl+V";
            CopyToClipboard(text);
            return false;
        }

        if (Mode == Settings.TextInsertionMode.DirectUnicodeTyping || strategy == PasteStrategy.DirectUnicode)
        {
            await Task.Delay(25, cancellationToken);
            bool typed = await SendUnicodeStringChunkedAsync(text, cancellationToken);
            if (!typed) return false;
            if (autoSubmit)
            {
                await Task.Delay(AutoSubmitDelayMs, cancellationToken);
                SendKey(VK_RETURN);
            }
            return true;
        }

        long myGeneration = Interlocked.Increment(ref _insertionGeneration);
        ClipboardSnapshot? reusedOriginal = CancelPendingRestore(discardStashedSnapshot: false);
        string? previousInsertedText;
        lock (_restoreLock) { previousInsertedText = _lastInsertedText; }

        ClipboardSnapshot? previousSnapshot = null;
        bool clipboardSet = false;

        RunOnSta(() =>
        {
            for (int attempt = 0; attempt < 4; attempt++)
            {
                try
                {
                    if (previousSnapshot is null)
                    {
                        // If a prior dictation's restore was still pending and the clipboard still holds
                        // that prior dictation's text, keep the user's true original clipboard snapshot.
                        if (reusedOriginal is not null &&
                            previousInsertedText is not null &&
                            Clipboard.ContainsText() &&
                            string.Equals(Clipboard.GetText(), previousInsertedText, StringComparison.Ordinal))
                        {
                            previousSnapshot = reusedOriginal;
                        }
                        else
                        {
                            reusedOriginal?.Dispose();
                            previousSnapshot = ClipboardSnapshot.Capture();
                        }
                    }
                    Clipboard.SetText(text);
                    clipboardSet = true;
                    break;
                }
                catch
                {
                    Thread.Sleep(25);
                }
            }
        });

        if (!clipboardSet)
        {
            previousSnapshot?.Dispose();
            return false;
        }

        await Task.Delay(35, cancellationToken);

        bool pasted = strategy == PasteStrategy.CtrlShiftV
            ? await SendCtrlShiftComboAsync(VK_V, cancellationToken)
            : await SendCtrlComboAsync(VK_V, cancellationToken);
        if (!pasted)
        {
            previousSnapshot?.Dispose();
            return false;
        }

        if (autoSubmit)
        {
            await Task.Delay(AutoSubmitDelayMs, cancellationToken);
            SendKey(VK_RETURN);
        }

        int restoreDelay = RestoreDelayMs;
        if (restoreDelay > 0 && previousSnapshot is { HasData: true })
        {
            var restoreCts = new CancellationTokenSource();
            var restoreToken = restoreCts.Token;
            lock (_restoreLock)
            {
                _pendingRestoreCts = restoreCts;
                _stashedOriginalSnapshot = previousSnapshot;
                _lastInsertedText = text;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(restoreDelay, restoreToken).ConfigureAwait(false);
                    if (Volatile.Read(ref _insertionGeneration) != myGeneration || restoreToken.IsCancellationRequested)
                        return;

                    RunOnSta(() =>
                    {
                        try
                        {
                            // Only restore if the user has not copied something else in the meantime
                            if (Clipboard.ContainsText() &&
                                string.Equals(Clipboard.GetText(), text, StringComparison.Ordinal))
                            {
                                previousSnapshot.Restore();
                            }
                        }
                        catch { }
                    });

                    lock (_restoreLock)
                    {
                        if (ReferenceEquals(_stashedOriginalSnapshot, previousSnapshot))
                        {
                            _stashedOriginalSnapshot = null;
                            _lastInsertedText = null;
                        }
                        if (ReferenceEquals(_pendingRestoreCts, restoreCts))
                        {
                            _pendingRestoreCts = null;
                        }
                    }
                    previousSnapshot.Dispose();
                    restoreCts.Dispose();
                }
                catch (OperationCanceledException)
                {
                    // Cancelled by a subsequent insertion or copy; ownership of previousSnapshot transferred or disposed.
                }
                catch
                {
                    previousSnapshot.Dispose();
                    restoreCts.Dispose();
                }
            });
        }
        else
        {
            previousSnapshot?.Dispose();
        }

        return true;
    }

    private static async Task<bool> SendUnicodeStringChunkedAsync(string text, CancellationToken cancellationToken)
    {
        // Chunk into batches of 64 characters with 5ms pacing to avoid overflowing the Win32 input queue
        for (int offset = 0; offset < text.Length; offset += UnicodeChunkSize)
        {
            int len = Math.Min(UnicodeChunkSize, text.Length - offset);
            if (!SendUnicodeString(text.Substring(offset, len)))
                return false;
            if (offset + len < text.Length)
                await Task.Delay(5, cancellationToken);
        }
        return true;
    }

    private static bool SendUnicodeString(string text)
    {
        var inputs = new System.Collections.Generic.List<INPUT>(text.Length * 2);
        foreach (char ch in text)
        {
            if (ch == '\r') continue;
            if (ch == '\n')
            {
                inputs.Add(KeyInput(VK_RETURN, false));
                inputs.Add(KeyInput(VK_RETURN, true));
                continue;
            }
            inputs.Add(new INPUT
            {
                type = INPUT_KEYBOARD,
                u = new InputUnion { ki = new KEYBDINPUT { wVk = 0, wScan = ch, dwFlags = KEYEVENTF_UNICODE } }
            });
            inputs.Add(new INPUT
            {
                type = INPUT_KEYBOARD,
                u = new InputUnion { ki = new KEYBDINPUT { wVk = 0, wScan = ch, dwFlags = KEYEVENTF_UNICODE | KEYEVENTF_KEYUP } }
            });
        }
        if (inputs.Count == 0) return true;
        var arr = inputs.ToArray();
        return SendInput((uint)arr.Length, arr, Marshal.SizeOf<INPUT>()) == arr.Length;
    }

    public async Task<string?> CaptureSelectedTextAsync(CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _insertionGeneration);
        CancelPendingRestore(discardStashedSnapshot: true);

        ClipboardSnapshot? previousSnapshot = null;
        string sentinel = $"__sout_sentinel_{Guid.NewGuid():N}__";

        RunOnSta(() =>
        {
            try
            {
                previousSnapshot = ClipboardSnapshot.Capture();
                Clipboard.SetText(sentinel);
            }
            catch { }
        });

        // Release any held Alt/Shift/Win modifiers from the Edit Mode shortcut so the target app sees a clean Ctrl+C
        ReleaseLingeringModifiersForCopy();
        await Task.Delay(25, cancellationToken);
        await SendCtrlComboAsync(VK_C, cancellationToken);

        string? captured = null;
        for (int i = 0; i < 10; i++)
        {
            await Task.Delay(30, cancellationToken);
            RunOnSta(() =>
            {
                try
                {
                    if (Clipboard.ContainsText())
                    {
                        var current = Clipboard.GetText();
                        if (current != sentinel) captured = current;
                    }
                }
                catch { }
            });
            if (captured is not null) break;
        }

        // Restore full rich clipboard snapshot
        RunOnSta(() =>
        {
            try
            {
                if (previousSnapshot is { HasData: true }) previousSnapshot.Restore();
                else Clipboard.Clear();
            }
            catch { }
        });
        previousSnapshot?.Dispose();

        return string.IsNullOrWhiteSpace(captured) ? null : captured;
    }

    private static void ReleaseLingeringAltKeys()
    {
        if ((GetAsyncKeyState(VK_RMENU) & 0x8000) != 0)
            SendSingleInput(KeyInput(VK_RMENU, true));
        if ((GetAsyncKeyState(VK_LMENU) & 0x8000) != 0)
            SendSingleInput(KeyInput(VK_LMENU, true));
        if ((GetAsyncKeyState(VK_MENU) & 0x8000) != 0)
            SendSingleInput(KeyInput(VK_MENU, true));
    }

    private static void ReleaseLingeringModifiersForCopy()
    {
        ReleaseLingeringAltKeys();
        const ushort vkLShift = 0xA0, vkRShift = 0xA1, vkLWin = 0x5B, vkRWin = 0x5C;
        foreach (var vk in new[] { vkLShift, vkRShift, vkLWin, vkRWin })
        {
            if ((GetAsyncKeyState(vk) & 0x8000) != 0)
                SendSingleInput(KeyInput(vk, true));
        }
    }

    private static async Task<bool> SendCtrlComboAsync(ushort key, CancellationToken cancellationToken)
    {
        int size = Marshal.SizeOf<INPUT>();
        var down = new[] { KeyInput(VK_LCONTROL, false), KeyInput(key, false) };
        uint sentDown = SendInput((uint)down.Length, down, size);
        await Task.Delay(20, cancellationToken);
        var up = new[] { KeyInput(key, true), KeyInput(VK_LCONTROL, true) };
        uint sentUp = SendInput((uint)up.Length, up, size);
        return sentDown == down.Length && sentUp == up.Length;
    }

    private static async Task<bool> SendCtrlShiftComboAsync(ushort key, CancellationToken cancellationToken)
    {
        int size = Marshal.SizeOf<INPUT>();
        var down = new[] { KeyInput(VK_LCONTROL, false), KeyInput(VK_LSHIFT, false), KeyInput(key, false) };
        uint sentDown = SendInput((uint)down.Length, down, size);
        await Task.Delay(20, cancellationToken);
        var up = new[] { KeyInput(key, true), KeyInput(VK_LSHIFT, true), KeyInput(VK_LCONTROL, true) };
        uint sentUp = SendInput((uint)up.Length, up, size);
        return sentDown == down.Length && sentUp == up.Length;
    }

    private static void SendSingleInput(INPUT input)
    {
        var arr = new[] { input };
        SendInput(1, arr, Marshal.SizeOf<INPUT>());
    }

    private static void SendKey(ushort key)
    {
        var inputs = new INPUT[]
        {
            KeyInput(key, false),
            KeyInput(key, true)
        };
        SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
    }

    private static INPUT KeyInput(ushort vk, bool keyUp) => new()
    {
        type = INPUT_KEYBOARD,
        u = new InputUnion
        {
            ki = new KEYBDINPUT
            {
                wVk = vk,
                wScan = (ushort)MapVirtualKey(vk, 0),
                dwFlags = keyUp ? KEYEVENTF_KEYUP : 0
            }
        }
    };

    private static readonly Lazy<System.Collections.Concurrent.BlockingCollection<StaWorkItem>> StaQueue = new(() =>
    {
        var queue = new System.Collections.Concurrent.BlockingCollection<StaWorkItem>();
        var thread = new Thread(() =>
        {
            foreach (var item in queue.GetConsumingEnumerable())
            {
                try
                {
                    item.Action();
                }
                catch (Exception ex)
                {
                    item.Error = ex;
                }
                finally
                {
                    item.Done.Set();
                }
            }
        })
        {
            IsBackground = true,
            Name = "Sout.ClipboardSTA"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return queue;
    });

    private sealed class StaWorkItem
    {
        public required Action Action { get; init; }
        public ManualResetEventSlim Done { get; } = new(false);
        public Exception? Error { get; set; }
    }

    private static void RunOnSta(Action action)
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
        {
            action();
            return;
        }

        var item = new StaWorkItem { Action = action };
        StaQueue.Value.Add(item);
        item.Done.Wait(1500);
        var err = item.Error;
        item.Done.Dispose();
        if (err is not null) throw err;
    }
}

/// <summary>
/// Captures and restores rich Windows clipboard formats (text, HTML, RTF, CSV, file drops,
/// bitmaps, and custom byte/stream payloads) with a 25 MB cumulative memory cap so dictation
/// paste never destroys screenshots, copied files, or formatted clipboard contents.
/// </summary>
public sealed class ClipboardSnapshot : IDisposable
{
    public const long MaxSnapshotBytes = 25L * 1024 * 1024;

    private static readonly System.Collections.Generic.HashSet<string> UnsafeFormats = new(StringComparer.OrdinalIgnoreCase)
    {
        "EnhancedMetafile",
        "MetaFilePict",
        "Object Descriptor",
        "Link Source",
        "Link Source Descriptor",
        "OwnerLink",
        "Native",
        "DataObject",
        "Ole Private Data"
    };

    private readonly System.Collections.Generic.List<(string Format, object Value)> _entries = new();
    private readonly System.Collections.Generic.List<IDisposable> _disposables = new();

    public bool HasData => _entries.Count > 0;
    public int FormatCount => _entries.Count;

    public static ClipboardSnapshot? Capture()
    {
        try
        {
            var dataObj = Clipboard.GetDataObject();
            if (dataObj is null) return null;

            var snapshot = new ClipboardSnapshot();
            long totalBytes = 0;

            foreach (var format in dataObj.GetFormats(autoConvert: false))
            {
                if (string.IsNullOrWhiteSpace(format) || UnsafeFormats.Contains(format))
                    continue;
                if (totalBytes >= MaxSnapshotBytes)
                    break;

                try
                {
                    var raw = dataObj.GetData(format, autoConvert: false);
                    if (raw is null) continue;

                    switch (raw)
                    {
                        case string s:
                        {
                            long size = (long)s.Length * 2;
                            if (totalBytes + size > MaxSnapshotBytes) continue;
                            snapshot._entries.Add((format, s));
                            totalBytes += size;
                            break;
                        }
                        case string[] arr:
                        {
                            long size = 0;
                            foreach (var item in arr) size += (item?.Length ?? 0) * 2L;
                            if (totalBytes + size > MaxSnapshotBytes) continue;
                            snapshot._entries.Add((format, (string[])arr.Clone()));
                            totalBytes += size;
                            break;
                        }
                        case byte[] bytes:
                        {
                            if (totalBytes + bytes.Length > MaxSnapshotBytes) continue;
                            var copy = new byte[bytes.Length];
                            Buffer.BlockCopy(bytes, 0, copy, 0, bytes.Length);
                            snapshot._entries.Add((format, copy));
                            totalBytes += bytes.Length;
                            break;
                        }
                        case MemoryStream ms:
                        {
                            if (ms.Length > MaxSnapshotBytes - totalBytes) continue;
                            var bytes = ms.ToArray();
                            snapshot._entries.Add((format, new StreamPayload(bytes)));
                            totalBytes += bytes.Length;
                            break;
                        }
                        case System.Drawing.Image img:
                        {
                            long estBytes = (long)img.Width * img.Height * 4L;
                            if (estBytes <= 0 || totalBytes + estBytes > MaxSnapshotBytes) continue;
                            var clone = new System.Drawing.Bitmap(img);
                            snapshot._entries.Add((format, clone));
                            snapshot._disposables.Add(clone);
                            totalBytes += estBytes;
                            break;
                        }
                    }
                }
                catch
                {
                    // Skip formats that fail to read from the source app
                }
            }

            return snapshot.HasData ? snapshot : null;
        }
        catch
        {
            return null;
        }
    }

    public void Restore()
    {
        if (!HasData) return;
        var data = new DataObject();
        foreach (var (format, value) in _entries)
        {
            try
            {
                if (value is StreamPayload sp)
                {
                    data.SetData(format, autoConvert: false, new MemoryStream(sp.Bytes, writable: false));
                }
                else
                {
                    data.SetData(format, autoConvert: false, value);
                }
            }
            catch { }
        }
        Clipboard.SetDataObject(data, copy: true);
    }

    public void Dispose()
    {
        foreach (var d in _disposables)
        {
            try { d.Dispose(); } catch { }
        }
        _disposables.Clear();
    }

    private sealed record StreamPayload(byte[] Bytes);
}
