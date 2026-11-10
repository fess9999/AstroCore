using System.IO;

namespace AstroCore.Persistence;

/// <summary>
/// Shared on-disk mechanics for a plugin's JSON state files: where they live, the
/// write-temp-then-atomic-rename commit, recovery from a leftover .tmp whose rename
/// failed, and the persistence log both of those write to when something goes wrong.
///
/// Extracted from AutoPolarAlign on 2026-09-29; one instance per plugin, rooted at
/// %LocalAppData%\NINA\&lt;appName&gt;.
/// </summary>
public sealed class JsonFile
{
    public JsonFile(string appName) => Dir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "NINA", appName);

    private JsonFile(string dir, bool _) => Dir = dir;

    /// <summary>
    /// A store rooted at <paramref name="dir"/> instead of %LocalAppData%\NINA\&lt;appName&gt;,
    /// e.g. a temp folder so a test suite never touches the user's real files.
    /// </summary>
    public static JsonFile AtDirectory(string dir) => new(dir, true);

    /// <summary>%LocalAppData%\NINA\&lt;appName&gt; (or the <see cref="AtDirectory"/> folder) — home of the plugin's JSON files and logs\.</summary>
    public string Dir { get; }

    public string PathOf(string fileName) => Path.Combine(Dir, fileName);

    public static string TmpOf(string path) => path + ".tmp";

    /// <summary>
    /// Candidate payloads for <paramref name="path"/>, best first. A leftover .tmp newer
    /// than the committed file means a previous <see cref="TryWrite"/>'s write succeeded
    /// but its atomic rename didn't (seen for real on the imaging PC 2026-07-10 and again all
    /// through 2026-08-31, where every rename failed with UnauthorizedAccessException), so
    /// the .tmp holds the newer truth and is offered first. The caller tries each in turn,
    /// skipping any that won't deserialize, so a corrupt .tmp costs nothing.
    /// </summary>
    public List<(string Json, bool FromTmp)> ReadCandidates(string path)
    {
        var candidates = new List<(string, bool)>();
        var tmp = TmpOf(path);

        try
        {
            if (File.Exists(tmp) &&
                (!File.Exists(path) || File.GetLastWriteTimeUtc(tmp) > File.GetLastWriteTimeUtc(path)))
                candidates.Add((File.ReadAllText(tmp), true));
        }
        catch { /* unreadable .tmp — the committed file below is the fallback */ }

        try
        {
            if (File.Exists(path)) candidates.Add((File.ReadAllText(path), false));
        }
        catch (Exception ex)
        {
            Log($"Read of {Path.GetFileName(path)} failed: {ex.GetType().Name}: {ex.Message}");
        }

        return candidates;
    }

    /// <summary>
    /// Promote a recovered .tmp to the committed file so the next load doesn't need the
    /// recovery path again. Best-effort: if the rename is what was failing in the first
    /// place it will fail again, and the caller already holds the correct state in memory.
    /// </summary>
    public static void TryCommitTmp(string path)
    {
        try { File.Move(TmpOf(path), path, overwrite: true); } catch { }
    }

    /// <summary>
    /// Delays between rename attempts. Their sum (0.75 s) bounds how long a denied save
    /// blocks — saves can run on the UI thread — before the in-place fallback.
    /// </summary>
    public static IReadOnlyList<int> RenameRetryDelaysMs { get; } = new[] { 50, 100, 200, 400 };

    /// <summary>
    /// Commit <paramref name="json"/> to <paramref name="path"/> via a temp file and an
    /// atomic rename — an interleaved concurrent write or a mid-write crash can only
    /// corrupt the temp file, never the live file the next Load reads.
    /// <para>
    /// The rename is retried (<see cref="RenameRetryDelaysMs"/>), then falls back to
    /// overwriting the file in place. On the imaging PC the rename was intermittently denied
    /// with UnauthorizedAccessException (18 times on 2026-08-31, once on 09-04) with ACLs
    /// and attributes ruled out — the shape of another process (AV, indexer, backup)
    /// briefly holding the file without FILE_SHARE_DELETE. Such a handle blocks a rename
    /// over the file but usually not a write into it. The in-place write is not atomic,
    /// but the identical .tmp stays behind until it succeeds, so a torn write is still
    /// recoverable through <see cref="ReadCandidates"/>.
    /// </para>
    /// Returns false and logs (never throws) only if both fail; the .tmp is then left in
    /// place for <see cref="ReadCandidates"/> to recover from.
    /// </summary>
    public bool TryWrite(string path, string json)
    {
        var    name = Path.GetFileName(path);
        var    tmp  = TmpOf(path);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(tmp, json);
        }
        catch (Exception ex)
        {
            Log($"Save() failed to write {name}.tmp: {ex.GetType().Name}: {ex.Message}");
            return false;
        }

        Exception? renameError = null;
        for (int attempt = 0; attempt <= RenameRetryDelaysMs.Count; attempt++)
        {
            if (attempt > 0) Thread.Sleep(RenameRetryDelaysMs[attempt - 1]);
            try
            {
                File.Move(tmp, path, overwrite: true);
                if (attempt > 0)
                    Log($"Save() committed {name} on rename attempt {attempt + 1} " +
                        $"(earlier ones: {renameError!.GetType().Name}: {renameError.Message})");
                return true;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                renameError = ex;
            }
        }

        try
        {
            File.WriteAllText(path, json);
            try { File.Delete(tmp); } catch { /* identical content, and older than the file now */ }
            Log($"Save() committed {name} by writing in place — rename denied {RenameRetryDelaysMs.Count + 1} times " +
                $"({renameError!.GetType().Name}: {renameError.Message})");
            return true;
        }
        catch (Exception ex)
        {
            Log($"Save() failed to commit {name}: rename {renameError!.GetType().Name}: {renameError.Message}; " +
                $"in-place write {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    // A Load() falling back to defaults and a Save() failing to commit are otherwise
    // invisible — no exception reaches the caller. This is the only record either
    // happened, so it's written directly to disk rather than routed through a UI log
    // (which may not exist yet this early in startup).
    public void Log(string message)
    {
        try
        {
            var logDir = Path.Combine(Dir, "logs");
            Directory.CreateDirectory(logDir);
            File.AppendAllText(Path.Combine(logDir, "settings_load_errors.log"),
                               $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}\n\n");
        }
        catch { }
    }
}
