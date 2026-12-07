using System;
using System.IO;
using System.Threading.Tasks;

namespace FFLogsPlugin.Services;

public readonly record struct LogCleanupResult(int DeletedFiles, long DeletedBytes);

public static class LogCleanupService
{
    public static Task<LogCleanupResult> DeleteOldLogsAsync(string directory, int retentionDays)
    {
        return Task.Run(() =>
        {
            if (retentionDays < 1)
                throw new ArgumentOutOfRangeException(nameof(retentionDays));
            if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
                throw new DirectoryNotFoundException("Set a valid default ACT log folder first.");

            var cutoff = DateTime.Now.AddDays(-retentionDays);
            var deletedFiles = 0;
            long deletedBytes = 0;
            foreach (var path in Directory.EnumerateFiles(directory, "*.log", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    var file = new FileInfo(path);
                    if (file.LastWriteTime >= cutoff || file.IsReadOnly)
                        continue;

                    var length = file.Length;
                    file.Delete();
                    deletedFiles++;
                    deletedBytes += length;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Plugin.Log.Warning($"Could not delete old ACT log {path}: {ex.Message}");
                }
            }

            return new LogCleanupResult(deletedFiles, deletedBytes);
        });
    }
}
