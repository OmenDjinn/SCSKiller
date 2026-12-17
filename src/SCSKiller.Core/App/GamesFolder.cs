namespace SCSKiller.Core.App;

/// <summary>Where the per-game folders (compiled caches, plans, recordings) live. The data folder's games\ stays the path
/// every part of SCSKiller uses; moved, it is a link to the chosen folder, so nothing else changes and the CLI follows it too.
/// Linux only: a directory link on Windows needs administrator rights or developer mode.</summary>
public static class GamesFolder
{
    /// <summary>The folder name made inside a chosen folder that already holds other things.</summary>
    public const string SubName = "SCSKiller-games";

    public static bool Supported => OperatingSystem.IsLinux();

    public static string LinkPath(string dataDir) => Path.Combine(dataDir, "games");

    /// <summary>The real folder the games are in: the link's target when moved, else games\ itself.</summary>
    public static string Current(string dataDir)
    {
        var link = LinkPath(dataDir);
        return new DirectoryInfo(link).LinkTarget is { } t ? Path.GetFullPath(t, dataDir) : link;
    }

    public static bool IsMoved(string dataDir) => new DirectoryInfo(LinkPath(dataDir)).LinkTarget != null;

    /// <summary>The folder a move to <paramref name="picked"/> fills: the picked folder when it's empty, else its
    /// <see cref="SubName"/>, which must be missing or empty. Moving back to the default is <see cref="MoveBackAsync"/>.</summary>
    public static string TargetFor(string picked) =>
        Directory.Exists(picked) && Directory.EnumerateFileSystemEntries(picked).Any() ? Path.Combine(picked, SubName) : picked;

