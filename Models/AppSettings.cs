namespace SnippingToolPlus.Models;

public class AppSettings
{
    // Migrated / Snipping Tool parity preferences
    public bool IsRecordingMode { get; set; } = false; // false = Screenshot (📷), true = Video Recording (🎥)
    public bool QuickMarkupEnabled { get; set; } = false; // Native Snipping Tool "快速標記" (Live Annotation) toggle
    public bool AutoSaveScreenshots { get; set; } = true;
    public string AutoSaveScreenshotsFolder { get; set; } = "";
    public bool AutoCopyScreenshots { get; set; } = true;
    public bool AutoSaveRecordings { get; set; } = true;
    public string AutoSaveFolder { get; set; } = "";
    public string LastSaveAsFolder { get; set; } = "";
    public string LastOpenFolder { get; set; } = "";
    public bool AutoCopyRecordingToClipboard { get; set; } = true;
    public bool IncludeSystemAudioByDefault { get; set; } = true;
    public bool IncludeMicrophoneByDefault { get; set; } = false;
    public bool IncludeCursorInRecording { get; set; } = true;
    public bool ConfirmUnsavedRecordingChanges { get; set; } = true;
    public bool ConfirmUnsavedScreenshotChanges { get; set; } = true;
    public bool DarkMode { get; set; } = true;

    // Recording enhancements
    // Separate capture region modes for Screenshot vs. Video Recording
    public int? ScreenshotCaptureMode { get; set; } // 0 = Rectangle, 1 = Window, 2 = Fullscreen, 3 = Freeform
    public int? RecordingCaptureMode { get; set; }  // 0 = Rectangle, 1 = Window, 2 = Fullscreen
    public int CaptureMode { get; set; } = 0;       // Legacy fallback for migrating older settings.json

    public int GetActiveCaptureMode(bool isRecordingMode) => isRecordingMode
        ? Math.Clamp(RecordingCaptureMode ?? 0, 0, 2)
        : Math.Clamp(ScreenshotCaptureMode ?? 0, 0, 3);

    public void SetActiveCaptureMode(bool isRecordingMode, int mode)
    {
        if (isRecordingMode)
            RecordingCaptureMode = Math.Clamp(mode, 0, 2);
        else
            ScreenshotCaptureMode = Math.Clamp(mode, 0, 3);
    }
    public int TargetFps { get; set; } = 60; // 30, 60, 120
    public bool PreferHardwareEncoding { get; set; } = true;
    public int RecordingQualityCq { get; set; } = 19; // Lower = higher quality (NVENC CQ / x264 CRF)
    public int CountdownSeconds { get; set; } = 3; // 0, 3, 5, 10 (matches native SnipDelayComboBox)

    // Global Hotkey (default Alt + Shift + S, verified available & never conflicts with Win + Shift + S)
    public uint HotkeyModifiers { get; set; } = 0x0001 | 0x0004; // MOD_ALT | MOD_SHIFT
    public uint HotkeyVirtualKey { get; set; } = 0x53; // 'S'
    public string HotkeyDisplay { get; set; } = "Alt + Shift + S";
    public bool StartWithWindows { get; set; } = true;

    // Remember last recording region (physical pixels)
    public int LastRegionX { get; set; } = 0;
    public int LastRegionY { get; set; } = 0;
    public int LastRegionWidth { get; set; } = 0;
    public int LastRegionHeight { get; set; } = 0;

    // Last used export preferences
    public double DefaultExportSpeed { get; set; } = 1.0;
    public double DefaultMaxSizeMb { get; set; } = 0; // 0 = unlimited, or 20 / 50 / 95 / custom

    // Text Extractor (OCR) & Color Picker preferences
    public bool OcrAutoCopyAllText { get; set; } = false;
    public bool OcrRemoveLineBreaks { get; set; } = false;
    public string ColorPickerFormat { get; set; } = "HEX"; // HEX, RGB, HSL

    // Migration bookkeeping
    public bool MigratedFromSnippingTool { get; set; } = false;
    public string MigrationNote { get; set; } = "";
}
