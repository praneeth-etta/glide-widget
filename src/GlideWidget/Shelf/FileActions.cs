using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;

namespace GlideWidget.Shelf;

/// <summary>
/// File operations for the shelf. Copy, move and delete go through the Windows shell
/// (SHFileOperation), so they show its progress, conflict and Recycle Bin behavior and
/// can be undone from Explorer.
/// </summary>
internal static class FileActions
{
    private const string PreferredDropEffect = "Preferred DropEffect";
    private const int DropEffectCopy = 1;
    private const int DropEffectMove = 2;

    /// <summary>Opens a file with its default app. Returns an error message, or null.</summary>
    public static string? Open(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            Log.Info($"shelf opened {path}");
            return null;
        }
        catch (Win32Exception ex)
        {
            Log.Warn($"shelf couldn't open {path}: {ex.Message}");
            return $"Couldn't open {Path.GetFileName(path)}: {ex.Message}";
        }
    }

    public static void ShowInExplorer(string path)
    {
        Process.Start("explorer.exe", $"/select,\"{path}\"");
        Log.Info($"shelf showed {path} in Explorer");
    }

    public static void ShowProperties(IntPtr owner, string path)
    {
        SHObjectProperties(owner, SHOP_FILEPATH, path, null);
        Log.Info($"shelf opened properties of {path}");
    }

    /// <summary>Sends items to the Recycle Bin. Windows warns first if one can't be recycled.</summary>
    public static Task<bool> RecycleAsync(IntPtr owner, IReadOnlyList<string> paths)
    {
        Log.Info($"shelf recycling {paths.Count} item(s)");
        return ShellOperationAsync(owner, FO_DELETE, paths, null,
            FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_WANTNUKEWARNING);
    }

    /// <summary>Puts items on the clipboard the way Explorer does, so they paste anywhere.</summary>
    public static string? CopyToClipboard(IReadOnlyList<string> paths, bool cut)
    {
        var data = new DataObject();
        data.SetData(DataFormats.FileDrop, paths.ToArray());
        data.SetData(PreferredDropEffect, new MemoryStream(BitConverter.GetBytes(cut ? DropEffectMove : DropEffectCopy)));
        try
        {
            Clipboard.SetDataObject(data, copy: true);
            Log.Info($"shelf {(cut ? "cut" : "copied")} {paths.Count} item(s)");
            return null;
        }
        catch (COMException ex)
        {
            Log.Warn($"shelf clipboard busy: {ex.Message}");
            return "The clipboard is busy; try again.";
        }
    }

    public static bool ClipboardHasFiles()
    {
        try
        {
            return Clipboard.ContainsFileDropList();
        }
        catch (COMException)
        {
            return false;
        }
    }

    /// <summary>
    /// Pastes clipboard files into <paramref name="folder"/>: moved if they were cut,
    /// otherwise copied (as "name - Copy" when pasted next to themselves).
    /// Returns an error message, or null.
    /// </summary>
    public static async Task<string?> PasteAsync(IntPtr owner, string folder)
    {
        string[] paths;
        bool move;
        try
        {
            if (Clipboard.GetDataObject() is not IDataObject data || data.GetData(DataFormats.FileDrop) is not string[] files)
                return "There are no files on the clipboard.";
            paths = files;
            move = data.GetData(PreferredDropEffect) is MemoryStream effect
                && effect.Length >= 4
                && (BitConverter.ToInt32(effect.ToArray(), 0) & DropEffectMove) != 0;
        }
        catch (COMException)
        {
            return "The clipboard is busy; try again.";
        }

        if (move && paths.All(p => string.Equals(Path.GetDirectoryName(p), folder, StringComparison.OrdinalIgnoreCase)))
            return null; // Cut and pasted back into the same folder: nothing to do.

        Log.Info($"shelf pasting {paths.Length} item(s) into {folder} ({(move ? "move" : "copy")})");
        var ok = await ShellOperationAsync(owner, move ? FO_MOVE : FO_COPY, paths, folder,
            FOF_ALLOWUNDO | FOF_RENAMEONCOLLISION | FOF_NOCONFIRMMKDIR);
        if (ok && move)
        {
            // Like Explorer: once cut files are moved, they're no longer on the clipboard.
            try { Clipboard.Clear(); } catch (COMException) { }
        }
        return null;
    }

    /// <summary>Renames a file or folder in place. Returns an error message, or null.</summary>
    public static string? Rename(string path, string newName)
    {
        newName = newName.Trim();
        if (newName.Length == 0 || newName == Path.GetFileName(path))
            return null;
        if (newName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return "A name can't contain any of these characters: \\ / : * ? \" < > |";

        var target = Path.Combine(Path.GetDirectoryName(path)!, newName);
        var caseOnly = string.Equals(target, path, StringComparison.OrdinalIgnoreCase);
        if (!caseOnly && (File.Exists(target) || Directory.Exists(target)))
            return $"There's already an item named {newName}.";
        try
        {
            if (Directory.Exists(path))
                Directory.Move(path, target);
            else
                File.Move(path, target);
            Log.Info($"shelf renamed {path} to {newName}");
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"shelf rename of {path} failed: {ex.Message}");
            return $"Couldn't rename: {ex.Message}";
        }
    }

    /// <summary>Creates "New folder", or "New folder (2)" and so on if taken. Returns its path.</summary>
    public static string NewFolder(string parent)
    {
        var path = Path.Combine(parent, "New folder");
        for (var n = 2; Directory.Exists(path) || File.Exists(path); n++)
            path = Path.Combine(parent, $"New folder ({n})");
        Directory.CreateDirectory(path);
        Log.Info($"shelf created {path}");
        return path;
    }

    /// <summary>
    /// Runs a shell file operation on its own STA thread, so its progress dialog
    /// doesn't freeze the panel. True if it completed without being aborted.
    /// </summary>
    private static Task<bool> ShellOperationAsync(IntPtr owner, uint operation, IReadOnlyList<string> from, string? to, ushort flags)
    {
        var done = new TaskCompletionSource<bool>();
        var thread = new Thread(() =>
        {
            var op = new SHFILEOPSTRUCT
            {
                hwnd = owner,
                wFunc = operation,
                // Both lists are double-null-terminated.
                pFrom = string.Join('\0', from) + "\0\0",
                pTo = to is null ? null : to + "\0\0",
                fFlags = flags,
            };
            var result = SHFileOperation(ref op);
            if (result != 0)
                Log.Warn($"shell file operation {operation} failed with 0x{result:X}");
            done.SetResult(result == 0 && !op.fAnyOperationsAborted);
        })
        {
            IsBackground = true,
            Name = "shell file operation",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task;
    }

    private const uint FO_MOVE = 1;
    private const uint FO_COPY = 2;
    private const uint FO_DELETE = 3;
    private const ushort FOF_RENAMEONCOLLISION = 0x0008;
    private const ushort FOF_NOCONFIRMATION = 0x0010;
    private const ushort FOF_ALLOWUNDO = 0x0040;
    private const ushort FOF_NOCONFIRMMKDIR = 0x0200;
    private const ushort FOF_WANTNUKEWARNING = 0x4000;
    private const uint SHOP_FILEPATH = 2;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCT
    {
        public IntPtr hwnd;
        public uint wFunc;
        public string pFrom;
        public string? pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperation(ref SHFILEOPSTRUCT lpFileOp);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool SHObjectProperties(IntPtr hwnd, uint shopObjectType, string pszObjectName, string? pszPropertyPage);
}
