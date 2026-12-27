using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using MaiTape.Core.System;

namespace MaiTape.Core.State;

public sealed class ClipsLibraryService
{
    private static readonly string[] SupportedExtensions = [".mp4", ".mkv"];

    public IReadOnlyList<ClipItem> LoadClips(string outputDirectory)
    {
        if (string.IsNullOrWhiteSpace(outputDirectory) || !Directory.Exists(outputDirectory))
        {
            return Array.Empty<ClipItem>();
        }

        try
        {
            var dir = new DirectoryInfo(outputDirectory);
            return dir.EnumerateFiles("*", SearchOption.TopDirectoryOnly)
                .Where(f => SupportedExtensions.Contains(f.Extension, StringComparer.OrdinalIgnoreCase))
                .OrderByDescending(f => f.LastWriteTime)
                .Take(100)
                .Select(f => new ClipItem
                {
                    FilePath = f.FullName,
                    FileName = f.Name,
                    SizeBytes = f.Length,
                    LastModified = f.LastWriteTime
                })
                .ToList();
        }
        catch
        {
            return Array.Empty<ClipItem>();
        }
    }

    public static void OpenFolder(string outputDirectory)
    {
        if (string.IsNullOrWhiteSpace(outputDirectory)) return;
        Directory.CreateDirectory(outputDirectory);

        if (TryFocusOpenExplorerFolder(outputDirectory))
        {
            return;
        }

        Process.Start(new ProcessStartInfo
        {
            FileName = outputDirectory,
            UseShellExecute = true
        });
    }

    public static void OpenClip(ClipItem clip)
    {
        if (!File.Exists(clip.FilePath)) return;
        Process.Start(new ProcessStartInfo
        {
            FileName = clip.FilePath,
            UseShellExecute = true
        });
    }

    public static void RevealInExplorer(ClipItem clip)
        => RevealInExplorer(clip.FilePath);

    public static void RevealInExplorer(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return;

        if (!File.Exists(filePath))
        {
            string? parent = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrWhiteSpace(parent) && Directory.Exists(parent))
            {
                OpenFolder(parent);
            }
            return;
        }

