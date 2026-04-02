using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Diagnostics;

namespace InstantTranslateWin.App.Services;

public sealed class SelectedTextCaptureService
{
    private const int VirtualKeyShift = 0x10;
    private const int VirtualKeyControlState = 0x11;
    private const int VirtualKeyAlt = 0x12;
    private const int VirtualKeyLeftWindows = 0x5B;
    private const int VirtualKeyRightWindows = 0x5C;

    private const ushort VirtualKeyControl = 0x11;
    private const ushort VirtualKeyC = 0x43;
    private const ushort VirtualKeyInsert = 0x2D;

    private const uint InputKeyboard = 1;
    private const uint KeyEventKeyUp = 0x0002;
    private const uint KeyEventScanCode = 0x0008;
    private const uint KeyEventExtendedKey = 0x0001;
    private const int ModifierReleasePollAttempts = 50;
    private const int ModifierReleasePollDelayMs = 20;
    private const int PostHotkeySettlingDelayMs = 70;
    private const int CopyRoundAttempts = 2;
    private const int CopyRoundRetryDelayMs = 90;
    private const int CopyPollAttempts = 30;
    private const int CopyPollDelayMs = 25;
    private const int CopyFallbackDelayMs = 60;
    private const int ClipboardWriteRetryAttempts = 4;
    private const int ClipboardWriteRetryDelayMs = 12;

    [DllImport("user32.dll")]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKey(uint uCode, uint uMapType);

