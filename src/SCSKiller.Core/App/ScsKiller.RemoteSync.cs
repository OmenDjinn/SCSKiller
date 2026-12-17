using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using SCSKiller.Core.Planning;
using SCSKiller.Core.Vulkan;

namespace SCSKiller.Core.App;

/// <summary>Where <see cref="ScsKiller.SyncRemoteNow"/> stands: running, the last pass's end and what it did or why it failed.</summary>
public sealed record RemoteSyncStatus(bool Running, DateTimeOffset? LastAt, string? Summary, string? Error);

/// <summary>Unofficial (fork): keeps every game's recording in step with a folder named <c>scskiller</c> on an rclone remote
/// (<see cref="Settings.SyncRemote"/>). Each game is one file there, "&lt;name&gt; (&lt;data folder&gt;).db" (or .foz for a
/// Vulkan game). Both sides are merged by record key, never overwritten: a pass downloads a file the remote has records of
/// that this PC lacks and merges them in, then uploads this PC's copy where it has records the remote lacks. Nothing is
/// deleted from the remote except a game's file under an older name, once its records went up under the current one.
/// rclone does the transport with the remote's own login: SCSKiller never sees a password.</summary>
public sealed partial class ScsKiller
{
    public const string RemoteSyncFolder = "scskiller";
    static readonly TimeSpan RcloneTimeout = TimeSpan.FromMinutes(5);
    static readonly TimeSpan RemoteSyncEvery = TimeSpan.FromHours(1);

    readonly object _syncLock = new();
    bool _syncRunning, _syncAgain;
    Timer? _syncTimer;
    RemoteSyncStatus _syncStatus = new(false, null, null, null);

    public RemoteSyncStatus RemoteSync { get { lock (_syncLock) return _syncStatus; } }
    public event Action<RemoteSyncStatus>? RemoteSyncChanged;

    sealed class SyncState
    {
        public DateTimeOffset? LastAt { get; set; }
        public string? LastSummary { get; set; }
        public string? LastError { get; set; }
        public string? Remote { get; set; }
        /// <summary>Per remote file: its size and time, and the local file's, when both were last known to hold the same records.</summary>
        public Dictionary<string, string> Settled { get; set; } = [];
    }

    string SyncStatePath => Path.Combine(Store.DataDir, "remote-sync.json");

