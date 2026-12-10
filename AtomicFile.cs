using System;
using System.IO;
using System.Text;

namespace RadianceCascadesTML;

/// <summary>
/// Crash-safe writes for the JSON files that hold user edits (materials, quality, sky
/// presets, sky settings, biome styles). Each of them is a single small file under
/// ModConfigs that nobody backs up, so a save must never be able to destroy the previous
/// good copy and a load must never let the defaults replace an unreadable one.
/// </summary>
internal static class AtomicFile
{
    /// <summary>Write through a sibling .tmp file and rename, so a crash or power loss can
    /// never truncate the previous good file.</summary>
    internal static void Write(string path, string text)
    {
        string tmp = path + ".tmp";
        try
        {
            // Encode first, then write the bytes through a FileStream and force them to disk
            // BEFORE the rename. File.WriteAllText only empties the managed encoder buffer, so a
            // power loss right after it could leave a zero-length .tmp that the rename then
            // promoted over the user's only good copy - the exact failure this class exists for.
            byte[] bytes = Encoding.UTF8.GetBytes(text);
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(flushToDisk: true);
            }
            File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmp))
            {
                try { File.Delete(tmp); } catch { }
            }
        }
    }

    /// <summary>Move an unreadable file aside so the next save cannot silently replace
    /// the only copy. Returns the quarantine path, or null when the file is absent or the
    /// move failed.</summary>
    internal static string Quarantine(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            // Millisecond stamp: a second-resolution name collided when two unreadable loads (or
            // two mods' configs) happened inside the same second, and the second move then
            // overwrote the first backup - i.e. destroyed the copy it was supposed to preserve.
            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff");
            string bad = path + ".corrupt-" + stamp;
            // Even a millisecond can repeat (a stale backup from a previous run, a forced clock).
            // Never overwrite: append an increasing suffix until the name is free.
            for (int n = 1; File.Exists(bad); n++)
                bad = path + ".corrupt-" + stamp + "-" + n.ToString();
            File.Move(path, bad, overwrite: true);
            return bad;
        }
        catch { return null; }
    }

    /// <summary>
    /// What to do when a config exists but could not be loaded: move it aside so the caller
    /// may write a fresh one, and say so. Returns true when the caller must NOT save for the
    /// rest of the session - the file is still at <paramref name="path"/> because it could not
    /// be moved, so a save would replace the user's only copy.
    /// </summary>
    /// <param name="what">Label for the log, e.g. "quality config".</param>
    internal static bool QuarantineUnreadable(string path, string what, Exception error, Action<string> warn)
    {
        string moved = Quarantine(path);
        if (moved != null)
        {
            warn($"{what} is corrupt; moved to {Path.GetFileName(moved)} ({error.Message})");
            return false;
        }
        // Quarantine also answers null for a file that is not there any more; nothing left to protect.
        if (!File.Exists(path))
        {
            warn($"{what} load failed ({error.Message})");
            return false;
        }
        warn($"{what} load failed ({error.Message}); could not quarantine {path} - saving is disabled for this session");
        return true;
    }
}
