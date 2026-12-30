using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.Enumeration;
using Launcher.SDK;
using Launcher.Core.Search;
using Launcher.Core.Actions;
using Launcher.Database.Models;
using Launcher.Database.Repositories;

namespace Launcher.Indexer;

public class FileIndexer : ISearchProvider, IDisposable
{
    private sealed class CachedFileEntry
    {
        public required FileEntity File { get; init; }
        public required string NormalizedName { get; init; }
        public required string UnaccentName { get; init; }
        public required string FuzzyNormalizedName { get; init; }
        public required string UnaccentFuzzyNormalizedName { get; init; }
        public required bool HasNonAscii { get; init; }
    }

    private const int DefaultMaxDepth = 2;
    private const int DefaultMaxFiles = 5000;
    private const int MaxTopResults = 50;
    private const int WatcherDebounceMs = 500;

    private readonly IFileRepository _fileRepository;
    private readonly List<FileEntity> _cachedFiles = [];
    private volatile CachedFileEntry[] _cachedSnapshot = [];
    private readonly object _lock = new();

    private readonly List<FileSystemWatcher> _watchers = [];
    private readonly ConcurrentDictionary<string, bool> _pendingChanges = new(StringComparer.OrdinalIgnoreCase);
    private Timer? _watcherFlushTimer;
    private int _isFlushingChanges;
    private volatile bool _disposed;