        string? parentDir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrWhiteSpace(parentDir) && TryFocusOpenExplorerFolder(parentDir, filePath))
        {
            return;
        }

        nint pidl = NativeMethods.ILCreateFromPathW(filePath);
        if (pidl != 0)
        {
            try
            {
                if (NativeMethods.SHOpenFolderAndSelectItems(pidl, 0, null, 0) == 0)
                {
                    return;
                }
            }
            finally
            {
                NativeMethods.ILFree(pidl);
            }
        }

        Process.Start(new ProcessStartInfo
        {
            FileName = "explorer.exe",
            Arguments = $"/select,\"{filePath}\"",
            UseShellExecute = true
        });
    }

    private static bool TryFocusOpenExplorerFolder(string folderPath, string? fileToSelect = null)
    {
        string targetNormalized = NormalizeFolderPath(folderPath);
        if (string.IsNullOrEmpty(targetNormalized))
        {
            return false;
        }

        object? shellObj = null;
        object? windowsObj = null;
        try
        {
            Type? shellType = Type.GetTypeFromProgID("Shell.Application");
            if (shellType is null)
            {
                return false;
            }

            shellObj = Activator.CreateInstance(shellType);
            if (shellObj is null)
            {
                return false;
            }

            dynamic shell = shellObj;
            windowsObj = shell.Windows();
            if (windowsObj is null)
            {
                return false;
            }

            dynamic windows = windowsObj;
            int count = (int)windows.Count;
            for (int i = 0; i < count; i++)
            {
                object? winObj = null;
                try
                {
                    winObj = windows.Item(i);
                    if (winObj is null) continue;

                    dynamic win = winObj;
                    string? fullName = win.FullName as string;
                    if (string.IsNullOrWhiteSpace(fullName) ||
                        !fullName.EndsWith("explorer.exe", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    string? currentPath = ResolveExplorerWindowPath(win);
                    if (string.IsNullOrWhiteSpace(currentPath) ||
                        !string.Equals(NormalizeFolderPath(currentPath), targetNormalized, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (!string.IsNullOrWhiteSpace(fileToSelect) && File.Exists(fileToSelect))
                    {
                        TrySelectItemInExplorer(win, fileToSelect);
                    }

                    nint hwnd = new((long)win.HWND);
                    if (hwnd != 0)
                    {
                        _ = NativeMethods.AllowSetForegroundWindow(NativeMethods.ASFW_ANY);
                        if (NativeMethods.IsIconic(hwnd))
                        {
                            _ = NativeMethods.ShowWindow(hwnd, NativeMethods.SW_RESTORE);
                        }

                        _ = NativeMethods.BringWindowToTop(hwnd);
                        _ = NativeMethods.SetForegroundWindow(hwnd);
                        return true;
                    }
                }
                catch
                {
                    // Ignorar ventanas de Shell transitorias o cerradas durante la enumeración.
                }
                finally
                {
                    ReleaseCom(winObj);
                }
            }
        }
        catch
        {
            return false;
        }
        finally
        {
            ReleaseCom(windowsObj);
            ReleaseCom(shellObj);
        }

        return false;
    }

    private static string? ResolveExplorerWindowPath(dynamic win)
    {
        object? docObj = null;
        object? folderObj = null;
        object? selfObj = null;
        try
        {
            docObj = win.Document;
            if (docObj is not null)
            {
                dynamic doc = docObj;
                folderObj = doc.Folder;
                if (folderObj is not null)
                {
                    dynamic folder = folderObj;
                    selfObj = folder.Self;
                    if (selfObj is not null)
                    {
                        dynamic self = selfObj;
                        string? path = self.Path as string;
                        if (!string.IsNullOrWhiteSpace(path))
                        {
                            return path;
                        }
                    }
                }
            }
        }
        catch
        {
            // Fallback a LocationURL si Document/Folder no responde.
        }
        finally
        {
            ReleaseCom(selfObj);
            ReleaseCom(folderObj);
            ReleaseCom(docObj);
        }

        try
        {
            string? url = win.LocationURL as string;
            if (!string.IsNullOrWhiteSpace(url) &&
                url.StartsWith("file:///", StringComparison.OrdinalIgnoreCase) &&
                Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
            {
                return uri.LocalPath;
            }
        }
        catch
        {
            // Ignorar URLs no válidas.
        }

        return null;
    }

    private static void TrySelectItemInExplorer(dynamic win, string filePath)
    {
        object? docObj = null;
        object? folderObj = null;
        object? itemObj = null;
        try
        {
            docObj = win.Document;
            if (docObj is null) return;

            dynamic doc = docObj;
            folderObj = doc.Folder;
            if (folderObj is null) return;

            dynamic folder = folderObj;
            string fileName = Path.GetFileName(filePath);
            itemObj = folder.ParseName(fileName);
            if (itemObj is not null)
            {
                // SVSI_SELECT (0x1) | SVSI_DESELECTOTHERS (0x4) | SVSI_ENSUREVISIBLE (0x8) | SVSI_FOCUSED (0x10)
                doc.SelectItem(itemObj, 0x1D);
            }
        }
        catch
        {
            // Si la carpeta aún no refrescó el archivo recién creado, al menos enfocamos la ventana existente.
        }
        finally
        {
            ReleaseCom(itemObj);
            ReleaseCom(folderObj);
            ReleaseCom(docObj);
        }
    }

    private static string NormalizeFolderPath(string path)
    {
        try
        {
            return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
    }

    private static void ReleaseCom(object? obj)
    {
        if (obj is not null && Marshal.IsComObject(obj))
        {
            Marshal.ReleaseComObject(obj);
        }
    }

    public static bool CopyClipToClipboard(ClipItem clip)
        => CopyFileToClipboard(clip.FilePath);

    public static bool CopyFileToClipboard(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return false;
        }

        bool CopyCore()
        {
            var files = new StringCollection { filePath };
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    Clipboard.SetFileDropList(files);
                    return true;
                }
                catch (COMException) when (attempt < 2)
                {
                    Thread.Sleep(30);
                }
                catch
                {
                    return false;
                }
            }

            return false;
        }

        try
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is not null && !dispatcher.CheckAccess())
            {
                return dispatcher.Invoke(CopyCore);
            }

            return CopyCore();
        }
        catch
        {
            return false;
        }
    }

    public static bool DeleteClip(ClipItem clip)
    {
        try
        {
            if (File.Exists(clip.FilePath))
            {
                File.Delete(clip.FilePath);
            }
            return true;
        }
        catch
        {
            return false;
        }
    }
}