    [DllImport("user32.dll")]
    private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, nuint dwExtraInfo);

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint Type;
        public InputUnion Union;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)]
        public KEYBDINPUT KeyboardInput;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort VirtualKey;
        public ushort ScanCode;
        public uint Flags;
        public uint Time;
        public nuint ExtraInfo;
    }

    private sealed record CaptureResult(string? Text, uint ClipboardSequence);

    public async Task<string?> CaptureSelectedTextAsync(int hotkeyVirtualKey = 0)
    {
        // Bước nhanh: thử UI Automation trước để tránh đụng clipboard khi có thể.
        var targetWindow = GetForegroundWindow();
        AppDiagnostics.LogInfo("SelectedTextCapture.Start", $"{GetFocusedElementSummary()}; ForegroundWindow=0x{targetWindow.ToInt64():X}");
        await WaitForHotkeyKeysReleaseAsync(hotkeyVirtualKey);
        await Task.Delay(PostHotkeySettlingDelayMs);
        RestoreForegroundWindow(targetWindow, "InitialRestore");
        var automationCapturedText = TryCaptureFromUiAutomation();
        if (!string.IsNullOrWhiteSpace(automationCapturedText))
        {
            AppDiagnostics.LogInfo(
                "SelectedTextCapture.UiAutomationSuccess",
                $"Length={automationCapturedText.Length}; Preview={CreatePreview(automationCapturedText)}"
            );
            return automationCapturedText;
        }

        AppDiagnostics.LogInfo("SelectedTextCapture.UiAutomationMiss", "UI Automation returned no selected text.");

        IDataObject? backupClipboard = null;
        // Sentinel giúp phân biệt "clipboard cũ" với dữ liệu vừa copy từ app đang focus.
        var sentinel = $"__instant_translate_clipboard_sentinel_{Guid.NewGuid():N}__";
        var sentinelApplied = false;
        var baselineSequence = 0u;
        CaptureResult result;

        try
        {
            backupClipboard = Clipboard.GetDataObject();
        }
        catch
        {
            // Ignore clipboard read exceptions.
        }

        baselineSequence = GetClipboardSequenceNumber();
        AppDiagnostics.LogInfo("SelectedTextCapture.ClipboardBaseline", $"Sequence={baselineSequence}");

        sentinelApplied = await TrySetClipboardTextWithRetryAsync(sentinel);
        AppDiagnostics.LogInfo(
            "SelectedTextCapture.Sentinel",
            $"Applied={sentinelApplied}; SentinelLength={sentinel.Length}"
        );

        result = new CaptureResult(null, 0);
        for (var attempt = 0; attempt < CopyRoundAttempts; attempt++)
        {
            AppDiagnostics.LogInfo("SelectedTextCapture.CopyRound", $"Round={attempt + 1}; Mode=Ctrl+C");
            result = await TryCaptureByCopyAsync(
                sentinel,
                sentinelApplied,
                baselineSequence,
                useInsertFallback: false,
                targetWindow,
                hotkeyVirtualKey,
                useLegacyKeybdEvent: false
            );
            if (!string.IsNullOrWhiteSpace(result.Text))
            {
                AppDiagnostics.LogInfo(
                    "SelectedTextCapture.CopyRoundSuccess",
                    $"Round={attempt + 1}; Mode=Ctrl+C; Length={result.Text.Length}; Sequence={result.ClipboardSequence}; Preview={CreatePreview(result.Text)}"
                );
                break;
            }

            // Một số app không phản hồi tốt với Ctrl+C khi focus thay đổi nhanh,
            // nên thử lại bằng Ctrl+Insert.
            await Task.Delay(CopyFallbackDelayMs);
            AppDiagnostics.LogInfo("SelectedTextCapture.CopyRound", $"Round={attempt + 1}; Mode=Ctrl+Insert");
            result = await TryCaptureByCopyAsync(
                sentinel,
                sentinelApplied,
                baselineSequence,
                useInsertFallback: true,
                targetWindow,
                hotkeyVirtualKey,
                useLegacyKeybdEvent: false
            );
            if (string.IsNullOrWhiteSpace(result.Text))
            {
                await Task.Delay(CopyFallbackDelayMs);
                AppDiagnostics.LogInfo("SelectedTextCapture.CopyRoundLegacy", $"Round={attempt + 1}; Mode=Ctrl+C; Engine=keybd_event");
                result = await TryCaptureByCopyAsync(
                    sentinel,
                    sentinelApplied,
                    baselineSequence,
                    useInsertFallback: false,
                    targetWindow,
                    hotkeyVirtualKey,
                    useLegacyKeybdEvent: true
                );
            }

            if (string.IsNullOrWhiteSpace(result.Text))
            {
                await Task.Delay(CopyFallbackDelayMs);
                AppDiagnostics.LogInfo("SelectedTextCapture.CopyRoundLegacy", $"Round={attempt + 1}; Mode=Ctrl+Insert; Engine=keybd_event");
                result = await TryCaptureByCopyAsync(
                    sentinel,
                    sentinelApplied,
                    baselineSequence,
                    useInsertFallback: true,
                    targetWindow,
                    hotkeyVirtualKey,
                    useLegacyKeybdEvent: true
                );
            }

            if (!string.IsNullOrWhiteSpace(result.Text) || attempt >= CopyRoundAttempts - 1)
            {
                if (!string.IsNullOrWhiteSpace(result.Text))
                {
                    AppDiagnostics.LogInfo(
                        "SelectedTextCapture.CopyRoundSuccess",
                        $"Round={attempt + 1}; Mode=Ctrl+Insert; Length={result.Text.Length}; Sequence={result.ClipboardSequence}; Preview={CreatePreview(result.Text)}"
                    );
                }
                break;
            }

            // Chromium/Opera đôi khi cập nhật clipboard muộn sau lần copy đầu.
            await Task.Delay(CopyRoundRetryDelayMs);
        }

        automationCapturedText = string.IsNullOrWhiteSpace(result.Text)
            ? TryCaptureFromUiAutomation()
            : automationCapturedText;

        if (!string.IsNullOrWhiteSpace(automationCapturedText) && string.IsNullOrWhiteSpace(result.Text))
        {
            AppDiagnostics.LogInfo(
                "SelectedTextCapture.UiAutomationRetrySuccess",
                $"Length={automationCapturedText.Length}; Preview={CreatePreview(automationCapturedText)}"
            );
        }

        RestoreClipboardIfUnchanged(backupClipboard, sentinel, sentinelApplied, result.ClipboardSequence);
        if (string.IsNullOrWhiteSpace(result.Text) && string.IsNullOrWhiteSpace(automationCapturedText))
        {
            AppDiagnostics.LogInfo(
                "SelectedTextCapture.Failed",
                $"Unable to read selected text. {GetFocusedElementSummary()}"
            );
        }

        return !string.IsNullOrWhiteSpace(result.Text) ? result.Text : automationCapturedText;
    }

    private static async Task<CaptureResult> TryCaptureByCopyAsync(
        string sentinel,
        bool sentinelApplied,
        uint baselineSequence,
        bool useInsertFallback,
        IntPtr targetWindow,
        int hotkeyVirtualKey,
        bool useLegacyKeybdEvent
    )
    {
        // Mỗi lần thử sẽ gửi tổ hợp copy riêng và chờ clipboard đổi sequence.
        RestoreForegroundWindow(
            targetWindow,
            useLegacyKeybdEvent
                ? (useInsertFallback ? "BeforeCtrlInsertLegacy" : "BeforeCtrlCLegacy")
                : (useInsertFallback ? "BeforeCtrlInsert" : "BeforeCtrlC")
        );
        SimulateCopyShortcut(useInsertFallback, hotkeyVirtualKey, useLegacyKeybdEvent);

        var sequenceAtCapture = 0u;
        for (var i = 0; i < CopyPollAttempts; i++)
        {
            if (i > 0)
            {
                await Task.Delay(CopyPollDelayMs);
            }

            try
            {
                var currentSequence = GetClipboardSequenceNumber();
                if (!sentinelApplied && currentSequence == baselineSequence)
                {
                    // Clipboard chưa đổi kể từ trước khi gửi copy.
                    continue;
                }

                if (!Clipboard.ContainsText())
                {
                    continue;
                }

                var text = TryReadClipboardText();
                if (string.IsNullOrWhiteSpace(text))
                {
                    continue;
                }

                if (sentinelApplied && string.Equals(text, sentinel, StringComparison.Ordinal))
                {
                    // Vẫn còn sentinel -> app đích chưa copy dữ liệu mới.
                    continue;
                }

                sequenceAtCapture = currentSequence;
                return new CaptureResult(text.Trim(), sequenceAtCapture);
            }
            catch (Exception ex)
            {
                AppDiagnostics.LogHandledException(
                    "SelectedTextCapture.CopyPollException",
                    ex
                );
            }
        }

        AppDiagnostics.LogInfo(
            "SelectedTextCapture.CopyTimedOut",
            $"Mode={(useInsertFallback ? "Ctrl+Insert" : "Ctrl+C")}; Engine={(useLegacyKeybdEvent ? "keybd_event" : "SendInput")}; BaselineSequence={baselineSequence}; SentinelApplied={sentinelApplied}; LastSequence={sequenceAtCapture}"
        );

        return new CaptureResult(null, sequenceAtCapture);
    }

    private static void SimulateCopyShortcut(bool useInsertFallback, int hotkeyVirtualKey, bool useLegacyKeybdEvent)
    {
        AppDiagnostics.LogInfo(
            "SelectedTextCapture.SimulateCopy",
            $"Mode={(useInsertFallback ? "Ctrl+Insert" : "Ctrl+C")}; Engine={(useLegacyKeybdEvent ? "keybd_event" : "SendInput")}; HotkeyVirtualKey={hotkeyVirtualKey}; ForegroundNow=0x{GetForegroundWindow().ToInt64():X}"
        );

        if (useLegacyKeybdEvent)
        {
            SimulateCopyShortcutWithKeybdEvent(useInsertFallback, hotkeyVirtualKey);
            return;
        }

        var copyKey = useInsertFallback ? VirtualKeyInsert : VirtualKeyC;
        var inputs = new List<INPUT>
        {
            // Chủ động nhả tổ hợp hotkey trước khi gửi copy.
            CreateKeyInput(VirtualKeyShift, keyUp: true, useScanCode: false),
            CreateKeyInput(VirtualKeyAlt, keyUp: true, useScanCode: false),
            CreateKeyInput(VirtualKeyLeftWindows, keyUp: true, useScanCode: false),
            CreateKeyInput(VirtualKeyRightWindows, keyUp: true, useScanCode: false),
            CreateKeyInput(VirtualKeyControl, keyUp: true, useScanCode: true)
        };

        if (hotkeyVirtualKey > 0)
        {
            inputs.Add(CreateKeyInput(hotkeyVirtualKey, keyUp: true, useScanCode: true));
        }

        inputs.Add(CreateKeyInput(VirtualKeyControl, keyUp: false, useScanCode: true));
        inputs.Add(CreateKeyInput(copyKey, keyUp: false, useScanCode: true));
        inputs.Add(CreateKeyInput(copyKey, keyUp: true, useScanCode: true));
        inputs.Add(CreateKeyInput(VirtualKeyControl, keyUp: true, useScanCode: true));

        _ = SendInput((uint)inputs.Count, [.. inputs], Marshal.SizeOf<INPUT>());
    }

    private static void SimulateCopyShortcutWithKeybdEvent(bool useInsertFallback, int hotkeyVirtualKey)
    {
        var copyKey = useInsertFallback ? VirtualKeyInsert : VirtualKeyC;
        KeybdEventKeyUp(VirtualKeyShift);
        KeybdEventKeyUp(VirtualKeyAlt);
        KeybdEventKeyUp(VirtualKeyLeftWindows);
        KeybdEventKeyUp(VirtualKeyRightWindows);
        KeybdEventKeyUp(VirtualKeyControl);

        if (hotkeyVirtualKey > 0)
        {
            KeybdEventKeyUp(hotkeyVirtualKey);
        }

        KeybdEventKeyDown(VirtualKeyControl);
        KeybdEventKeyDown(copyKey);
        KeybdEventKeyUp(copyKey);
        KeybdEventKeyUp(VirtualKeyControl);
    }

    private static void KeybdEventKeyDown(int virtualKey)
    {
        var scanCode = (byte)MapVirtualKey((uint)virtualKey, 0);
        var flags = virtualKey is VirtualKeyInsert ? KeyEventExtendedKey : 0u;
        keybd_event((byte)virtualKey, scanCode, flags, 0);
    }

    private static void KeybdEventKeyUp(int virtualKey)
    {
        var scanCode = (byte)MapVirtualKey((uint)virtualKey, 0);
        var flags = KeyEventKeyUp;
        if (virtualKey is VirtualKeyInsert)
        {
            flags |= KeyEventExtendedKey;
        }

        keybd_event((byte)virtualKey, scanCode, flags, 0);
    }

    private static INPUT CreateKeyInput(int virtualKey, bool keyUp, bool useScanCode)
    {
        var scanCode = useScanCode ? (ushort)MapVirtualKey((uint)virtualKey, 0) : (ushort)0;
        var isExtendedKey = virtualKey is VirtualKeyInsert;
        var flags = keyUp ? KeyEventKeyUp : 0u;
        if (useScanCode)
        {
            flags |= KeyEventScanCode;
        }

        if (isExtendedKey)
        {
            flags |= KeyEventExtendedKey;
        }

        return new INPUT
        {
            Type = InputKeyboard,
            Union = new InputUnion
            {
                KeyboardInput = new KEYBDINPUT
                {
                    VirtualKey = useScanCode ? (ushort)0 : (ushort)virtualKey,
                    ScanCode = scanCode,
                    Flags = flags,
                    Time = 0,
                    ExtraInfo = 0
                }
            }
        };
    }

    private static async Task WaitForHotkeyKeysReleaseAsync(int hotkeyVirtualKey)
    {
        // Wait so the registered hotkey combination is fully released before simulating Ctrl+C.
        for (var i = 0; i < ModifierReleasePollAttempts; i++)
        {
            if (!IsAnyModifierPressed() && !IsKeyDown(hotkeyVirtualKey))
            {
                return;
            }

            await Task.Delay(ModifierReleasePollDelayMs);
        }

        AppDiagnostics.LogInfo(
            "SelectedTextCapture.KeysStillPressed",
            $"Ctrl={IsKeyDown(VirtualKeyControlState)}; Shift={IsKeyDown(VirtualKeyShift)}; Alt={IsKeyDown(VirtualKeyAlt)}; WinLeft={IsKeyDown(VirtualKeyLeftWindows)}; WinRight={IsKeyDown(VirtualKeyRightWindows)}; Hotkey={hotkeyVirtualKey}; HotkeyDown={IsKeyDown(hotkeyVirtualKey)}"
        );
    }

    private static async Task<bool> TrySetClipboardTextWithRetryAsync(string text)
    {
        for (var i = 0; i < ClipboardWriteRetryAttempts; i++)
        {
            try
            {
                Clipboard.SetText(text);
                return true;
            }
            catch
            {
                if (i < ClipboardWriteRetryAttempts - 1)
                {
                    await Task.Delay(ClipboardWriteRetryDelayMs);
                }
            }
        }

        return false;
    }

    private static string? TryReadClipboardText()
    {
        try
        {
            if (!Clipboard.ContainsText())
            {
                return null;
            }

            return Clipboard.GetText();
        }
        catch
        {
            return null;
        }
    }

    private static string? TryCaptureFromUiAutomation()
    {
        try
        {
            var focusedElement = AutomationElement.FocusedElement;
            if (focusedElement is null)
            {
                return null;
            }

            if (focusedElement.TryGetCurrentPattern(TextPattern.Pattern, out var textPatternObject) &&
                textPatternObject is TextPattern textPattern)
            {
                var selections = textPattern.GetSelection();
                if (selections.Length > 0)
                {
                    var selectedText = selections[0].GetText(-1)?.Trim();
                    if (!string.IsNullOrWhiteSpace(selectedText))
                    {
                        return selectedText;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            AppDiagnostics.LogHandledException("SelectedTextCapture.UiAutomationException", ex);
        }

        return null;
    }

    private static string CreatePreview(string text)
    {
        var normalized = text.Replace("\r", "\\r", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal);

        return normalized.Length <= 120
            ? normalized
            : normalized[..120] + "...";
    }

    private static string GetFocusedElementSummary()
    {
        try
        {
            var focusedElement = AutomationElement.FocusedElement;
            if (focusedElement is null)
            {
                return "FocusedElement=null";
            }

            var processName = "unknown";
            try
            {
                processName = Process.GetProcessById(focusedElement.Current.ProcessId).ProcessName;
            }
            catch
            {
                // Ignore process lookup failures.
            }

            return
                $"FocusedElement Name={focusedElement.Current.Name}; Class={focusedElement.Current.ClassName}; ControlType={focusedElement.Current.ControlType.ProgrammaticName}; Process={processName}; ProcessId={focusedElement.Current.ProcessId}";
        }
        catch (Exception ex)
        {
            AppDiagnostics.LogHandledException("SelectedTextCapture.FocusedElementSummaryException", ex);
            return "FocusedElementSummary=unavailable";
        }
    }

    private static void RestoreForegroundWindow(IntPtr targetWindow, string stage)
    {
        if (targetWindow == IntPtr.Zero)
        {
            return;
        }

        try
        {
            var currentForeground = GetForegroundWindow();
            if (currentForeground == targetWindow)
            {
                return;
            }

            var restored = SetForegroundWindow(targetWindow);
            AppDiagnostics.LogInfo(
                "SelectedTextCapture.ForegroundRestore",
                $"Stage={stage}; Restored={restored}; Target=0x{targetWindow.ToInt64():X}; Current=0x{currentForeground.ToInt64():X}"
            );
        }
        catch (Exception ex)
        {
            AppDiagnostics.LogHandledException("SelectedTextCapture.ForegroundRestoreException", ex);
        }
    }

    private static bool IsAnyModifierPressed()
    {
        return IsKeyDown(VirtualKeyShift) ||
               IsKeyDown(VirtualKeyControlState) ||
               IsKeyDown(VirtualKeyAlt) ||
               IsKeyDown(VirtualKeyLeftWindows) ||
               IsKeyDown(VirtualKeyRightWindows);
    }

    private static bool IsKeyDown(int virtualKey)
    {
        return (GetAsyncKeyState(virtualKey) & 0x8000) != 0;
    }

    private static void RestoreClipboardIfUnchanged(
        IDataObject? backupClipboard,
        string sentinel,
        bool sentinelApplied,
        uint capturedSequence
    )
    {
        if (backupClipboard is null || !sentinelApplied)
        {
            return;
        }

        try
        {
            // Avoid overriding user's newer clipboard content.
            var currentSequence = GetClipboardSequenceNumber();
            if (capturedSequence != 0 && currentSequence == capturedSequence)
            {
                // Chỉ restore khi clipboard vẫn là kết quả từ lần capture này.
                Clipboard.SetDataObject(backupClipboard, true);
                return;
            }

            if (Clipboard.ContainsText() &&
                string.Equals(Clipboard.GetText(), sentinel, StringComparison.Ordinal))
            {
                Clipboard.SetDataObject(backupClipboard, true);
            }
        }
        catch
        {
            // Ignore clipboard restore exceptions.
        }
    }
}
