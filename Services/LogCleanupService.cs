using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.VisualBasic.FileIO;

namespace FFLogsPlugin.Services;

public readonly record struct LogCleanupResult(int RecycledFiles, long RecycledBytes);

public static class LogCleanupService
{
    public static Task<LogCleanupResult> RecycleOldLogsAsync(string directory, int retentionDays)
    {
        return Task.Run(() =>
        {
            if (retentionDays < 1)
                throw new ArgumentOutOfRangeException(nameof(retentionDays));
            if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
                throw new DirectoryNotFoundException("Set a valid default ACT log folder first.");

            var cutoff = DateTime.Now.AddDays(-retentionDays);
            var recycledFiles = 0;
            long recycledBytes = 0;
            var files = Directory.EnumerateFiles(directory, "*.log", System.IO.SearchOption.TopDirectoryOnly)
                .Select(path => new FileInfo(path))
                .ToList();
            var newestLog = files.OrderByDescending(file => file.LastWriteTimeUtc).FirstOrDefault()?.FullName;
            foreach (var file in files)
            {
                try
                {
                    // The newest log may still be ACT's active output. Never move it,
                    // even if a bad system timestamp makes it appear older than the cutoff.
                    if (string.Equals(file.FullName, newestLog, StringComparison.OrdinalIgnoreCase)
                        || file.LastWriteTime >= cutoff || file.IsReadOnly)
                        continue;

                    var length = file.Length;
                    FileSystem.DeleteFile(file.FullName, UIOption.OnlyErrorDialogs,
                        RecycleOption.SendToRecycleBin);
                    recycledFiles++;
                    recycledBytes += length;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Plugin.Log.Warning($"Could not recycle old ACT log {file.FullName}: {ex.Message}");
                }
            }

            return new LogCleanupResult(recycledFiles, recycledBytes);
        });
    }
}
