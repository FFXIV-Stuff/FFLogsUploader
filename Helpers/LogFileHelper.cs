using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace FFLogsPlugin.Helpers;

/// <summary>
/// Utility methods for finding and reading FFXIV log files.
/// Extracted from MainWindow to keep UI code separate from file system logic.
/// </summary>
public static class LogFileHelper
{
    /// <summary>
    /// Attempts to auto-detect the ACT FFXIV log directory at the standard path.
    /// Returns empty string if not found.
    /// </summary>
    public static string AutoDetectLogDirectory()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var actLogs = Path.Combine(appData, "Advanced Combat Tracker", "FFXIVLogs");

        if (ContainsLogFiles(actLogs))
            return actLogs;

        var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var iinactCandidates = new[]
        {
            Path.Combine(documents, "IINACT"),
            Path.Combine(documents, "IINACT", "FFXIVLogs"),
            Path.Combine(appData, "IINACT"),
            Path.Combine(localAppData, "IINACT")
        };
        foreach (var candidate in iinactCandidates)
        {
            if (ContainsLogFiles(candidate))
                return candidate;
        }

        return string.Empty;
    }

    private static bool ContainsLogFiles(string path)
    {
        if (!Directory.Exists(path))
            return false;

        try
        {
            return Directory.EnumerateFiles(path, "*.log", SearchOption.TopDirectoryOnly).Any();
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Validates that a path points to (or is inside) an FFXIVLogs directory
    /// that contains at least one .log file.
    /// </summary>
    public static bool IsValidLogPath(string path)
    {
        if (string.IsNullOrEmpty(path))
            return false;

        var directoryToCheck = path;
        if (File.Exists(path))
            directoryToCheck = Path.GetDirectoryName(path) ?? path;

        var directoryName = Path.GetFileName(directoryToCheck.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (!directoryName.Equals("FFXIVLogs", StringComparison.OrdinalIgnoreCase)
            && !directoryName.Equals("IINACT", StringComparison.OrdinalIgnoreCase))
            return false;

        return ContainsLogFiles(directoryToCheck);
    }

    /// <summary>
    /// If the path is a file, returns its parent directory. Otherwise returns the path as-is.
    /// </summary>
    public static string GetDirectoryFromPath(string path)
    {
        if (string.IsNullOrEmpty(path))
            return path;

        if (File.Exists(path))
            return Path.GetDirectoryName(path) ?? path;

        return path;
    }

    /// <summary>
    /// If the path is a directory, returns the most recently modified .log file in it.
    /// If already a file, returns the path as-is.
    /// </summary>
    public static string GetLatestLogFileFromPath(string path)
    {
        if (string.IsNullOrEmpty(path))
            return path;

        if (File.Exists(path))
            return path;

        if (Directory.Exists(path))
        {
            try
            {
                var files = Directory.GetFiles(path, "*.log");
                if (files.Length > 0)
                {
                    return files
                        .Select(f => new FileInfo(f))
                        .OrderByDescending(fi => fi.LastWriteTime)
                        .First()
                        .FullName;
                }
            }
            catch { }
        }

        return path;
    }

    public static async Task<string[]> ReadAllLinesSharedAsync(string path)
    {
        var lines = new List<string>();
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(fs);
        
        string? line;
        while ((line = await reader.ReadLineAsync()) != null)
        {
            lines.Add(line);
        }
        
        return lines.ToArray();
    }

    public static async Task<(List<string> lines, long newPosition)> ReadNewLinesSharedAsync(string logPath, long position)
    {
        var lines = new List<string>();
        var newPosition = position;
        
        try
        {
            using var stream = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            
            if (stream.Length < position)
            {
                newPosition = 0;
                Plugin.Log.Debug("[LogFileHelper] File truncated, resetting position");
            }
            
            stream.Seek(newPosition, SeekOrigin.Begin);
            
            using var reader = new StreamReader(stream, Encoding.UTF8);
            string? line;
            while ((line = await reader.ReadLineAsync()) != null)
            {
                var cleanLine = line.Replace("\0", "").Trim();
                if (!string.IsNullOrEmpty(cleanLine))
                    lines.Add(cleanLine);
            }
            
            newPosition = stream.Position;
        }
        catch (Exception ex)
        {
            Plugin.Log.Debug($"[LogFileHelper] Read error: {ex.Message}");
        }
        
        return (lines, newPosition);
    }
}
