namespace WebRemote.WinApp;

/// <summary>Browser KeyboardEvent.code -> Windows virtual key + set-1 scan code.
/// Keys with a scan code are injected by scan code (KEYEVENTF_SCANCODE) so they behave like the physical key under
/// whatever keyboard layout Windows uses; VkOnly keys (media, PrintScreen, Pause, NumLock, F13+) are injected by VK.</summary>
readonly record struct KeyDef(ushort Vk, ushort Scan, bool Extended, bool VkOnly = false);

static class KeyMap
{
    static readonly Dictionary<string, KeyDef> Map = Build();

    public static bool TryGet(string code, out KeyDef def) => Map.TryGetValue(code, out def);

    static Dictionary<string, KeyDef> Build()
    {
        var m = new Dictionary<string, KeyDef>(StringComparer.Ordinal);
        void K(string code, int vk, int scan, bool ext = false, bool vkOnly = false) => m[code] = new KeyDef((ushort)vk, (ushort)scan, ext, vkOnly);

        // Letters (US positions)
        string row1 = "QWERTYUIOP", row2 = "ASDFGHJKL", row3 = "ZXCVBNM";
        for (int i = 0; i < row1.Length; i++) K("Key" + row1[i], row1[i], 0x10 + i);
        for (int i = 0; i < row2.Length; i++) K("Key" + row2[i], row2[i], 0x1E + i);
        for (int i = 0; i < row3.Length; i++) K("Key" + row3[i], row3[i], 0x2C + i);
        // Digits row
        for (int d = 1; d <= 9; d++) K("Digit" + d, '0' + d, 0x01 + d);
        K("Digit0", '0', 0x0B);
        K("Escape", 0x1B, 0x01);
        K("Minus", 0xBD, 0x0C); K("Equal", 0xBB, 0x0D); K("Backspace", 0x08, 0x0E); K("Tab", 0x09, 0x0F);
        K("BracketLeft", 0xDB, 0x1A); K("BracketRight", 0xDD, 0x1B); K("Enter", 0x0D, 0x1C);
        K("ControlLeft", 0xA2, 0x1D); K("Semicolon", 0xBA, 0x27); K("Quote", 0xDE, 0x28); K("Backquote", 0xC0, 0x29);
        K("ShiftLeft", 0xA0, 0x2A); K("Backslash", 0xDC, 0x2B); K("Comma", 0xBC, 0x33); K("Period", 0xBE, 0x34);
        K("Slash", 0xBF, 0x35); K("ShiftRight", 0xA1, 0x36); K("NumpadMultiply", 0x6A, 0x37); K("AltLeft", 0xA4, 0x38);
        K("Space", 0x20, 0x39); K("CapsLock", 0x14, 0x3A);
        for (int f = 1; f <= 10; f++) K("F" + f, 0x6F + f, 0x3A + f);
        K("F11", 0x7A, 0x57); K("F12", 0x7B, 0x58);
        for (int f = 13; f <= 24; f++) K("F" + f, 0x7C + (f - 13), f <= 23 ? 0x64 + (f - 13) : 0x76, vkOnly: true);
        K("NumLock", 0x90, 0x45, ext: true, vkOnly: true); K("ScrollLock", 0x91, 0x46);
        K("Numpad7", 0x67, 0x47); K("Numpad8", 0x68, 0x48); K("Numpad9", 0x69, 0x49); K("NumpadSubtract", 0x6D, 0x4A);
        K("Numpad4", 0x64, 0x4B); K("Numpad5", 0x65, 0x4C); K("Numpad6", 0x66, 0x4D); K("NumpadAdd", 0x6B, 0x4E);
        K("Numpad1", 0x61, 0x4F); K("Numpad2", 0x62, 0x50); K("Numpad3", 0x63, 0x51); K("Numpad0", 0x60, 0x52);
        K("NumpadDecimal", 0x6E, 0x53); K("NumpadEqual", 0xBB, 0x0D); K("NumpadComma", 0xC2, 0x7E);
        K("IntlBackslash", 0xE2, 0x56); K("IntlRo", 0xC1, 0x73); K("IntlYen", 0xDC, 0x7D);
        K("KanaMode", 0x15, 0x70); K("Lang1", 0x15, 0x72, vkOnly: true); K("Lang2", 0x19, 0x71, vkOnly: true);
        K("Convert", 0x1C, 0x79); K("NonConvert", 0x1D, 0x7B);

        // Extended (E0-prefixed) keys: navigation cluster, arrows, right-side modifiers, numpad Enter/Divide
        K("NumpadEnter", 0x0D, 0x1C, true); K("ControlRight", 0xA3, 0x1D, true); K("NumpadDivide", 0x6F, 0x35, true);
        K("AltRight", 0xA5, 0x38, true); K("Home", 0x24, 0x47, true); K("ArrowUp", 0x26, 0x48, true);
        K("PageUp", 0x21, 0x49, true); K("ArrowLeft", 0x25, 0x4B, true); K("ArrowRight", 0x27, 0x4D, true);
        K("End", 0x23, 0x4F, true); K("ArrowDown", 0x28, 0x50, true); K("PageDown", 0x22, 0x51, true);
        K("Insert", 0x2D, 0x52, true); K("Help", 0x2D, 0x52, true); K("Delete", 0x2E, 0x53, true);
        K("MetaLeft", 0x5B, 0x5B, true); K("MetaRight", 0x5C, 0x5C, true); K("OSLeft", 0x5B, 0x5B, true); K("OSRight", 0x5C, 0x5C, true);
        K("ContextMenu", 0x5D, 0x5D, true);
        K("PrintScreen", 0x2C, 0x37, true, vkOnly: true); K("Pause", 0x13, 0x45, vkOnly: true);

        // Media / browser / launch keys (VK only, extended)
        K("AudioVolumeMute", 0xAD, 0x20, true, true); K("VolumeMute", 0xAD, 0x20, true, true);
        K("AudioVolumeDown", 0xAE, 0x2E, true, true); K("VolumeDown", 0xAE, 0x2E, true, true);
        K("AudioVolumeUp", 0xAF, 0x30, true, true); K("VolumeUp", 0xAF, 0x30, true, true);
        K("MediaTrackNext", 0xB0, 0x19, true, true); K("MediaTrackPrevious", 0xB1, 0x10, true, true);
        K("MediaStop", 0xB2, 0x24, true, true); K("MediaPlayPause", 0xB3, 0x22, true, true);
        K("LaunchMail", 0xB4, 0x6C, true, true); K("MediaSelect", 0xB5, 0x6D, true, true); K("LaunchMediaPlayer", 0xB5, 0x6D, true, true);
        K("LaunchApp1", 0xB6, 0x6B, true, true); K("LaunchApp2", 0xB7, 0x21, true, true);
        K("BrowserBack", 0xA6, 0x6A, true, true); K("BrowserForward", 0xA7, 0x69, true, true); K("BrowserRefresh", 0xA8, 0x67, true, true);
        K("BrowserStop", 0xA9, 0x68, true, true); K("BrowserSearch", 0xAA, 0x65, true, true); K("BrowserFavorites", 0xAB, 0x66, true, true);
        K("BrowserHome", 0xAC, 0x32, true, true); K("Sleep", 0x5F, 0x5F, true, true);
        return m;
    }
}