    SyncState LoadSyncState()
    {
        try { return File.Exists(SyncStatePath) ? JsonSerializer.Deserialize<SyncState>(File.ReadAllText(SyncStatePath)) ?? new() : new(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return new(); }
    }

    void SaveSyncState(SyncState s)
    {
        try
        {
            var tmp = SyncStatePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(s, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tmp, SyncStatePath, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log?.Report($"remote sync: could not save its state: {e.Message}"); }
    }

    /// <summary>Starts the hourly pass and one now, when a remote is chosen. Called once at app start.</summary>
    public void StartRemoteSyncTimer()
    {
        var s = LoadSyncState();
        lock (_syncLock) _syncStatus = new(false, s.LastAt, s.LastSummary, s.LastError);
        _syncTimer ??= new Timer(_ => SyncRemoteSoon(), null, TimeSpan.FromSeconds(60), RemoteSyncEvery);
    }

    /// <summary>A pass in the background, when a remote is chosen; one more after the running one when it runs.</summary>
    public void SyncRemoteSoon()
    {
        if (string.IsNullOrEmpty(Settings.SyncRemote)) return;
        lock (_syncLock)
        {
            if (_syncRunning) { _syncAgain = true; return; }
            _syncRunning = true;
        }
        _ = Task.Run(SyncLoop);
    }

    /// <summary>A pass now (Settings' Sync now): waits for one already running, then runs its own.</summary>
    public Task<RemoteSyncStatus> SyncRemoteNow() => Task.Run(() =>
    {
        while (true)
        {
            lock (_syncLock)
                if (!_syncRunning) { _syncRunning = true; break; }
            Thread.Sleep(200);
        }
        SyncLoop();
        return RemoteSync;
    });

    void SyncLoop()
    {
        while (true)
        {
            Publish(new(true, RemoteSync.LastAt, RemoteSync.Summary, RemoteSync.Error));
            string? summary = null, error = null;
            try { summary = SyncPass(); }
            catch (Exception e) { error = e.Message; Log?.Report($"remote sync failed: {e.Message}"); }
            var s = LoadSyncState();
            (s.LastAt, s.LastSummary, s.LastError) = (DateTimeOffset.Now, summary, error);
            SaveSyncState(s);
            lock (_syncLock)
            {
                _syncStatus = new(false, s.LastAt, summary, error);
                if (!_syncAgain) { _syncRunning = false; break; }
                _syncAgain = false;
            }
            RemoteSyncChanged?.Invoke(RemoteSync);
        }
        RemoteSyncChanged?.Invoke(RemoteSync);
    }

    void Publish(RemoteSyncStatus st)
    {
        lock (_syncLock) _syncStatus = st;
        RemoteSyncChanged?.Invoke(st);
    }

    /// <summary>The remotes rclone has (its config), without the colon; empty when rclone isn't installed.</summary>
    public static IReadOnlyList<string> RcloneRemotes()
    {
        var (code, output) = Rclone(["listremotes"], TimeSpan.FromSeconds(15));
        return code != 0 ? [] : output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(l => l.TrimEnd(':')).Where(l => l.Length > 0).ToList();
    }

    public static bool RcloneInstalled => OnPathRclone() != null;

    static string? OnPathRclone()
    {
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            foreach (var name in OperatingSystem.IsWindows() ? new[] { "rclone.exe" } : ["rclone"])
                if (Path.Combine(dir, name) is var p && File.Exists(p)) return p;
        return null;
    }

    static (int Code, string Output) Rclone(IEnumerable<string> args, TimeSpan? timeout = null)
    {
        if (OnPathRclone() is not { } rclone) return (-1, "rclone isn't installed (not on PATH)");
        try
        {
            var psi = new ProcessStartInfo(rclone) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            var output = p.StandardOutput.ReadToEndAsync();
            var error = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(timeout ?? RcloneTimeout))
            {
                try { p.Kill(true); } catch (InvalidOperationException) { }
                return (-1, "rclone took too long");
            }
            return (p.ExitCode, p.ExitCode == 0 ? output.Result : error.Result.Trim());
        }
        catch (Exception e) when (e is Win32Exception or IOException or InvalidOperationException) { return (-1, e.Message); }
    }

    static void RcloneOrThrow(params string[] args)
    {
        var (code, output) = Rclone(args);
        if (code != 0) throw new IOException(LastLine(output));
    }

    // rclone's "2026/12/17 21:37:33 CRITICAL: " prefix goes
    static string LastLine(string s) => Regex.Replace(s.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? "rclone failed",
        @"^\d{4}/\d\d/\d\d \d\d:\d\d:\d\d (?:[A-Z]+ ?: )?", "");

    sealed record RemoteFile(string Name, long Size, DateTimeOffset ModTime);

    static readonly Regex RemoteName = new(@"^(?<name>.*) \((?<folder>[^()]+)\)\.(?<ext>db|foz)$", RegexOptions.CultureInvariant);

    /// <summary>One pass over every game. Returns what it did, in a line.</summary>
    string SyncPass()
    {
        var remote = Settings.SyncRemote;
        if (string.IsNullOrEmpty(remote)) return "off";
        var root = $"{remote}:{RemoteSyncFolder}";
        var state = LoadSyncState();
        if (state.Remote != remote) state = new() { Remote = remote };   // another remote: nothing is known to be settled there

        // the remote's files: a missing folder is made
        var (code, json) = Rclone(["lsjson", root, "--files-only", "--no-mimetype"]);
        if (code != 0 && json.Contains("directory not found", StringComparison.OrdinalIgnoreCase))
        {
            RcloneOrThrow("mkdir", root);
            json = "[]";
        }
        else if (code != 0) throw new IOException(LastLine(json));
        var files = JsonSerializer.Deserialize<List<JsonElement>>(json)!
            .Select(e => new RemoteFile(e.GetProperty("Name").GetString()!, e.GetProperty("Size").GetInt64(), e.GetProperty("ModTime").GetDateTimeOffset()))
            .ToList();

        // by game data folder and kind
        var remoteBy = new Dictionary<(string Folder, string Ext), List<RemoteFile>>();
        foreach (var f in files)
            if (RemoteName.Match(f.Name) is { Success: true } m)
            {
                var key = (m.Groups["folder"].Value, m.Groups["ext"].Value);
                if (!remoteBy.TryGetValue(key, out var list)) remoteBy[key] = list = [];
                list.Add(f);
            }
        var gamesDir = Path.Combine(Store.DataDir, "games");
        var local = new HashSet<(string Folder, string Ext)>();
        if (Directory.Exists(gamesDir))
            foreach (var dir in Directory.EnumerateDirectories(gamesDir))
            {
                var folder = Path.GetFileName(dir);
                if (File.Exists(Path.Combine(dir, "recording.all.db"))) continue;   // a copy from before compact recordings: migrated first
                if (Length(Path.Combine(dir, "recording.db")) > 0) local.Add((folder, "db"));
                if (Length(Path.Combine(dir, VulkanPlan.RecordingFile)) > 0) local.Add((folder, "foz"));
            }
        // the listed games, or before a scan lists them the last list saved: a file is named after its game, not its folder
        var names = new Dictionary<string, Game>();
        IEnumerable<GameState> saved;
        try { saved = Store.LoadList()?.Games ?? []; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { saved = []; }
        foreach (var s in saved.Concat(Games)) names[Path.GetFileName(Store.GameDir(s.Game.Id))] = s.Game;

        int down = 0, up = 0, records = 0, failed = 0;
        string? firstError = null;
        var tmp = Directory.CreateTempSubdirectory("scskiller-sync-");
        try
        {
            foreach (var key in local.Union(remoteBy.Keys).OrderBy(k => k.Folder).ThenBy(k => k.Ext))
            {
                var theirs = remoteBy.GetValueOrDefault(key) ?? [];
                var game = names.GetValueOrDefault(key.Folder);
                var display = game?.Name ?? (theirs.Count > 0 ? RemoteName.Match(theirs[0].Name).Groups["name"].Value : key.Folder);
                var canonical = $"{Safe(display)} ({key.Folder}).{key.Ext}";
                try
                {
                    var r = SyncOne(root, key.Folder, key.Ext, canonical, theirs, game, state, tmp.FullName);
                    if (r.Down > 0) { down++; records += r.Down; }
                    if (r.Up) up++;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
                {
                    failed++;
                    firstError ??= $"{display}: {e.Message}";
                    Log?.Report($"remote sync: {display}: {e.Message}");
                }
            }
        }
        finally
        {
            try { tmp.Delete(true); } catch (IOException) { }
        }
        state.Remote = remote;
        SaveSyncState(state);
        var line = $"{local.Union(remoteBy.Keys).Count()} recordings in step; {down} merged in ({records} new records), {up} uploaded";
        if (failed > 0) throw new IOException($"{failed} failed, first: {firstError} ({line})");
        Log?.Report($"remote sync with {root}: {line}");
        return line;
    }

    static string Safe(string name)
    {
        name = name.Replace(": ", " - ").Replace("™", "").Replace("®", "").Replace("©", "");
        var s = new string(name.Select(c => c is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|' or '(' or ')' || char.IsControl(c) ? '-' : c).ToArray()).Trim().TrimEnd('.');
        return s.Length == 0 ? "game" : s;
    }

    static string Stamp(long size, DateTimeOffset at) => $"{size}@{at.UtcTicks}";
    static string LocalStamp(string path) => File.Exists(path) ? Stamp(new FileInfo(path).Length, new FileInfo(path).LastWriteTimeUtc) : "none";

    /// <summary>One game's file of one kind: merges the remote's into this PC's copy, then uploads where this PC has more.
    /// Returns the records merged in and whether it uploaded.</summary>
    (int Down, bool Up) SyncOne(string root, string folder, string ext, string canonical, List<RemoteFile> theirs, Game? game, SyncState state, string tmp)
    {
        var gameId = AppStore.GameId(folder);
        var dir = Path.Combine(Store.DataDir, "games", folder);
        var store = Path.Combine(dir, "recording.db");   // the lock's name for both kinds (FozPath is guarded by it)
        var path = ext == "db" ? store : Path.Combine(dir, VulkanPlan.RecordingFile);

        // settled: the same remote and local files as when both last held the same records
        string Key(RemoteFile f) => f.Name;
        if (theirs.Count == 1 && theirs[0].Name == canonical && state.Settled.GetValueOrDefault(Key(theirs[0])) == $"{Stamp(theirs[0].Size, theirs[0].ModTime)}|{LocalStamp(path)}")
            return (0, false);

        // 1. the remote's records this PC lacks
        var down = 0;
        HashSet<string>? remoteIds = null;   // the canonical file's, as it is on the remote
        foreach (var f in theirs)
        {
            var got = Path.Combine(tmp, Guid.NewGuid().ToString("N") + "." + ext);
            RcloneOrThrow("copyto", $"{root}/{f.Name}", got);
            if (f.Name == canonical) remoteIds = Ids(got, ext);
            Directory.CreateDirectory(dir);
            using (Recordings.Lock(store))
                down += ext == "db" ? MergeDb(path, got, tmp) : MergeFoz(path, got);
            File.Delete(got);
        }
        if (down > 0) Merged(gameId, Games.FirstOrDefault(s => s.Game.Id == gameId)?.Game, path, ext);   // a game listed now: its keys and plan

        // 2. this PC's records the remote lacks, or a game file under another name: the merged copy goes up
        var snapshot = Path.Combine(tmp, Guid.NewGuid().ToString("N") + "." + ext);
        using (Recordings.Lock(store))
        {
            if (!File.Exists(path)) return (down, false);
            File.Copy(path, snapshot, true);
        }
        var mine = Ids(snapshot, ext);
        var up = remoteIds == null || !mine.IsSubsetOf(remoteIds);
        if (up) RcloneOrThrow("copyto", snapshot, $"{root}/{canonical}");
        foreach (var old in theirs.Where(f => f.Name != canonical))   // its records are in the canonical file now
            RcloneOrThrow("deletefile", $"{root}/{old.Name}");
        File.Delete(snapshot);

        // remember both sides as settled
        var (lc, listed) = Rclone(["lsjson", $"{root}/{canonical}", "--no-mimetype"]);
        if (lc == 0 && JsonSerializer.Deserialize<List<JsonElement>>(listed) is [var e, ..])
            state.Settled[canonical] = $"{Stamp(e.GetProperty("Size").GetInt64(), e.GetProperty("ModTime").GetDateTimeOffset())}|{LocalStamp(path)}";
        foreach (var old in theirs.Where(f => f.Name != canonical)) state.Settled.Remove(old.Name);
        return (down, up);
    }

    /// <summary>A record's identity as <see cref="Recordings.Merge"/> dedupes it: a blob by its hash, anything else by its key.</summary>
    static string RecId(PsoDb.Rec r) => r.Tag == 'B' ? "B" + Convert.ToHexString(r.Payload.AsSpan(0, 20)) : r.Key;

    static HashSet<string> Ids(string path, string ext)
    {
        if (ext == "foz")
        {
            using var f = Foz.OpenShared(path);
            return Foz.List(f).Select(e => $"{e.Tag:x}:{e.Hash:x16}").ToHashSet();
        }
        // a shader blob the install ships may be left out of this PC's copy (Recordings.Merge's shipped): it doesn't count as missing
        return PsoDb.Read(path).Where(r => r.Tag != 'B').Select(RecId).ToHashSet();
    }

    /// <summary>Merges a downloaded recording into <paramref name="path"/>; the caller holds the recording lock. A blob whose
    /// bytes don't match its hash is left out, as a community download's are. Returns the records added (blobs not counted).</summary>
    int MergeDb(string path, string got, string tmp)
    {
        var checkedFile = Path.Combine(tmp, Guid.NewGuid().ToString("N") + ".db");
        var bad = 0;
        PsoDb.WriteCompact(checkedFile, PsoDb.Read(got).Where(r =>
        {
            if (r.Tag != 'B') return true;
            var ok = r.Payload.Length >= 20 && SHA1.HashData(r.Payload.AsSpan(20)).AsSpan().SequenceEqual(r.Payload.AsSpan(0, 20));
            if (!ok) bad++;
            return ok;
        }));
        if (bad > 0) Log?.Report($"remote sync: {bad} shader blobs of {Path.GetFileName(got)} don't match their hash: left out");
        var before = File.Exists(path) ? Ids(path, "db") : [];
        var theirs = Ids(checkedFile, "db");
        if (theirs.IsSubsetOf(before)) { File.Delete(checkedFile); return 0; }
        Recordings.Merge(path, checkedFile, null, out _, out _);
        File.Delete(checkedFile);
        return theirs.Count(id => !before.Contains(id));
    }

    static int MergeFoz(string path, string got)
    {
        using var from = File.OpenRead(got);
        return Foz.Merge(path, from).Count;
    }

    /// <summary>New records came in: the game's record says so, so its plan is checked again (<see cref="PlanIsStale"/>).</summary>
    void Merged(string gameId, Game? game, string path, string ext)
    {
        try
        {
            var rec = Store.LoadGame(gameId);
            rec.RecordingImportedAt = DateTimeOffset.Now;
            using (Recordings.Lock(RecordingPath(gameId)))
            {
                rec.RecordedPipelines = ext == "db"
                    ? PsoDb.Read(path).Count(r => Recordings.Counted(r.Tag))
                    : Foz.List(path).Count(e => Foz.IsPipeline(e.Tag));
                if (game != null && ext == "db") WriteKeys(game, rec);   // the recorder skips what came in
            }
            Store.SaveGame(gameId, rec);
            Log?.Report($"remote sync: {game?.Name ?? gameId}: new records merged in from the remote");
            if (game != null) _ = Task.Run(() =>
            {
                try { Refresh(game); }
                catch (Exception e) { Log?.Report($"{game.Name}: re-reading after a remote sync failed: {e.Message}"); }
            });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Log?.Report($"remote sync: {gameId}: records merged in, but its record wasn't updated: {e.Message}");
        }
    }
}
