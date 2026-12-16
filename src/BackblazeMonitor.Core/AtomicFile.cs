using System.Text;

namespace BackblazeMonitor.Core;

/// <summary>
/// Writes a file so that a full disk or a power cut never leaves it cut: the text goes to a neighbouring
/// .tmp, then replaces the target in one step. The previous copy stays whole until the new one is complete.
/// </summary>
public static class AtomicFile
{
    private static readonly object Gate = new();

    /// <summary>The temporary neighbour of <paramref name="path"/>: one per process, so two processes never share it.</summary>
    public static string TempPath(string path) => $"{path}.{Environment.ProcessId}.tmp";

    /// <summary>Writes <paramref name="text"/> to <paramref name="path"/>. Throws on failure, the target untouched.</summary>
    public static void WriteAllText(string path, string text, Encoding encoding)
    {
        // One write at a time in this process: the threads share the temporary name
        lock (Gate)
        {
            Write(path, text, encoding);
            DeleteOrphans(path);
        }
    }

    // Left by a process killed between the write and the move
    private static void DeleteOrphans(string path)
    {
        try
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(path))!;
            foreach (var f in Directory.EnumerateFiles(dir, Path.GetFileName(path) + ".*.tmp"))
            {
                if (File.GetLastWriteTimeUtc(f) < DateTime.UtcNow.AddDays(-1)) File.Delete(f);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Retried at the next write
        }
    }

    private static void Write(string path, string text, Encoding encoding)
    {
        var tmp = TempPath(path);
        try
        {
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var w = new StreamWriter(fs, encoding))
            {
                w.Write(text);
                w.Flush();
                fs.Flush(flushToDisk: true); // before the rename: otherwise a power cut can leave the new name on empty content
            }

            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            try
            {
                File.Delete(tmp);
            }
            catch
            {
                // Nothing more to clean
            }

            throw;
        }
    }

    /// <summary>One line per item, each ended by the platform line break, like <see cref="File.WriteAllLines(string, IEnumerable{string})"/>.</summary>
    public static void WriteAllLines(string path, IEnumerable<string> lines)
    {
        var sb = new StringBuilder();
        foreach (var line in lines) sb.Append(line).Append(Environment.NewLine);
        WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
    }
}
