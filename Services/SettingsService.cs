using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using SnippingToolPlus.Models;

namespace SnippingToolPlus.Services;

public static class SettingsService
{
    private static readonly string AppDataDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "SnippingToolPlus");

    private static readonly string SettingsFilePath = Path.Combine(AppDataDir, "settings.json");
    private static readonly JsonSerializerOptions s_jsonOptions = new() { WriteIndented = true };

    public static string TempRecordingsDir => Path.Combine(AppDataDir, "TempRecordings");

    public static AppSettings Current { get; private set; } = new();
    public static bool WasCreatedOnLoad { get; private set; }

    public static AppSettings Load()
    {
        Directory.CreateDirectory(AppDataDir);
        Directory.CreateDirectory(TempRecordingsDir);

        if (File.Exists(SettingsFilePath))
        {
            WasCreatedOnLoad = false;
            try
            {
                var json = File.ReadAllText(SettingsFilePath, Encoding.UTF8);
                Current = JsonSerializer.Deserialize<AppSettings>(json) ?? new AppSettings();
            }
            catch
            {
                Current = new AppSettings();
            }
        }
        else
        {
            WasCreatedOnLoad = true;
            Current = new AppSettings();
            EnsureDefaults(Current);
            TryMigrateFromSnippingTool(Current);
            Save();
        }

        EnsureDefaults(Current);
        return Current;
    }

    public static void Save()
    {
        try
        {
            Directory.CreateDirectory(AppDataDir);
            var json = JsonSerializer.Serialize(Current, s_jsonOptions);
            var tmpPath = SettingsFilePath + ".tmp";
            File.WriteAllText(tmpPath, json, Encoding.UTF8);
            File.Move(tmpPath, SettingsFilePath, overwrite: true);
        }
        catch { }
    }

    /// <summary>
    /// Removes stale temporary recordings and intermediate scratch files from TempRecordingsDir
    /// while preserving any explicitly protected paths or files currently locked by active sessions.
    /// </summary>
    public static void CleanupOldTempRecordings(TimeSpan? maxAge = null, params string?[] protectedPaths)
    {
        try
        {
            if (!Directory.Exists(TempRecordingsDir)) return;

            var protectedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in protectedPaths)
            {
                if (!string.IsNullOrWhiteSpace(p))
                {
                    try { protectedSet.Add(Path.GetFullPath(p)); } catch { }
                }
            }

            var nowUtc = DateTime.UtcNow;
            var mediaCutoff = maxAge ?? TimeSpan.FromHours(24);
            var scratchCutoff = TimeSpan.FromHours(2);
            if (mediaCutoff < scratchCutoff) scratchCutoff = mediaCutoff;

            foreach (var file in Directory.EnumerateFiles(TempRecordingsDir))
            {
                try
                {
                    var fullPath = Path.GetFullPath(file);
                    if (protectedSet.Contains(fullPath)) continue;

                    var name = Path.GetFileName(file);
                    TimeSpan cutoff;
                    if (name.StartsWith(".tmp_", StringComparison.OrdinalIgnoreCase) ||
                        name.StartsWith("concat_", StringComparison.OrdinalIgnoreCase) ||
                        name.StartsWith("passlog_", StringComparison.OrdinalIgnoreCase))
                    {
                        cutoff = scratchCutoff;
                    }
                    else if (name.StartsWith("seg_", StringComparison.OrdinalIgnoreCase) ||
                             name.StartsWith("Recording_", StringComparison.OrdinalIgnoreCase) ||
                             name.StartsWith("Trimmed_", StringComparison.OrdinalIgnoreCase) ||
                             name.StartsWith("preview_proxy_", StringComparison.OrdinalIgnoreCase))
                    {
                        cutoff = mediaCutoff;
                    }
                    else
                    {
                        continue;
                    }

                    if (nowUtc - File.GetLastWriteTimeUtc(file) >= cutoff)
                    {
                        File.Delete(file);
                    }
                }
                catch { }
            }
        }
        catch { }
    }

    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "SnippingToolPlus";

    public static bool IsAutoStartRegistered()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            return key?.GetValue(RunValueName) is string s && !string.IsNullOrWhiteSpace(s);
        }
        catch { return false; }
    }

    public static void SetAutoStart(bool enable)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            if (key == null) return;
            if (enable)
            {
                var exe = Environment.ProcessPath;
                if (!string.IsNullOrWhiteSpace(exe) && exe.EndsWith("SnippingToolPlus.exe", StringComparison.OrdinalIgnoreCase))
                {
                    key.SetValue(RunValueName, $"\"{exe}\" --tray");
                }
            }
            else
            {
                key.DeleteValue(RunValueName, throwOnMissingValue: false);
            }
        }
        catch { }
    }

    private static void EnsureDefaults(AppSettings s)
    {
        if (string.IsNullOrWhiteSpace(s.AutoSaveScreenshotsFolder))
        {
            var knownShots = GetKnownScreenshotsFolder();
            if (!string.IsNullOrWhiteSpace(knownShots) && Directory.Exists(knownShots))
            {
                s.AutoSaveScreenshotsFolder = knownShots;
            }
            else
            {
                var pics = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
                var shots = Path.Combine(pics, "Screenshots");
                s.AutoSaveScreenshotsFolder = Directory.Exists(shots) ? shots : pics;
            }
        }
        if (string.IsNullOrWhiteSpace(s.AutoSaveFolder))
        {
            var videos = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
            var screenRec = Path.Combine(videos, "Screen Recordings");
            s.AutoSaveFolder = Directory.Exists(screenRec) ? screenRec : videos;
        }
        if (string.IsNullOrWhiteSpace(s.LastSaveAsFolder))
        {
            s.LastSaveAsFolder = s.AutoSaveFolder;
        }
        s.ScreenshotCaptureMode = s.ScreenshotCaptureMode.HasValue
            ? Math.Clamp(s.ScreenshotCaptureMode.Value, 0, 3)
            : Math.Clamp(s.CaptureMode, 0, 3);

        s.RecordingCaptureMode = s.RecordingCaptureMode.HasValue
            ? Math.Clamp(s.RecordingCaptureMode.Value, 0, 2)
            : (s.CaptureMode == 3 ? 0 : Math.Clamp(s.CaptureMode, 0, 2));

        if (s.TargetFps is not (30 or 60 or 120))
        {
            s.TargetFps = 60;
        }
    }

    /// <summary>
    /// Migrates preferences from Windows Snipping Tool (Microsoft.ScreenSketch_8wekyb3d8bbwe):
    /// 1) System Dark/Light theme
    /// 2) PersistedPickerData (last Save As & Open folders)
    /// 3) Settings\settings.dat hive (when not exclusively locked by a running SnippingTool.exe)
    /// </summary>
    public static (bool success, string summary) TryMigrateFromSnippingTool(AppSettings target)
    {
        var notes = new List<string>();

        // 1. Windows Dark/Light theme
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key?.GetValue("AppsUseLightTheme") is int v)
            {
                target.DarkMode = v == 0;
                notes.Add($"佈景主題: {(target.DarkMode ? "深色" : "淺色")}");
            }
        }
        catch { }

        // 2. Snipping Tool PersistedPickerData (PIDL -> real folder path)
        try
        {
            const string pickerBase = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\SystemAppData\Microsoft.ScreenSketch_8wekyb3d8bbwe\PersistedPickerData\Microsoft.ScreenSketch_8wekyb3d8bbwe!App";
            using var saveKey = Registry.CurrentUser.OpenSubKey(pickerBase + @"\DefaultSaveFileSingle");
            if (saveKey?.GetValue("LastLocation") is byte[] savePidl)
            {
                var p = DecodePidlToPath(savePidl);
                if (!string.IsNullOrWhiteSpace(p) && Directory.Exists(p))
                {
                    target.LastSaveAsFolder = p;
                    notes.Add($"上次另存資料夾: {p}");
                }
            }

            using var openKey = Registry.CurrentUser.OpenSubKey(pickerBase + @"\DefaultOpenContainerSingle");
            if (openKey?.GetValue("LastLocation") is byte[] openPidl)
            {
                var p = DecodePidlToPath(openPidl);
                if (!string.IsNullOrWhiteSpace(p) && Directory.Exists(p))
                {
                    target.LastOpenFolder = p;
                    notes.Add($"上次開啟資料夾: {p}");
                }
            }
        }
        catch { }

        // 3. Read Snipping Tool's settings.dat (WinRT ApplicationData hive)
        var settingsDat = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            @"Packages\Microsoft.ScreenSketch_8wekyb3d8bbwe\Settings\settings.dat");

        bool hiveRead = false;
        bool screenshotFolderSynced = false;
        if (File.Exists(settingsDat))
        {
            try
            {
                var parsed = ParseSettingsDat(settingsDat);
                if (parsed.Count > 0)
                {
                    hiveRead = true;
                    screenshotFolderSynced = ApplySnippingToolHiveValues(parsed, target, notes);
                }
            }
            catch
            {
                // File is exclusively locked while SnippingTool.exe is running
                notes.Add("原版 settings.dat 目前被背景剪取工具鎖定（可關閉原版後於設定內一鍵重新匯入）");
            }
        }

        // Fallback: if no custom AutoSaveScreenshotsLocation was set in settings.dat, sync Windows' known Screenshots folder
        if (!screenshotFolderSynced)
        {
            var knownShots = GetKnownScreenshotsFolder();
            if (!string.IsNullOrWhiteSpace(knownShots) && Directory.Exists(knownShots))
            {
                target.AutoSaveScreenshotsFolder = knownShots;
                notes.Add($"截圖儲存位置: {knownShots}");
            }
        }

        target.MigratedFromSnippingTool = true;
        target.MigrationNote = string.Join("；", notes);
        return (hiveRead || notes.Count > 0, target.MigrationNote);
    }

    private static bool ApplySnippingToolHiveValues(Dictionary<string, object> parsed, AppSettings target, List<string> notes)
    {
        bool screenshotFolderSynced = false;

        bool TryGetBool(string[] keys, out bool val)
        {
            foreach (var k in keys)
            {
                if (parsed.TryGetValue(k, out var o) && o is bool b)
                {
                    val = b;
                    return true;
                }
            }
            val = false;
            return false;
        }

        bool TryGetStr(string[] keys, out string val)
        {
            foreach (var k in keys)
            {
                if (parsed.TryGetValue(k, out var o) && o is string s && !string.IsNullOrWhiteSpace(s))
                {
                    val = s;
                    return true;
                }
            }
            val = "";
            return false;
        }

        // Screenshot preferences (Snipping)
        if (TryGetBool(["AutoSaveCaptures", "AutoSaveScreenshots", "IsAutoSaveScreenshotsOn", "AutoSaveOriginalScreenshots"], out var autoSaveShots))
        {
            target.AutoSaveScreenshots = autoSaveShots;
            notes.Add($"自動儲存截圖: {(autoSaveShots ? "開" : "關")}");
        }
        if (TryGetStr(["AutoSaveScreenshotsLocation", "AutoSaveCapturesLocation"], out var rawShotLoc))
        {
            var resolvedShotLoc = ResolvePersistedStoragePath(rawShotLoc);
            if (!string.IsNullOrWhiteSpace(resolvedShotLoc) && Directory.Exists(resolvedShotLoc))
            {
                target.AutoSaveScreenshotsFolder = resolvedShotLoc;
                screenshotFolderSynced = true;
                notes.Add($"截圖儲存位置: {resolvedShotLoc}");
            }
        }
        if (TryGetBool(["AutoCopyToClipboard", "IsAutoCopyToClipboardOn", "AutoCopyScreenshots", "IsAutoCopyScreenshotsOn", "AutoCopyCaptures"], out var autoCopyShots))
        {
            target.AutoCopyScreenshots = autoCopyShots;
            notes.Add($"自動複製截圖: {(autoCopyShots ? "開" : "關")}");
        }
        if (TryGetBool(["ShowUnsavedScreenshotChangesConfirmations"], out var confirmShot))
        {
            target.ConfirmUnsavedScreenshotChanges = confirmShot;
            notes.Add($"要求儲存已編輯截圖: {(confirmShot ? "開" : "關")}");
        }

        // Screen Recording preferences
        if (TryGetBool(["AutoSaveScreenRecordings", "AutoSaveRecordings", "IsAutoSaveRecordingsOn"], out var autoSave))
        {
            target.AutoSaveRecordings = autoSave;
            notes.Add($"自動儲存錄影: {(autoSave ? "開" : "關")}");
        }
        if (TryGetStr(["AutoSaveRecordingsLocation"], out var rawRecLoc))
        {
            var resolvedRecLoc = ResolvePersistedStoragePath(rawRecLoc);
            if (!string.IsNullOrWhiteSpace(resolvedRecLoc) && Directory.Exists(resolvedRecLoc))
            {
                target.AutoSaveFolder = resolvedRecLoc;
                notes.Add($"錄影儲存位置: {resolvedRecLoc}");
            }
        }
        if (TryGetBool(["IsAutoCopyRecordingToClipboardOn", "AutoCopyRecordingToClipboard"], out var autoCopy))
        {
            target.AutoCopyRecordingToClipboard = autoCopy;
            notes.Add($"自動複製錄影: {(autoCopy ? "開" : "關")}");
        }
        if (TryGetBool(["IsSystemAudioIncludedInRecording", "IncludeSystemAudio"], out var sysAudio))
        {
            target.IncludeSystemAudioByDefault = sysAudio;
            notes.Add($"預設系統音訊: {(sysAudio ? "開" : "關")}");
        }
        if (TryGetBool(["IsMicrophoneIncludedInRecording", "IncludeMicrophone"], out var mic))
        {
            target.IncludeMicrophoneByDefault = mic;
            notes.Add($"預設麥克風: {(mic ? "開" : "關")}");
        }
        if (TryGetBool(["ShowUnsavedRecordingChangesConfirmations"], out var confirmRec))
        {
            target.ConfirmUnsavedRecordingChanges = confirmRec;
        }

        return screenshotFolderSynced;
    }

    /// <summary>
    /// Resolves a Snipping Tool AutoSave*Location value, which may be either a direct folder path
    /// or a WinRT PersistedStorageItemTable GUID (e.g. "{200818BD-...}") mapped to a Volume GUID FilePath.
    /// </summary>
    private static string? ResolvePersistedStoragePath(string rawValue)
    {
        var trimmed = rawValue.Trim().Trim('\0');
        if (string.IsNullOrWhiteSpace(trimmed)) return null;

        var direct = TranslateVolumeGuidPath(trimmed);
        if (Directory.Exists(direct)) return direct;

        // Look up WinRT PersistedStorageItemTable GUID in HKCU AppModel SystemAppData
        const string storageBase = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\SystemAppData\Microsoft.ScreenSketch_8wekyb3d8bbwe\PersistedStorageItemTable";
        string[] subTables = ["ManagedByApp", "MostRecentlyUsed"];
        string[] guidCandidates = trimmed.StartsWith('{')
            ? [trimmed, trimmed.Trim('{', '}')]
            : [trimmed, "{" + trimmed + "}"];

        foreach (var table in subTables)
        {
            foreach (var token in guidCandidates)
            {
                try
                {
                    using var key = Registry.CurrentUser.OpenSubKey($@"{storageBase}\{table}\{token}");
                    if (key?.GetValue("FilePath") is string fp && !string.IsNullOrWhiteSpace(fp))
                    {
                        var resolved = TranslateVolumeGuidPath(fp);
                        if (Directory.Exists(resolved)) return resolved;
                    }
                }
                catch { }
            }
        }

        return null;
    }

    private static string TranslateVolumeGuidPath(string path)
    {
        var p = path.Trim().Trim('\0');
        if (p.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase))
        {
            int endIdx = p.IndexOf("}\\", StringComparison.Ordinal);
            if (endIdx > 0)
            {
                string volPrefix = p.Substring(0, endIdx + 2);
                string rest = p.Substring(endIdx + 2);
                foreach (var drive in DriveInfo.GetDrives())
                {
                    try
                    {
                        var sb = new StringBuilder(128);
                        if (GetVolumeNameForVolumeMountPointW(drive.Name, sb, (uint)sb.Capacity) &&
                            string.Equals(sb.ToString(), volPrefix, StringComparison.OrdinalIgnoreCase))
                        {
                            return Path.Combine(drive.Name, rest);
                        }
                    }
                    catch { }
                }
            }
        }

        if (p.StartsWith(@"\\?\", StringComparison.Ordinal) && p.Length > 6 && p[5] == ':')
        {
            return p.Substring(4);
        }

        return p;
    }

    private static string? GetKnownScreenshotsFolder()
    {
        try
        {
            var folderId = new Guid("B7BEDE81-DF94-4682-A7D8-57A52620B86F"); // FOLDERID_Screenshots
            if (SHGetKnownFolderPath(ref folderId, 0, IntPtr.Zero, out IntPtr ppszPath) == 0 && ppszPath != IntPtr.Zero)
            {
                try
                {
                    return Marshal.PtrToStringUni(ppszPath);
                }
                finally
                {
                    Marshal.FreeCoTaskMem(ppszPath);
                }
            }
        }
        catch { }
        return null;
    }

    /// <summary>
    /// Minimal read-only WinRT settings.dat (REGF hive) value parser.
    /// Reads WinRT LocalSettings values (types 0x104..0x10C) without modifying the hive.
    /// </summary>
    private static Dictionary<string, object> ParseSettingsDat(string path)
    {
        var result = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        byte[] data;
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            data = new byte[fs.Length];
            fs.ReadExactly(data);
        }

        int pos = 4096;
        while (pos < data.Length - 32)
        {
            if (data[pos] == (byte)'v' && data[pos + 1] == (byte)'k')
            {
                ushort nameLen = BitConverter.ToUInt16(data, pos + 2);
                uint dataLen = BitConverter.ToUInt32(data, pos + 4);
                uint dataOff = BitConverter.ToUInt32(data, pos + 8);
                uint dataType = BitConverter.ToUInt32(data, pos + 12);

                if (nameLen > 0 && nameLen < 256 && pos + 20 + nameLen <= data.Length)
                {
                    var name = Encoding.ASCII.GetString(data, pos + 20, nameLen);
                    bool inline = (dataLen & 0x80000000) != 0;
                    int dlen = (int)(dataLen & 0x7FFFFFFF);
                    byte[] raw = Array.Empty<byte>();
                    if (inline && dlen <= 4)
                    {
                        raw = BitConverter.GetBytes(dataOff).Take(dlen).ToArray();
                    }
                    else if (!inline && dlen > 0 && dlen < 65536 && 4096L + dataOff + 4 + dlen <= data.Length)
                    {
                        raw = new byte[dlen];
                        Buffer.BlockCopy(data, (int)(4096 + dataOff + 4), raw, 0, dlen);
                    }

                    if (dataType == 0x10B && raw.Length >= 1) // WinRT Boolean
                        result[name] = raw[0] != 0;
                    else if ((dataType == 0x104 || dataType == 0x105) && raw.Length >= 4) // Int32/UInt32
                        result[name] = BitConverter.ToInt32(raw, 0);
                    else if (dataType == 0x10C && raw.Length >= 8) // WinRT String (UTF-16LE + 8-byte FILETIME)
                    {
                        int strBytes = (raw.Length - 8) & ~1;
                        result[name] = Encoding.Unicode.GetString(raw, 0, strBytes).TrimEnd('\0');
                    }
                }
            }
            pos += 4;
        }
        return result;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool SHGetPathFromIDListW(IntPtr pidl, StringBuilder pszPath);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHGetKnownFolderPath(ref Guid rfid, uint dwFlags, IntPtr hToken, out IntPtr ppszPath);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumeNameForVolumeMountPointW(string lpszVolumeMountPoint, StringBuilder lpszVolumeName, uint cchBufferLength);

    private static string? DecodePidlToPath(byte[] pidlBytes)
    {
        if (pidlBytes.Length < 4) return null;
        var ptr = Marshal.AllocHGlobal(pidlBytes.Length);
        try
        {
            Marshal.Copy(pidlBytes, 0, ptr, pidlBytes.Length);
            var sb = new StringBuilder(1024);
            if (SHGetPathFromIDListW(ptr, sb))
                return sb.ToString();
            return null;
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }
}