    private static readonly HashSet<string> ExecutableExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".bat", ".cmd", ".ps1", ".msi", ".msc", ".vbs"
    };

    private static readonly HashSet<string> PdfExtensions = new(StringComparer.OrdinalIgnoreCase) { ".pdf" };
    private static readonly HashSet<string> DocExtensions = new(StringComparer.OrdinalIgnoreCase) { ".docx", ".doc", ".pdf", ".txt", ".md", ".rtf", ".odt" };
    private static readonly HashSet<string> SheetExtensions = new(StringComparer.OrdinalIgnoreCase) { ".xlsx", ".xls", ".csv", ".tsv" };
    private static readonly HashSet<string> SlideExtensions = new(StringComparer.OrdinalIgnoreCase) { ".pptx", ".ppt" };
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase) { ".png", ".jpg", ".jpeg", ".webp", ".gif", ".svg", ".bmp", ".ico" };
    private static readonly HashSet<string> CodeExtensions = new(StringComparer.OrdinalIgnoreCase) { ".cs", ".py", ".js", ".ts", ".html", ".css", ".json", ".xml", ".sql", ".cpp", ".c", ".h" };
    private static readonly HashSet<string> ArchiveExtensions = new(StringComparer.OrdinalIgnoreCase) { ".zip", ".rar", ".7z", ".tar", ".gz" };

    private static readonly HashSet<string> IgnoredDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "node_modules", ".git", ".vs", ".idea", "bin", "obj", "dist", "build", "__pycache__", ".nuget", ".gradle", "packages"
    };

    public string ProviderId => "core.file_indexer";
    public string DisplayName => "File System";
    public int Priority => 2;

    public Action<string, string?>? OnRequestOpenAiWithFile { get; set; }

    public FileIndexer(IFileRepository fileRepository)
    {
        _fileRepository = fileRepository;
    }

    private static CachedFileEntry BuildCachedEntry(FileEntity file)
    {
        var hasNonAscii = Launcher.Core.Utilities.VietnameseTextHelper.HasNonAscii(file.Name.AsSpan());
        var unaccentName = hasNonAscii ? Launcher.Core.Utilities.VietnameseTextHelper.RemoveDiacritics(file.Name) : file.Name;
        var fuzzyNorm = FuzzyMatcher.Normalize(file.Name);
        var unaccentFuzzyNorm = ReferenceEquals(unaccentName, file.Name) ? fuzzyNorm : FuzzyMatcher.Normalize(unaccentName);

        return new CachedFileEntry
        {
            File = file,
            NormalizedName = SemanticMatcher.NormalizeText(file.Name),
            UnaccentName = unaccentName,
            FuzzyNormalizedName = fuzzyNorm,
            UnaccentFuzzyNormalizedName = unaccentFuzzyNorm,
            HasNonAscii = hasNonAscii
        };
    }

    private void UpdateCache(IEnumerable<FileEntity> files)
    {
        lock (_lock)
        {
            _cachedFiles.Clear();
            _cachedFiles.AddRange(files);
            var snapshot = new CachedFileEntry[_cachedFiles.Count];
            for (int i = 0; i < _cachedFiles.Count; i++)
            {
                snapshot[i] = BuildCachedEntry(_cachedFiles[i]);
            }
            _cachedSnapshot = snapshot;
        }
    }

    public async Task InitializeAsync()
    {
        // 1. Load cached files from database
        var existing = await _fileRepository.GetRecentAsync(DefaultMaxFiles);
        UpdateCache(existing);

        // 2. Watch user directories for incremental updates & run initial background scan
        StartWatching();
        _ = Task.Run(async () =>
        {
            try
            {
                await ScanUserDirectoriesAsync();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Error scanning file system: {ex.Message}");
            }
        });
    }

    public static List<string> GetDefaultScanFolders()
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string[] candidates =
        [
            Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            Path.Combine(userProfile, "Downloads"),
            Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
            Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
            Environment.GetFolderPath(Environment.SpecialFolder.MyMusic),
            Path.Combine(userProfile, "source", "repos"),
            Path.Combine(userProfile, "Projects"),
            Path.Combine(userProfile, "Developer"),
            Path.Combine(userProfile, "workspace")
        ];

        var folders = new List<string>(candidates.Length);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in candidates)
        {
            if (!string.IsNullOrWhiteSpace(folder) && Directory.Exists(folder) && seen.Add(folder))
            {
                folders.Add(folder);
            }
        }
        return folders;
    }

    public async Task ScanUserDirectoriesAsync()
    {
        var foldersToScan = GetDefaultScanFolders();
        if (foldersToScan.Count == 0)
            return;

        var scanned = new List<FileEntity>(1024);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        // Group folders by drive root so elevated NTFS volumes use one USN enumeration pass per drive
        var byDrive = foldersToScan.GroupBy(f => Path.GetPathRoot(f) ?? string.Empty, StringComparer.OrdinalIgnoreCase);
        foreach (var driveGroup in byDrive)
        {
            if (scanned.Count >= DefaultMaxFiles)
                break;

            var driveFolders = driveGroup.ToList();
            var remaining = DefaultMaxFiles - scanned.Count;
            List<FileEntity>? usnResults = null;

            if (IsNtfsDrive(driveGroup.Key))
            {
                try
                {
                    usnResults = NtfsUsnScanner.TryScanVolumeRoots(
                        driveGroup.Key,
                        driveFolders,
                        IgnoredDirectoryNames,
                        DefaultMaxDepth,
                        remaining,
                        now);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[FileIndexer] USN scan unavailable for {driveGroup.Key}: {ex.Message}");
                }
            }

            if (usnResults != null)
            {
                scanned.AddRange(usnResults);
                continue;
            }

            // Fast zero-FileInfo fallback via FileSystemEnumerator
            foreach (var folder in driveFolders)
            {
                if (scanned.Count >= DefaultMaxFiles)
                    break;

                ScanFolderFast(folder, scanned, DefaultMaxDepth, DefaultMaxFiles, now);
            }
        }

        if (scanned.Count > 0)
        {
            await _fileRepository.UpsertBatchAsync(scanned);
            await _fileRepository.DeleteOlderThanAsync(now);
            var updated = await _fileRepository.GetAllAsync();
            UpdateCache(updated);
        }
    }

    private static bool IsNtfsDrive(string driveRoot)
    {
        if (string.IsNullOrWhiteSpace(driveRoot) || driveRoot.Length < 2 || driveRoot[1] != ':')
            return false;

        try
        {
            var info = new DriveInfo(driveRoot);
            return info.IsReady &&
                   info.DriveType == DriveType.Fixed &&
                   string.Equals(info.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static void ScanFolderFast(string folder, List<FileEntity> results, int maxDepth, int maxFiles, long now)
    {
        var normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        try
        {
            var dirInfo = new DirectoryInfo(normalizedRoot);
            if (!dirInfo.Exists)
                return;

            results.Add(new FileEntity
            {
                Id = Guid.NewGuid().ToString("N"),
                Name = dirInfo.Name,
                Path = dirInfo.FullName,
                Extension = null,
                SizeBytes = 0,
                IsDirectory = true,
                ModifiedTime = new DateTimeOffset(dirInfo.LastWriteTimeUtc).ToUnixTimeMilliseconds(),
                IndexedAt = now
            });
        }
        catch
        {
            return;
        }

        if (results.Count >= maxFiles)
            return;

        var options = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.Hidden | FileAttributes.System,
            ReturnSpecialDirectories = false
        };

        try
        {
            var enumerator = new BoundedFileEnumerator(normalizedRoot, maxDepth, maxFiles - results.Count, now, options);
            while (enumerator.MoveNext())
            {
                results.Add(enumerator.Current);
                if (results.Count >= maxFiles)
                    break;
            }
        }
        catch
        {
            // Ignore access denied / transient directory errors
        }
    }

    private sealed class BoundedFileEnumerator : FileSystemEnumerator<FileEntity>
    {
        private readonly string _root;
        private readonly int _rootLength;
        private readonly int _maxDepth;
        private readonly int _maxItems;
        private readonly long _indexedAt;
        private int _emitted;

        public BoundedFileEnumerator(string root, int maxDepth, int maxItems, long indexedAt, EnumerationOptions options)
            : base(root, options)
        {
            _root = root;
            _rootLength = root.Length;
            _maxDepth = maxDepth;
            _maxItems = maxItems;
            _indexedAt = indexedAt;
        }

        private int GetRelativeDepth(ReadOnlySpan<char> directory)
        {
            if (directory.Length <= _rootLength)
                return 0;

            var rel = directory[_rootLength..];
            int depth = 0;
            for (int i = 0; i < rel.Length; i++)
            {
                if (rel[i] == Path.DirectorySeparatorChar || rel[i] == Path.AltDirectorySeparatorChar)
                {
                    depth++;
                }
            }
            return depth;
        }

        protected override bool ShouldIncludeEntry(ref FileSystemEntry entry)
        {
            if (_emitted >= _maxItems)
                return false;

            if (entry.IsDirectory && IgnoredDirectoryNames.Contains(entry.FileName.ToString()))
                return false;

            if (!entry.IsDirectory && IsIgnoredFileName(entry.FileName))
                return false;

            return GetRelativeDepth(entry.Directory) <= _maxDepth;
        }

        protected override bool ShouldRecurseIntoEntry(ref FileSystemEntry entry)
        {
            if (_emitted >= _maxItems)
                return false;

            if (IgnoredDirectoryNames.Contains(entry.FileName.ToString()))
                return false;

            return GetRelativeDepth(entry.Directory) < _maxDepth;
        }

        protected override FileEntity TransformEntry(ref FileSystemEntry entry)
        {
            _emitted++;
            var name = entry.FileName.ToString();
            var fullPath = entry.ToFullPath();
            var isDir = entry.IsDirectory;

            return new FileEntity
            {
                Id = Guid.NewGuid().ToString("N"),
                Name = name,
                Path = fullPath,
                Extension = isDir ? null : Path.GetExtension(name),
                SizeBytes = isDir ? 0 : entry.Length,
                IsDirectory = isDir,
                ModifiedTime = entry.LastWriteTimeUtc.ToUnixTimeMilliseconds(),
                IndexedAt = _indexedAt
            };
        }
    }

    public void StartWatching(IEnumerable<string>? folders = null)
    {
        if (_disposed)
            return;

        StopWatching();

        var targets = folders ?? GetDefaultScanFolders();
        lock (_lock)
        {
            foreach (var folder in targets)
            {
                if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
                    continue;

                try
                {
                    var watcher = new FileSystemWatcher(folder)
                    {
                        IncludeSubdirectories = true,
                        InternalBufferSize = 32 * 1024,
                        NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName,
                        EnableRaisingEvents = true
                    };
                    watcher.Created += OnWatcherCreated;
                    watcher.Deleted += OnWatcherDeleted;
                    watcher.Renamed += OnWatcherRenamed;
                    watcher.Error += (_, args) =>
                    {
                        Debug.WriteLine($"[FileIndexer] FileSystemWatcher error on {folder}: {args.GetException()?.Message}");
                    };
                    _watchers.Add(watcher);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[FileIndexer] Failed to watch {folder}: {ex.Message}");
                }
            }
        }
    }

    public void StopWatching()
    {
        lock (_lock)
        {
            for (int i = 0; i < _watchers.Count; i++)
            {
                var watcher = _watchers[i];
                try
                {
                    watcher.EnableRaisingEvents = false;
                    watcher.Dispose();
                }
                catch { }
            }
            _watchers.Clear();
        }
    }

    private void OnWatcherCreated(object sender, FileSystemEventArgs e) => EnqueuePathChange(e.FullPath, isDelete: false);
    private void OnWatcherDeleted(object sender, FileSystemEventArgs e) => EnqueuePathChange(e.FullPath, isDelete: true);

    private void OnWatcherRenamed(object sender, RenamedEventArgs e)
    {
        EnqueuePathChange(e.OldFullPath, isDelete: true);
        EnqueuePathChange(e.FullPath, isDelete: false);
    }

    private void EnqueuePathChange(string fullPath, bool isDelete)
    {
        if (_disposed || string.IsNullOrWhiteSpace(fullPath) || ShouldIgnoreWatcherPath(fullPath))
            return;

        _pendingChanges[fullPath] = isDelete;

        lock (_lock)
        {
            if (_disposed) return;
            _watcherFlushTimer ??= new Timer(_ => _ = FlushPendingChangesAsync(), null, Timeout.Infinite, Timeout.Infinite);
            _watcherFlushTimer.Change(WatcherDebounceMs, Timeout.Infinite);
        }
    }

    private static bool ShouldIgnoreWatcherPath(string fullPath)
    {
        var fileName = Path.GetFileName(fullPath);
        if (IsIgnoredFileName(fileName.AsSpan()))
            return true;

        var span = fullPath.AsSpan();
        int start = 0;
        while (start < span.Length)
        {
            var remaining = span[start..];
            int sep = remaining.IndexOfAny(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var segment = sep < 0 ? remaining : remaining[..sep];
            if (!segment.IsEmpty && IgnoredDirectoryNames.Contains(segment.ToString()))
                return true;

            if (sep < 0) break;
            start += sep + 1;
        }
        return false;
    }

    private static bool IsIgnoredFileName(ReadOnlySpan<char> fileName)
    {
        if (fileName.IsEmpty)
            return false;

        if (fileName[0] == '~')
            return true;

        if (fileName.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("thumbs.db", StringComparison.OrdinalIgnoreCase))
            return true;

        return fileName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) ||
               fileName.EndsWith(".crdownload", StringComparison.OrdinalIgnoreCase) ||
               fileName.EndsWith(".part", StringComparison.OrdinalIgnoreCase);
    }

    private async Task FlushPendingChangesAsync()
    {
        if (_disposed || Interlocked.CompareExchange(ref _isFlushingChanges, 1, 0) != 0)
            return;

        try
        {
            if (_pendingChanges.IsEmpty)
                return;

            var batch = new List<KeyValuePair<string, bool>>(_pendingChanges.Count);
            foreach (var key in _pendingChanges.Keys)
            {
                if (_pendingChanges.TryRemove(key, out bool isDelete))
                {
                    batch.Add(new KeyValuePair<string, bool>(key, isDelete));
                }
            }

            if (batch.Count == 0)
                return;

            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var upserts = new List<FileEntity>();
            var deletedPaths = new List<string>();

            foreach (var (path, isDelete) in batch)
            {
                if (isDelete)
                {
                    deletedPaths.Add(path);
                    continue;
                }

                try
                {
                    if (Directory.Exists(path))
                    {
                        var info = new DirectoryInfo(path);
                        if ((info.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0)
                            continue;

                        upserts.Add(new FileEntity
                        {
                            Id = Guid.NewGuid().ToString("N"),
                            Name = info.Name,
                            Path = info.FullName,
                            Extension = null,
                            SizeBytes = 0,
                            IsDirectory = true,
                            ModifiedTime = new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeMilliseconds(),
                            IndexedAt = now
                        });
                    }
                    else if (File.Exists(path))
                    {
                        var info = new FileInfo(path);
                        if ((info.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0)
                            continue;

                        upserts.Add(new FileEntity
                        {
                            Id = Guid.NewGuid().ToString("N"),
                            Name = info.Name,
                            Path = info.FullName,
                            Extension = info.Extension,
                            SizeBytes = info.Length,
                            IsDirectory = false,
                            ModifiedTime = new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeMilliseconds(),
                            IndexedAt = now
                        });
                    }
                }
                catch
                {
                    // File vanished or locked between event and flush
                }
            }

            var deletedIds = new List<string>();
            lock (_lock)
            {
                bool changed = false;

                if (deletedPaths.Count > 0)
                {
                    for (int i = _cachedFiles.Count - 1; i >= 0; i--)
                    {
                        var existing = _cachedFiles[i];
                        bool remove = false;
                        for (int d = 0; d < deletedPaths.Count; d++)
                        {
                            var delPath = deletedPaths[d];
                            if (string.Equals(existing.Path, delPath, StringComparison.OrdinalIgnoreCase) ||
                                (existing.Path.Length > delPath.Length &&
                                 existing.Path.StartsWith(delPath, StringComparison.OrdinalIgnoreCase) &&
                                 existing.Path[delPath.Length] == Path.DirectorySeparatorChar))
                            {
                                remove = true;
                                break;
                            }
                        }

                        if (remove)
                        {
                            deletedIds.Add(existing.Id);
                            _cachedFiles.RemoveAt(i);
                            changed = true;
                        }
                    }
                }

                if (upserts.Count > 0)
                {
                    var indexByPath = new Dictionary<string, int>(_cachedFiles.Count, StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < _cachedFiles.Count; i++)
                    {
                        indexByPath[_cachedFiles[i].Path] = i;
                    }

                    foreach (var entity in upserts)
                    {
                        if (indexByPath.TryGetValue(entity.Path, out int existingIdx))
                        {
                            entity.Id = _cachedFiles[existingIdx].Id;
                            _cachedFiles[existingIdx] = entity;
                        }
                        else
                        {
                            _cachedFiles.Add(entity);
                            indexByPath[entity.Path] = _cachedFiles.Count - 1;
                        }
                        changed = true;
                    }
                }

                if (changed)
                {
                    var snapshot = new CachedFileEntry[_cachedFiles.Count];
                    for (int i = 0; i < _cachedFiles.Count; i++)
                    {
                        snapshot[i] = BuildCachedEntry(_cachedFiles[i]);
                    }
                    _cachedSnapshot = snapshot;
                }
            }

            if (deletedIds.Count > 0)
            {
                await _fileRepository.DeleteBatchAsync(deletedIds);
            }
            if (upserts.Count > 0)
            {
                await _fileRepository.UpsertBatchAsync(upserts);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[FileIndexer] Watcher flush error: {ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _isFlushingChanges, 0);
            if (!_disposed && !_pendingChanges.IsEmpty)
            {
                lock (_lock)
                {
                    if (!_disposed)
                    {
                        _watcherFlushTimer?.Change(WatcherDebounceMs, Timeout.Infinite);
                    }
                }
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        StopWatching();
        lock (_lock)
        {
            _watcherFlushTimer?.Dispose();
            _watcherFlushTimer = null;
        }
    }

    public Task<IEnumerable<QueryResult>> QueryAsync(QueryContext context)
    {
        var rawQuery = context.SearchTerm?.Trim();
        if (string.IsNullOrWhiteSpace(rawQuery))
        {
            return Task.FromResult<IEnumerable<QueryResult>>([]);
        }

        // 1. Check for Direct Path Navigation (e.g. C:\, D:\, /Users, .\, ~\)
        if (IsDirectPathQuery(rawQuery))
        {
            var directResults = HandleDirectPathQuery(rawQuery);
            if (directResults.Count > 0)
            {
                return Task.FromResult<IEnumerable<QueryResult>>(directResults);
            }
        }

        // 2. Parse Prefix Filters (folder:, dir:, f:, file:, pdf:, doc:, sheet:, slide:, img:, code:, zip:, ext:)
        bool? filterDirectoryOnly = null;
        HashSet<string>? filterExtensions = null;
        string query = rawQuery;

        if (rawQuery.StartsWith("folder:", StringComparison.OrdinalIgnoreCase) ||
            rawQuery.StartsWith("dir:", StringComparison.OrdinalIgnoreCase) ||
            rawQuery.StartsWith("f:", StringComparison.OrdinalIgnoreCase))
        {
            filterDirectoryOnly = true;
            query = rawQuery[(rawQuery.IndexOf(':') + 1)..].Trim();
        }
        else if (rawQuery.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
        {
            filterDirectoryOnly = false;
            query = rawQuery["file:".Length..].Trim();
        }
        else if (rawQuery.StartsWith("pdf:", StringComparison.OrdinalIgnoreCase))
        {
            filterDirectoryOnly = false;
            filterExtensions = PdfExtensions;
            query = rawQuery["pdf:".Length..].Trim();
        }
        else if (rawQuery.StartsWith("doc:", StringComparison.OrdinalIgnoreCase) ||
                 rawQuery.StartsWith("docs:", StringComparison.OrdinalIgnoreCase))
        {
            filterDirectoryOnly = false;
            filterExtensions = DocExtensions;
            query = rawQuery[(rawQuery.IndexOf(':') + 1)..].Trim();
        }
        else if (rawQuery.StartsWith("sheet:", StringComparison.OrdinalIgnoreCase) ||
                 rawQuery.StartsWith("excel:", StringComparison.OrdinalIgnoreCase))
        {
            filterDirectoryOnly = false;
            filterExtensions = SheetExtensions;
            query = rawQuery[(rawQuery.IndexOf(':') + 1)..].Trim();
        }
        else if (rawQuery.StartsWith("slide:", StringComparison.OrdinalIgnoreCase) ||
                 rawQuery.StartsWith("ppt:", StringComparison.OrdinalIgnoreCase))
        {
            filterDirectoryOnly = false;
            filterExtensions = SlideExtensions;
            query = rawQuery[(rawQuery.IndexOf(':') + 1)..].Trim();
        }
        else if (rawQuery.StartsWith("img:", StringComparison.OrdinalIgnoreCase) ||
                 rawQuery.StartsWith("photo:", StringComparison.OrdinalIgnoreCase) ||
                 rawQuery.StartsWith("pic:", StringComparison.OrdinalIgnoreCase))
        {
            filterDirectoryOnly = false;
            filterExtensions = ImageExtensions;
            query = rawQuery[(rawQuery.IndexOf(':') + 1)..].Trim();
        }
        else if (rawQuery.StartsWith("code:", StringComparison.OrdinalIgnoreCase))
        {
            filterDirectoryOnly = false;
            filterExtensions = CodeExtensions;
            query = rawQuery["code:".Length..].Trim();
        }
        else if (rawQuery.StartsWith("zip:", StringComparison.OrdinalIgnoreCase) ||
                 rawQuery.StartsWith("archive:", StringComparison.OrdinalIgnoreCase))
        {
            filterDirectoryOnly = false;
            filterExtensions = ArchiveExtensions;
            query = rawQuery[(rawQuery.IndexOf(':') + 1)..].Trim();
        }
        else if (rawQuery.StartsWith("ext:", StringComparison.OrdinalIgnoreCase))
        {
            filterDirectoryOnly = false;
            var extPart = rawQuery["ext:".Length..].Trim();
            var spaceIdx = extPart.IndexOf(' ');
            if (spaceIdx > 0)
            {
                var targetExt = extPart[..spaceIdx].TrimStart('.');
                filterExtensions = new(StringComparer.OrdinalIgnoreCase) { "." + targetExt };
                query = extPart[spaceIdx..].Trim();
            }
            else
            {
                var targetExt = extPart.TrimStart('.');
                filterExtensions = new(StringComparer.OrdinalIgnoreCase) { "." + targetExt };
                query = string.Empty;
            }
        }

        var snapshot = _cachedSnapshot;
        if (string.IsNullOrWhiteSpace(query))
        {
            // If user just typed prefix (e.g. "dir:" or "pdf:"), list all recent matching items lock-free
            var prefixInitial = new List<QueryResult>(25);
            for (int i = 0; i < snapshot.Length && prefixInitial.Count < 25; i++)
            {
                var file = snapshot[i].File;
                if ((filterDirectoryOnly == null || file.IsDirectory == filterDirectoryOnly.Value) &&
                    (filterExtensions == null || filterExtensions.Contains(file.Extension ?? string.Empty)))
                {
                    prefixInitial.Add(CreateFileQueryResult(
                        id: file.Id,
                        name: file.Name,
                        path: file.Path,
                        extension: file.Extension,
                        subText: file.IsDirectory ? $"{file.Path} • Folder" : $"{file.Path} • {FormatFileSize(file.SizeBytes)}",
                        score: 50.0,
                        isDir: file.IsDirectory,
                        isSemanticMatch: false
                    ));
                }
            }

            return Task.FromResult<IEnumerable<QueryResult>>(prefixInitial);
        }

        // 3. Local Semantic Analysis (Zero-NPU Natural Language File Matcher)
        var semanticIntent = SemanticMatcher.AnalyzeQuery(query);
        bool hasSemantic = semanticIntent.HasSemanticIntent;

        // 4. Fuzzy & Semantic Search in cached files and folders (keep only top 50 without full sort)
        var topCandidates = new List<(CachedFileEntry Entry, double EffectiveScore, bool IsSemantic)>(MaxTopResults);
        var preparedQuery = FuzzyMatcher.PrepareQuery(query);

        for (int i = 0; i < snapshot.Length; i++)
        {
            var entry = snapshot[i];
            var file = entry.File;
            if (context.CancellationToken.IsCancellationRequested)
                break;

            if (filterDirectoryOnly.HasValue && file.IsDirectory != filterDirectoryOnly.Value)
                continue;

            if (filterExtensions != null && !filterExtensions.Contains(file.Extension ?? string.Empty))
                continue;

            var fuzzyScore = FuzzyMatcher.Score(
                file.Name,
                in preparedQuery,
                entry.UnaccentName,
                entry.FuzzyNormalizedName,
                entry.UnaccentFuzzyNormalizedName);
            var semanticScore = hasSemantic
                ? SemanticMatcher.EvaluateFileSemanticScore(file.Name, file.Extension, file.Path, semanticIntent, entry.NormalizedName)
                : 0.0;
            var combinedScore = fuzzyScore + semanticScore;

            if (combinedScore >= 35.0 || semanticScore >= 35.0)
            {
                var effectiveScore = file.IsDirectory ? combinedScore + 2.0 : combinedScore;
                var isSemantic = semanticScore >= 25.0;
                InsertTopCandidate(topCandidates, (entry, effectiveScore, isSemantic), MaxTopResults);
            }
        }

        var results = new List<QueryResult>(topCandidates.Count);
        foreach (var (entry, effectiveScore, isSemantic) in topCandidates)
        {
            var file = entry.File;
            var isDir = file.IsDirectory;
            var semanticBadge = isSemantic ? " [🎯 AI Semantic]" : "";
            var subText = isDir ? $"{file.Path} • Folder{semanticBadge}" : $"{file.Path} • {FormatFileSize(file.SizeBytes)}{semanticBadge}";

            results.Add(CreateFileQueryResult(
                id: file.Id,
                name: file.Name,
                path: file.Path,
                extension: file.Extension,
                subText: subText,
                score: effectiveScore,
                isDir: isDir,
                isSemanticMatch: isSemantic
            ));
        }

        return Task.FromResult<IEnumerable<QueryResult>>(results);
    }

    private static void InsertTopCandidate(
        List<(CachedFileEntry Entry, double EffectiveScore, bool IsSemantic)> top,
        (CachedFileEntry Entry, double EffectiveScore, bool IsSemantic) candidate,
        int limit)
    {
        if (top.Count == limit && CompareCandidate(candidate, top[^1]) >= 0)
            return;

        int insertAt = top.Count;
        while (insertAt > 0 && CompareCandidate(candidate, top[insertAt - 1]) < 0)
        {
            insertAt--;
        }

        if (top.Count < limit)
        {
            top.Insert(insertAt, candidate);
        }
        else
        {
            top.RemoveAt(limit - 1);
            top.Insert(insertAt, candidate);
        }
    }

    private static int CompareCandidate(
        (CachedFileEntry Entry, double EffectiveScore, bool IsSemantic) a,
        (CachedFileEntry Entry, double EffectiveScore, bool IsSemantic) b)
    {
        int scoreCmp = b.EffectiveScore.CompareTo(a.EffectiveScore);
        return scoreCmp != 0 ? scoreCmp : a.Entry.File.Name.Length.CompareTo(b.Entry.File.Name.Length);
    }

    private static bool IsDirectPathQuery(string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return false;

        if (query.Length >= 2 && char.IsLetter(query[0]) && query[1] == ':')
            return true;

        if (query.StartsWith(@"\\") || query.StartsWith("/") || query.StartsWith(@"\"))
            return true;

        if (query.StartsWith("~") || query.StartsWith(@".\") || query.StartsWith(@"..\"))
            return true;

        return false;
    }

    private List<QueryResult> HandleDirectPathQuery(string inputPath)
    {
        var results = new List<QueryResult>();
        try
        {
            string resolvedPath = inputPath;
            if (resolvedPath.StartsWith("~"))
            {
                var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                resolvedPath = Path.Combine(userProfile, resolvedPath.TrimStart('~', '/', '\\'));
            }

            // Check if exact directory exists
            if (Directory.Exists(resolvedPath))
            {
                var dirInfo = new DirectoryInfo(resolvedPath);
                foreach (var dir in dirInfo.EnumerateDirectories())
                {
                    if ((dir.Attributes & FileAttributes.Hidden) != 0) continue;
                    results.Add(CreateFileQueryResult(
                        id: dir.FullName,
                        name: dir.Name,
                        path: dir.FullName,
                        extension: null,
                        subText: $"{dir.FullName} • Folder",
                        score: 250.0,
                        isDir: true,
                        isSemanticMatch: false
                    ));
                    if (results.Count >= 40) break;
                }

                foreach (var file in dirInfo.EnumerateFiles())
                {
                    if ((file.Attributes & FileAttributes.Hidden) != 0) continue;
                    results.Add(CreateFileQueryResult(
                        id: file.FullName,
                        name: file.Name,
                        path: file.FullName,
                        extension: file.Extension,
                        subText: $"{file.FullName} • {FormatFileSize(file.Length)}",
                        score: 240.0,
                        isDir: false,
                        isSemanticMatch: false
                    ));
                    if (results.Count >= 80) break;
                }
            }
            else
            {
                // Parent directory search with prefix
                var parent = Path.GetDirectoryName(resolvedPath);
                var pattern = Path.GetFileName(resolvedPath);

                if (!string.IsNullOrEmpty(parent) && Directory.Exists(parent))
                {
                    var parentInfo = new DirectoryInfo(parent);
                    foreach (var dir in parentInfo.EnumerateDirectories())
                    {
                        if ((dir.Attributes & FileAttributes.Hidden) != 0) continue;
                        if (string.IsNullOrEmpty(pattern) || dir.Name.StartsWith(pattern, StringComparison.OrdinalIgnoreCase))
                        {
                            results.Add(CreateFileQueryResult(
                                id: dir.FullName,
                                name: dir.Name,
                                path: dir.FullName,
                                extension: null,
                                subText: $"{dir.FullName} • Folder",
                                score: 230.0,
                                isDir: true,
                                isSemanticMatch: false
                            ));
                        }
                    }

                    foreach (var file in parentInfo.EnumerateFiles())
                    {
                        if ((file.Attributes & FileAttributes.Hidden) != 0) continue;
                        if (string.IsNullOrEmpty(pattern) || file.Name.StartsWith(pattern, StringComparison.OrdinalIgnoreCase))
                        {
                            results.Add(CreateFileQueryResult(
                                id: file.FullName,
                                name: file.Name,
                                path: file.FullName,
                                extension: file.Extension,
                                subText: $"{file.FullName} • {FormatFileSize(file.Length)}",
                                score: 220.0,
                                isDir: false,
                                isSemanticMatch: false
                            ));
                        }
                    }
                }
            }
        }
        catch
        {
            // Silently ignore path parsing exceptions
        }

        return results;
    }

    private QueryResult CreateFileQueryResult(string id, string name, string path, string? extension, string subText, double score, bool isDir, bool isSemanticMatch = false)
    {
        var glyph = GetGlyphForExtension(extension, isDir);
        var isExecutable = !isDir && !string.IsNullOrEmpty(extension) && ExecutableExtensions.Contains(extension);

        var actions = new List<ResultAction>
        {
            ActionRunner.CreateProcessAction(path, null, runAsAdmin: false, customName: isDir ? "Open Folder" : "Open")
        };

        if (isExecutable)
        {
            actions.Add(ActionRunner.CreateProcessAction(path, null, runAsAdmin: true));
        }
        else if (isDir)
        {
            // Open terminal as admin in directory safely without command injection
            actions.Add(new ResultAction
            {
                Name = "Open Terminal as Admin here",
                Description = "Launch PowerShell as administrator in this directory",
                IconGlyph = "🛡️",
                ShortcutHint = "Ctrl+Shift+Enter",
                SyncAction = () =>
                {
                    try
                    {
                        Process.Start(new ProcessStartInfo
                        {
                            FileName = "powershell.exe",
                            Arguments = "-NoExit",
                            WorkingDirectory = path,
                            Verb = "runas",
                            UseShellExecute = true
                        });
                    }
                    catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
                    {
                        // User canceled UAC prompt
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"[FileIndexer] Failed to start elevated terminal: {ex.Message}");
                    }
                }
            });

            // Open normal terminal in directory safely without command injection
            actions.Add(new ResultAction
            {
                Name = "Open in Terminal",
                Description = "Launch PowerShell in this directory",
                IconGlyph = "💻",
                ShortcutHint = "Alt+Enter",
                SyncAction = () =>
                {
                    try
                    {
                        Process.Start(new ProcessStartInfo
                        {
                            FileName = "powershell.exe",
                            Arguments = "-NoExit",
                            WorkingDirectory = path,
                            UseShellExecute = true
                        });
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"[FileIndexer] Failed to start terminal: {ex.Message}");
                    }
                }
            });

            // Open in VS Code safely without cmd.exe string injection
            actions.Add(new ResultAction
            {
                Name = "Open in VS Code",
                Description = "Open directory in Visual Studio Code",
                IconGlyph = "📝",
                ShortcutHint = "Ctrl+Shift+V",
                SyncAction = () =>
                {
                    try
                    {
                        Process.Start(new ProcessStartInfo
                        {
                            FileName = "code",
                            Arguments = $"\"{path.Replace("\"", "\\\"")}\"",
                            WorkingDirectory = path,
                            CreateNoWindow = true,
                            UseShellExecute = true
                        });
                    }
                    catch
                    {
                        try
                        {
                            Process.Start(new ProcessStartInfo
                            {
                                FileName = "cmd.exe",
                                Arguments = "/c code .",
                                WorkingDirectory = path,
                                CreateNoWindow = true,
                                UseShellExecute = false
                            });
                        }
                        catch (Exception ex)
                        {
                            Debug.WriteLine($"[FileIndexer] Failed to start VS Code: {ex.Message}");
                        }
                    }
                }
            });
        }
        else
        {
            // AI Copilot Actions for Files (RAG & Local Summarization)
            if (IsTextOrDocumentExtension(extension))
            {
                actions.Add(new ResultAction
                {
                    Name = "✨ Tóm tắt tài liệu với AI",
                    Description = "Trích xuất ý chính của tệp với mô hình Ollama cục bộ",
                    IconGlyph = "🤖",
                    ShortcutHint = "Ctrl+Alt+S",
                    SyncAction = () => ExecuteAiSummarizeFile(path, name)
                });

                actions.Add(new ResultAction
                {
                    Name = "💬 Chat với tài liệu này (Local RAG)",
                    Description = "Đặt câu hỏi trực tiếp dựa trên nội dung tệp",
                    IconGlyph = "💡",
                    ShortcutHint = "Ctrl+Alt+C",
                    SyncAction = () => ExecuteAiChatFile(path, name)
                });
            }
        }

        actions.Add(ActionRunner.CreateOpenFolderAction(path));
        actions.Add(ActionRunner.CreateCopyPathAction(path));

        return new QueryResult
        {
            Id = id,
            Title = name,
            Subtitle = subText,
            Score = score,
            Type = isDir ? ResultType.Folder : ResultType.File,
            IconPath = path,
            IconGlyph = glyph,
            Metadata = new Dictionary<string, string>
            {
                ["Path"] = path,
                ["Extension"] = extension ?? string.Empty,
                ["IsDirectory"] = isDir.ToString(),
                ["IsSemanticMatch"] = isSemanticMatch.ToString()
            },
            Actions = actions
        };
    }

    private static bool IsTextOrDocumentExtension(string? ext)
    {
        if (string.IsNullOrEmpty(ext)) return false;
        var e = ext.ToLowerInvariant();
        return e is ".txt" or ".md" or ".json" or ".csv" or ".xml" or ".log" or ".sql"
            or ".cs" or ".py" or ".js" or ".ts" or ".html" or ".css" or ".cpp" or ".c" or ".h"
            or ".docx" or ".pdf" or ".rtf";
    }

    private void ExecuteAiSummarizeFile(string filePath, string fileName)
    {
        try
        {
            var content = ReadFileContentSnippet(filePath, maxChars: 6000);
            var prompt = $"Hãy đọc và tóm tắt ngắn gọn, súc tích các ý chính của tài liệu '{fileName}':\n\n```\n{content}\n```";
            OnRequestOpenAiWithFile?.Invoke(prompt, null);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[FileIndexer] AI Summarize error: {ex.Message}");
        }
    }

    private void ExecuteAiChatFile(string filePath, string fileName)
    {
        try
        {
            var content = ReadFileContentSnippet(filePath, maxChars: 6000);
            var prompt = $"Tôi muốn hỏi về tài liệu '{fileName}':\n\n```\n{content}\n```\n\nHãy giải thích ngắn gọn nội dung tổng quan của tài liệu này và những thông tin đáng chú ý nhất.";
            OnRequestOpenAiWithFile?.Invoke(prompt, null);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[FileIndexer] AI Chat error: {ex.Message}");
        }
    }

    private static string ReadFileContentSnippet(string filePath, int maxChars)
    {
        if (!File.Exists(filePath)) return string.Empty;
        try
        {
            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream);
            var buffer = new char[maxChars];
            int read = reader.Read(buffer, 0, maxChars);
            return new string(buffer, 0, read);
        }
        catch
        {
            return $"[Tài liệu: {Path.GetFileName(filePath)}]";
        }
    }

    private static string GetGlyphForExtension(string? ext, bool isDir)
    {
        if (isDir) return "📁";
        if (string.IsNullOrWhiteSpace(ext)) return "📄";

        ext = ext.ToLowerInvariant();
        return ext switch
        {
            ".exe" or ".msi" or ".bat" or ".cmd" or ".ps1" => "⚙️",
            ".txt" or ".md" or ".doc" or ".docx" or ".pdf" or ".rtf" => "📄",
            ".xls" or ".xlsx" or ".csv" => "📊",
            ".ppt" or ".pptx" => "📽️",
            ".png" or ".jpg" or ".jpeg" or ".gif" or ".bmp" or ".svg" or ".webp" or ".ico" => "🖼️",
            ".mp3" or ".wav" or ".flac" or ".m4a" or ".ogg" => "🎵",
            ".mp4" or ".mkv" or ".avi" or ".mov" or ".wmv" or ".flv" => "🎬",
            ".zip" or ".rar" or ".7z" or ".tar" or ".gz" => "📦",
            ".cs" or ".cpp" or ".c" or ".h" or ".py" or ".js" or ".ts" or ".html" or ".css" or ".json" or ".xml" or ".sql" => "💻",
            _ => "📄"
        };
    }

    private static string FormatFileSize(long bytes)
    {
        if (bytes <= 0) return "0 B";
        string[] suffixes = ["B", "KB", "MB", "GB", "TB"];
        int suffixIndex = 0;
        double doubleBytes = bytes;

        while (doubleBytes >= 1024 && suffixIndex < suffixes.Length - 1)
        {
            doubleBytes /= 1024;
            suffixIndex++;
        }

        return $"{doubleBytes:0.##} {suffixes[suffixIndex]}";
    }
}