    /// <summary>Why a move to <paramref name="target"/> can't go; null when it can.</summary>
    public static string? Refusal(string dataDir, string target)
    {
        var from = Path.TrimEndingDirectorySeparator(Current(dataDir));
        target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(target));
        if (string.Equals(from, target, StringComparison.Ordinal)) return "The games are already in that folder.";
        if (target.StartsWith(from + Path.DirectorySeparatorChar, StringComparison.Ordinal)) return "That folder is inside the current games folder.";
        if (target.StartsWith(Path.TrimEndingDirectorySeparator(LinkPath(dataDir)) + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            return "That folder is inside SCSKiller's games folder.";
        if (Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any()) return $"{target} isn't empty.";
        var need = Size(from);
        try
        {
            var probe = target;
            while (!Directory.Exists(probe)) probe = Path.GetDirectoryName(probe) ?? throw new IOException("no folder");
            if (!SameFileSystem(from, probe) && new DriveInfo(probe).AvailableFreeSpace < need + (1L << 30))
                return $"Not enough free space there: {need >> 30} GB needed.";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return $"Can't read that folder: {e.Message}"; }
        return null;
    }

    /// <summary>Moves the games to <paramref name="target"/> and points games\ at it. Copies (or renames, on the same
    /// file system), copies again what changed meanwhile, swaps the link in, then deletes the old copy. A failure before the
    /// swap leaves everything as it was and removes the partial copy.</summary>
    public static Task MoveAsync(string dataDir, string target, IProgress<string>? progress, CancellationToken ct) =>
        Task.Run(() => Move(dataDir, Path.GetFullPath(target), progress, ct), ct);

    /// <summary>Moves the games back into the data folder's own games\.</summary>
    public static Task MoveBackAsync(string dataDir, IProgress<string>? progress, CancellationToken ct) =>
        Task.Run(() => Move(dataDir, null, progress, ct), ct);

    static void Move(string dataDir, string? target, IProgress<string>? progress, CancellationToken ct)
    {
        var link = LinkPath(dataDir);
        var from = Current(dataDir);
        var moved = IsMoved(dataDir);
        if (target == null && !moved) return;
        var staging = target ?? link + ".moving-in";
        if (target != null && Refusal(dataDir, target) is { } why) throw new InvalidOperationException(why);
        if (target == null && Directory.Exists(staging)) Directory.Delete(staging, true);
        var existed = Directory.Exists(staging);   // a chosen folder that's there and empty (Refusal)
        Directory.CreateDirectory(staging);
        try
        {
            progress?.Report("Copying…");
            Sync(from, staging, progress, ct);
            progress?.Report("Copying what changed meanwhile…");
            Sync(from, staging, null, ct);
            Verify(from, staging);
        }
        catch
        {
            try { Directory.Delete(staging, true); if (existed) Directory.CreateDirectory(staging); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
        progress?.Report("Switching…");
        string old;
        if (moved)
        {
            File.Delete(link);   // removes the link only
            old = from;
        }
        else
        {
            old = link + ".moved-out";
            if (Directory.Exists(old)) Directory.Delete(old, true);
            Directory.Move(link, old);
        }
        if (target != null) Directory.CreateSymbolicLink(link, target);
        else Directory.Move(staging, link);
        progress?.Report("Removing the old copy…");
        try { Directory.Delete(old, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        progress?.Report("Done.");
    }

    /// <summary>Copies every file of <paramref name="from"/> into <paramref name="to"/> that's missing there or differs in size
    /// or time, links as links; deletes what <paramref name="from"/> no longer has.</summary>
    static void Sync(string from, string to, IProgress<string>? progress, CancellationToken ct)
    {
        long done = 0, total = progress != null ? Size(from) : 0, told = -1;
        foreach (var dir in Directory.EnumerateDirectories(from, "*", Walk))
            Directory.CreateDirectory(Path.Combine(to, Path.GetRelativePath(from, dir)));
        foreach (var src in Directory.EnumerateFiles(from, "*", Walk))
        {
            ct.ThrowIfCancellationRequested();
            var dst = Path.Combine(to, Path.GetRelativePath(from, src));
            var s = new FileInfo(src);
            if (s.LinkTarget is { } lt)
            {
                if (File.Exists(dst) || new FileInfo(dst).LinkTarget != null) File.Delete(dst);
                File.CreateSymbolicLink(dst, lt);
                continue;
            }
            var d = new FileInfo(dst);
            if (!d.Exists || d.Length != s.Length || d.LastWriteTimeUtc != s.LastWriteTimeUtc)
            {
                File.Copy(src, dst, true);
                File.SetLastWriteTimeUtc(dst, s.LastWriteTimeUtc);
            }
            done += s.Length;
            if (total > 0 && done * 100 / total is var pct && pct != told) { told = pct; progress!.Report($"Copying… {pct}% of {total >> 20:N0} MB"); }
        }
        foreach (var dst in Directory.EnumerateFiles(to, "*", Walk).ToList())
            if (Path.Combine(from, Path.GetRelativePath(to, dst)) is var src && !File.Exists(src) && new FileInfo(src).LinkTarget == null)
                File.Delete(dst);
    }

    static void Verify(string from, string to)
    {
        foreach (var src in Directory.EnumerateFiles(from, "*", Walk))
        {
            var s = new FileInfo(src);
            var d = new FileInfo(Path.Combine(to, Path.GetRelativePath(from, src)));
            if (s.LinkTarget != null ? d.LinkTarget != s.LinkTarget : !d.Exists || d.Length != s.Length)
                throw new IOException($"{Path.GetRelativePath(from, src)} didn't copy whole.");
        }
    }

    static readonly EnumerationOptions Walk = new() { RecurseSubdirectories = true, AttributesToSkip = 0, IgnoreInaccessible = false };

    public static long Size(string dir)
    {
        try { return Directory.EnumerateFiles(dir, "*", Walk).Sum(f => new FileInfo(f) is { LinkTarget: null } i ? i.Length : 0); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return 0; }
    }

    static bool SameFileSystem(string a, string b)
    {
        try { return MountOf(a) == MountOf(b); }
        catch (Exception) { return false; }
    }

    static string MountOf(string path)
    {
        var full = Path.GetFullPath(path);
        return DriveInfo.GetDrives().Select(d => d.RootDirectory.FullName).Where(r => full.StartsWith(Path.TrimEndingDirectorySeparator(r) + "/", StringComparison.Ordinal) || full == r)
            .OrderByDescending(r => r.Length).FirstOrDefault() ?? "/";
    }
}
