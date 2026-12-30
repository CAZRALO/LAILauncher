using System.Diagnostics;
using System.IO;
using Path = System.IO.Path;
using Launcher.AI;
using Launcher.Core.Plugins;
using Launcher.Core.Search;
using Launcher.Core.Utilities;
using Launcher.Database;
using Launcher.Database.Models;
using Launcher.Database.Repositories;
using Launcher.Indexer;
using Launcher.SDK;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Launcher.Core.Tests;

public class OptimizationAndRegressionTests
{
    private static string CreateTempDbPath() =>
        Path.Combine(Path.GetTempPath(), $"lailauncher_opt_test_{Guid.NewGuid():N}.db");

    private static void CleanupDb(string path)
    {
        SqliteConnection.ClearAllPools();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        if (File.Exists(path))
        {
            try { File.Delete(path); } catch { }
        }
    }

    [Fact]
    public async Task AppRepository_Sqlite_PreservesLaunchCountIconPathAndTimestamps()
    {
        var dbPath = CreateTempDbPath();
        try
        {
            var factory = new SqliteConnectionFactory(dbPath);
            new DatabaseInitializer(factory).Initialize();
            var repo = new AppRepository(factory);

            var app = new AppEntity
            {
                Id = "app_test_1",
                Name = "Visual Studio Code",
                Path = @"C:\Program Files\VSCode\Code.exe",
                Arguments = "--new-window",
                IconPath = @"C:\Program Files\VSCode\Code.ico",
                Source = "Registry",
                LaunchCount = 7,
                LastUsed = 1_700_000_000_000L,
                CreatedAt = 1_690_000_000_000L
            };

            await repo.UpsertAsync(app);
            var loadedAll = (await repo.GetAllAsync()).ToList();
            var loadedOne = await repo.GetByIdAsync("app_test_1");

            Assert.Single(loadedAll);
            Assert.NotNull(loadedOne);
            foreach (var item in new[] { loadedAll[0], loadedOne! })
            {
                Assert.Equal(7, item.LaunchCount);
                Assert.Equal(@"C:\Program Files\VSCode\Code.ico", item.IconPath);
                Assert.Equal(1_700_000_000_000L, item.LastUsed);
                Assert.Equal(1_690_000_000_000L, item.CreatedAt);
                Assert.Equal("--new-window", item.Arguments);
            }
        }
        finally
        {
            CleanupDb(dbPath);
        }
    }

    [Fact]
    public async Task AppRepository_And_FileRepository_UpsertBatchAsync_WorksInTransaction()
    {
        var dbPath = CreateTempDbPath();
        try
        {
            var factory = new SqliteConnectionFactory(dbPath);
            new DatabaseInitializer(factory).Initialize();
            var appRepo = new AppRepository(factory);
            var fileRepo = new FileRepository(factory);

            var apps = Enumerable.Range(1, 50).Select(i => new AppEntity
            {
                Id = $"app_{i}",
                Name = $"App {i}",
                Path = $@"C:\Apps\app_{i}.exe",
                Source = "StartMenu",
                CreatedAt = 1000 + i
            }).ToList();

            await appRepo.UpsertBatchAsync(apps);
            apps[0].Name = "App 1 Updated";
            await appRepo.UpsertBatchAsync(apps);

            var allApps = (await appRepo.GetAllAsync()).ToList();
            Assert.Equal(50, allApps.Count);
            Assert.Contains(allApps, a => a.Name == "App 1 Updated");

            var files = Enumerable.Range(1, 200).Select(i => new FileEntity
            {
                Id = $"file_{i}",
                Name = $"doc_{i}.pdf",
                Path = $@"C:\Docs\doc_{i}.pdf",
                Extension = ".pdf",
                SizeBytes = 1024 + i,
                IsDirectory = false,
                ModifiedTime = 2000 + i,
                IndexedAt = 3000 + i
            }).ToList();

            await fileRepo.UpsertBatchAsync(files);
            files[0].SizeBytes = 9999;
            await fileRepo.UpsertBatchAsync(files);

            var allFiles = (await fileRepo.GetAllAsync()).ToList();
            Assert.Equal(200, allFiles.Count);
            Assert.Contains(allFiles, f => f.SizeBytes == 9999);
        }
        finally
        {
            CleanupDb(dbPath);
        }
    }

    [Fact]
    public async Task SettingsRepository_GetAllAsync_ReturnsAllPersistedSettings()
    {
        var dbPath = CreateTempDbPath();
        try
        {
            var factory = new SqliteConnectionFactory(dbPath);
            new DatabaseInitializer(factory).Initialize();
            var repo = new SettingsRepository(factory);

            await repo.SetAsync("AppTheme", "Aurora");
            await repo.SetAsync("AppLanguage", "vi");
            await repo.SetAsync("AppGlassOpacity", "0.90");

            var all = await repo.GetAllAsync();
            Assert.Equal(3, all.Count);
            Assert.Equal("Aurora", all["AppTheme"]);
            Assert.Equal("vi", all["AppLanguage"]);
            Assert.Equal("0.90", all["AppGlassOpacity"]);
        }
        finally
        {
            CleanupDb(dbPath);
        }
    }

    [Fact]
    public async Task SearchHistoryRepository_GetUsageCountsAsync_HandlesOver1000ResultIdsWithoutSqliteLimitError()
    {
        var dbPath = CreateTempDbPath();
        try
        {
            var factory = new SqliteConnectionFactory(dbPath);
            new DatabaseInitializer(factory).Initialize();
            var repo = new SearchHistoryRepository(factory);

            await repo.AddAsync("report", "item_500", "File");
            await repo.AddAsync("report", "item_500", "File");
            await repo.AddAsync("report", "item_1200", "File");

            var ids = Enumerable.Range(1, 1500).Select(i => $"item_{i}").ToList();
            var counts = await repo.GetUsageCountsAsync("report", ids);

            Assert.Equal(2, counts["item_500"]);
            Assert.Equal(1, counts["item_1200"]);
            Assert.False(counts.ContainsKey("item_1"));
        }
        finally
        {
            CleanupDb(dbPath);
        }
    }

    [Fact]
    public void SemanticMatcher_EvaluateFileSemanticScore_MatchesUppercaseExtensions()
    {
        var reportIntent = SemanticMatcher.AnalyzeQuery("báo cáo tài chính");
        var pdfUpperScore = SemanticMatcher.EvaluateFileSemanticScore(
            "Q4_SUMMARY.PDF",
            ".PDF",
            @"D:\Docs\Q4_SUMMARY.PDF",
            reportIntent);
        Assert.True(pdfUpperScore >= 25.0);

        var photoIntent = SemanticMatcher.AnalyzeQuery("ảnh hoàng hôn");
        var jpgUpperScore = SemanticMatcher.EvaluateFileSemanticScore(
            "IMG_001.JPG",
            ".JPG",
            @"D:\Photos\IMG_001.JPG",
            photoIntent);
        Assert.True(jpgUpperScore >= 25.0);
    }

    [Theory]
    [InlineData("tan(0)", 0.0)]
    [InlineData("abs(-42)", 42.0)]
    [InlineData("log(100)", 2.0)]
    [InlineData("(2 + 3) ^ 2", 25.0)]
    [InlineData("2 x 3", 6.0)]
    [InlineData("4X5", 20.0)]
    public void CalculatorEvaluator_SupportsExtendedFunctionsAndSafeMultiplyX(string expr, double expected)
    {
        var ok = CalculatorEvaluator.TryEvaluate(expr, out var val, out var formatted);
        Assert.True(ok, $"Expected '{expr}' to evaluate.");
        Assert.Equal(expected, val, 4);
        Assert.False(string.IsNullOrWhiteSpace(formatted));
    }

    [Theory]
    [InlineData("firefox-1")]
    [InlineData("tax + 1")]
    [InlineData("report-2025.pdf")]
    public void CalculatorEvaluator_IgnoresWordsContainingXOrHyphens(string expr)
    {
        var ok = CalculatorEvaluator.TryEvaluate(expr, out _, out _);
        Assert.False(ok);
    }

    [Fact]
    public async Task WindowsSettingsPlugin_ExplicitSetFilter_ExcludesUnrelatedSettings()
    {
        var plugin = new WindowsSettingsPlugin();
        var results = (await plugin.QueryAsync(new QueryContext("set wifi"))).ToList();

        Assert.NotEmpty(results);
        Assert.Contains(results, r => r.Title.Contains("Wi-Fi", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(results, r => r.Title.Contains("Mouse", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(results, r => r.Title.Contains("Printers", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task AppIndexer_NotifyAppLaunched_BoostsScoreImmediatelyInSession()
    {
        var repo = new InMemorySingleAppRepo(
        [
            new AppEntity { Id = "app_a", Name = "NoteAlpha", Path = @"C:\Apps\NoteAlpha.exe", LaunchCount = 0 },
            new AppEntity { Id = "app_b", Name = "NoteBeta", Path = @"C:\Apps\NoteBeta.exe", LaunchCount = 0 }
        ]);

        var indexer = new AppIndexer(repo);
        await indexer.InitializeAsync();

        var before = (await indexer.QueryAsync(new QueryContext("note"))).ToDictionary(r => r.Id, r => r.Score);
        indexer.NotifyAppLaunched("app_b");
        indexer.NotifyAppLaunched("app_b");
        var after = (await indexer.QueryAsync(new QueryContext("note"))).ToDictionary(r => r.Id, r => r.Score);

        Assert.True(after["app_b"] > before["app_b"]);
        Assert.Equal(before["app_a"], after["app_a"], 4);
    }

    [Fact]
    public async Task FileIndexer_QueryAsync_CapsResultMaterializationAndStaysFastOn5000Files()
    {
        var files = Enumerable.Range(1, 5000).Select(i => new FileEntity
        {
            Id = $"f_{i}",
            Name = i % 10 == 0 ? $"project_report_{i}.pdf" : $"document_archive_{i}.txt",
            Path = $@"C:\Data\Sub\file_{i}.pdf",
            Extension = i % 10 == 0 ? ".pdf" : ".txt",
            SizeBytes = 2048,
            IsDirectory = false
        }).ToList();

        var repo = new MockFileRepository(files);
        var indexer = new FileIndexer(repo);
        await indexer.InitializeAsync();

        var sw = Stopwatch.StartNew();
        var results = (await indexer.QueryAsync(new QueryContext("project_report"))).ToList();
        sw.Stop();

        Assert.NotEmpty(results);
        Assert.True(results.Count <= 50, $"Expected <= 50 materialized results, got {results.Count}");
        Assert.True(sw.ElapsedMilliseconds < 500, $"Query on 5000 files took {sw.ElapsedMilliseconds}ms");
    }

    [Fact]
    public async Task AppRepository_And_FileRepository_GetCountAsync_ReturnsAccurateCounts()
    {
        var dbPath = CreateTempDbPath();
        try
        {
            var factory = new SqliteConnectionFactory(dbPath);
            new DatabaseInitializer(factory).Initialize();
            var appRepo = new AppRepository(factory);
            var fileRepo = new FileRepository(factory);

            await appRepo.UpsertBatchAsync(
            [
                new AppEntity { Id = "a1", Name = "App1", Path = @"C:\a1.exe", Source = "StartMenu", CreatedAt = 1 },
                new AppEntity { Id = "a2", Name = "App2", Path = @"C:\a2.exe", Source = "StartMenu", CreatedAt = 2 }
            ]);
            await fileRepo.UpsertBatchAsync(
            [
                new FileEntity { Id = "f1", Name = "f1.txt", Path = @"C:\f1.txt", Extension = ".txt", IndexedAt = 1 },
                new FileEntity { Id = "f2", Name = "f2.txt", Path = @"C:\f2.txt", Extension = ".txt", IndexedAt = 2 },
                new FileEntity { Id = "f3", Name = "f3.txt", Path = @"C:\f3.txt", Extension = ".txt", IndexedAt = 3 }
            ]);

            Assert.Equal(2, await appRepo.GetCountAsync());
            Assert.Equal(3, await fileRepo.GetCountAsync());
        }
        finally
        {
            CleanupDb(dbPath);
        }
    }

    [Fact]
    public async Task FileRepository_DeleteOlderThanAsync_PrunesStaleEntries()
    {
        var dbPath = CreateTempDbPath();
        try
        {
            var factory = new SqliteConnectionFactory(dbPath);
            new DatabaseInitializer(factory).Initialize();
            var fileRepo = new FileRepository(factory);

            await fileRepo.UpsertBatchAsync(
            [
                new FileEntity { Id = "old1", Name = "old.txt", Path = @"C:\old.txt", Extension = ".txt", IndexedAt = 1000 },
                new FileEntity { Id = "new1", Name = "new.txt", Path = @"C:\new.txt", Extension = ".txt", IndexedAt = 2000 }
            ]);

            await fileRepo.DeleteOlderThanAsync(1500);
            var remaining = (await fileRepo.GetAllAsync()).ToList();

            Assert.Single(remaining);
            Assert.Equal("new1", remaining[0].Id);
        }
        finally
        {
            CleanupDb(dbPath);
        }
    }

    [Fact]
    public async Task SettingsRepository_SetBatchAsync_PersistsAllKeysAtomically()
    {
        var dbPath = CreateTempDbPath();
        try
        {
            var factory = new SqliteConnectionFactory(dbPath);
            new DatabaseInitializer(factory).Initialize();
            var repo = new SettingsRepository(factory);

            await repo.SetBatchAsync(
            [
                new("KeyA", "ValA"),
                new("KeyB", "ValB"),
                new("KeyC", "ValC")
            ]);

            var all = await repo.GetAllAsync();
            Assert.Equal("ValA", all["KeyA"]);
            Assert.Equal("ValB", all["KeyB"]);
            Assert.Equal("ValC", all["KeyC"]);
        }
        finally
        {
            CleanupDb(dbPath);
        }
    }

    [Fact]
    public async Task AIPlugin_WhenIntentClassifierDisabled_SkipsImplicitInference_AllowsExplicitPrefix()
    {
        var mockProvider = new MockAiProvider();
        using var classifier = new IntentClassifier();
        var plugin = new AIPlugin(mockProvider, classifier)
        {
            EnableIntentClassifier = false
        };

        var implicitResults = (await plugin.QueryAsync(new QueryContext("giải thích định lý pythagore là gì"))).ToList();
        Assert.Empty(implicitResults);

        var explicitResults = (await plugin.QueryAsync(new QueryContext("ai: giải thích định lý pythagore"))).ToList();
        Assert.NotEmpty(explicitResults);
        Assert.Equal(ResultType.AI, explicitResults[0].Type);
    }

    [Fact]
    public async Task QueryPipeline_ExplicitPluginPrefix_FastRoutesToTargetProviderOnly()
    {
        var ranking = new RankingEngine();
        var pipeline = new QueryPipeline(ranking);
        var spy = new CountingSpyProvider();

        pipeline.RegisterProvider(spy);
        pipeline.RegisterProvider(new SystemCommandsPlugin());
        pipeline.RegisterProvider(new WebSearchPlugin());

        var sysResults = await pipeline.ExecuteAsync("sys battery");
        Assert.NotEmpty(sysResults);
        Assert.Equal(0, spy.CallCount);

        var webResults = await pipeline.ExecuteAsync("yt lofi chill");
        Assert.NotEmpty(webResults);
        Assert.Equal(0, spy.CallCount);

        await pipeline.ExecuteAsync("notepad");
        Assert.Equal(1, spy.CallCount);
    }

    [Theory]
    [InlineData("Visual Studio Code", "Visual")]
    [InlineData("Visual Studio Code", "vsc")]
    [InlineData("CPU-Info", "cpuinfo")]
    [InlineData("Google Gemini", "gemini google")]
    [InlineData("Notepad", "notepd")]
    [InlineData("Báo cáo tài chính 2026.xlsx", "tai chinh")]
    [InlineData("Báo cáo tài chính 2026.xlsx", "báo cáo")]
    [InlineData("abcdef", "bdf")]
    [InlineData("---", "abc")]
    [InlineData("very_long_file_name_with_many_segments_0123456789_0123456789_0123456789_0123456789_0123456789_0123456789_0123456789_0123456789_final_report.pdf", "final report")]
    public void FuzzyMatcher_PreparedQueryAndPrecomputedTarget_MatchesLegacyScore(string target, string query)
    {
        var unaccentTarget = VietnameseTextHelper.HasNonAscii(target.AsSpan())
            ? VietnameseTextHelper.RemoveDiacritics(target)
            : target;
        var normTarget = FuzzyMatcher.Normalize(target);
        var unaccentNormTarget = ReferenceEquals(unaccentTarget, target) ? normTarget : FuzzyMatcher.Normalize(unaccentTarget);
        var prepared = FuzzyMatcher.PrepareQuery(query);

        var legacy = FuzzyMatcher.Score(target, query);
        var fast = FuzzyMatcher.Score(target, in prepared, unaccentTarget, normTarget, unaccentNormTarget);

        Assert.Equal(legacy, fast, 4);
    }

    [Fact]
    public void FuzzyMatcher_PrecomputedHotPath_ZeroAllocatesAcross5000Candidates()
    {
        var targets = Enumerable.Range(0, 5000)
            .Select(i =>
            {
                var name = i % 10 == 0 ? $"Financial_Report_{i}.xlsx" : $"Archive_Document_{i}.txt";
                var norm = FuzzyMatcher.Normalize(name);
                return (Name: name, Norm: norm);
            })
            .ToArray();

        var query = FuzzyMatcher.PrepareQuery("fin report");
        double sink = 0;
        for (int i = 0; i < targets.Length; i++)
        {
            sink += FuzzyMatcher.Score(targets[i].Name, in query, targets[i].Name, targets[i].Norm, targets[i].Norm);
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < targets.Length; i++)
        {
            sink += FuzzyMatcher.Score(targets[i].Name, in query, targets[i].Name, targets[i].Norm, targets[i].Norm);
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(sink > 0);
        Assert.Equal(0, allocated);
    }

    [Fact]
    public void NtfsUsnScanner_BuildFileEntitiesForRoots_EnforcesDepthHiddenIgnoredAndCycles()
    {
        const uint Dir = 0x10;
        const uint Hidden = 0x02;
        const uint SystemAttr = 0x04;
        const uint FileAttr = 0x80;

        const ulong RootFrn = 100;
        const ulong RootFrnWithSeq = 0x0005000000000064UL; // same 48-bit index 100 with sequence number

        var records = new List<NtfsUsnScanner.RawUsnRecord>
        {
            new(101, RootFrnWithSeq, "Docs", Dir),
            new(102, 101, "Sub", Dir),
            new(103, 102, "TooDeep", Dir),
            new(104, RootFrnWithSeq, "node_modules", Dir),
            new(105, RootFrnWithSeq, "SecretDir", Dir | Hidden),
            new(106, 106, "SelfCycle", Dir),
            new(201, RootFrnWithSeq, "top.pdf", FileAttr),
            new(202, 101, "mid.txt", FileAttr),
            new(203, 102, "depth2.docx", FileAttr),
            new(204, 103, "depth3_excluded.txt", FileAttr),
            new(205, 104, "ignored_pkg.js", FileAttr),
            new(206, 105, "hidden_child.txt", FileAttr),
            new(207, RootFrnWithSeq, "hidden.txt", FileAttr | Hidden),
            new(208, RootFrnWithSeq, "sys.dat", FileAttr | SystemAttr),
            new(209, 999, "outside.txt", FileAttr)
        };

        var rootFrns = new Dictionary<ulong, string> { [RootFrn] = @"C:\Users\Test\Desktop" };
        var ignored = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "node_modules" };

        var entities = NtfsUsnScanner.BuildFileEntitiesForRoots(records, rootFrns, ignored, maxDepth: 2, maxFiles: 100, indexedAt: 42);
        var names = entities.Select(e => e.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

        Assert.Contains("Desktop", names);
        Assert.Contains("Docs", names);
        Assert.Contains("Sub", names);
        Assert.Contains("top.pdf", names);
        Assert.Contains("mid.txt", names);
        Assert.Contains("depth2.docx", names);
        Assert.DoesNotContain("depth3_excluded.txt", names);
        Assert.DoesNotContain("node_modules", names);
        Assert.DoesNotContain("ignored_pkg.js", names);
        Assert.DoesNotContain("SecretDir", names);
        Assert.DoesNotContain("hidden_child.txt", names);
        Assert.DoesNotContain("hidden.txt", names);
        Assert.DoesNotContain("sys.dat", names);
        Assert.DoesNotContain("outside.txt", names);
        Assert.DoesNotContain("SelfCycle", names);
    }

    [Fact]
    public async Task FileIndexer_FileSystemWatcher_TracksCreateRenameAndDelete()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"lailauncher_watch_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var repo = new MockFileRepository([]);
            using var indexer = new FileIndexer(repo);
            indexer.StartWatching([tempDir]);

            var createdPath = Path.Combine(tempDir, "watcher_alpha_unique.txt");
            var renamedPath = Path.Combine(tempDir, "watcher_beta_unique.txt");

            await File.WriteAllTextAsync(createdPath, "hello");
            Assert.True(await WaitForQueryMatchAsync(indexer, "watcher_alpha_unique", expectPresent: true),
                "Expected created file to appear via FileSystemWatcher.");

            File.Move(createdPath, renamedPath);
            Assert.True(await WaitForQueryMatchAsync(indexer, "watcher_beta_unique", expectPresent: true),
                "Expected renamed file to appear via FileSystemWatcher.");
            Assert.True(await WaitForQueryMatchAsync(indexer, "watcher_alpha_unique", expectPresent: false),
                "Expected old file name to disappear after rename.");

            File.Delete(renamedPath);
            Assert.True(await WaitForQueryMatchAsync(indexer, "watcher_beta_unique", expectPresent: false),
                "Expected deleted file to disappear via FileSystemWatcher.");
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }
    }

    private static async Task<bool> WaitForQueryMatchAsync(FileIndexer indexer, string query, bool expectPresent)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 4000)
        {
            var results = (await indexer.QueryAsync(new QueryContext(query))).ToList();
            bool found = results.Any(r => r.Title.Contains(query, StringComparison.OrdinalIgnoreCase));
            if (found == expectPresent)
                return true;

            await Task.Delay(100);
        }
        return false;
    }

    [Fact]
    public async Task AIPlugin_WithLazyClassifier_DoesNotInstantiateWhenDisabledOrExplicitPrefix()
    {
        var mockProvider = new MockAiProvider();
        var lazyClassifier = new Lazy<IntentClassifier>(() => new IntentClassifier());
        var plugin = new AIPlugin(mockProvider, lazyClassifier)
        {
            EnableIntentClassifier = false
        };

        var implicitResults = (await plugin.QueryAsync(new QueryContext("giải thích định lý pythagore"))).ToList();
        Assert.Empty(implicitResults);
        Assert.False(lazyClassifier.IsValueCreated);

        var explicitResults = (await plugin.QueryAsync(new QueryContext("ai: test prompt"))).ToList();
        Assert.NotEmpty(explicitResults);
        Assert.False(lazyClassifier.IsValueCreated);
    }

    [Fact]
    public void WindowsControlService_GetBrightness_And_Audio_DoNotThrow()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var ex = Record.Exception(() =>
        {
            _ = WindowsControlService.GetBrightness();
            _ = WindowsControlService.GetMasterVolume();
            _ = WindowsControlService.IsMuted();
        });
        Assert.Null(ex);
    }

    private sealed class CountingSpyProvider : ISearchProvider
    {
        public int CallCount { get; private set; }
        public string ProviderId => "spy_provider";
        public string DisplayName => "Spy";
        public int Priority => 1;

        public Task<IEnumerable<QueryResult>> QueryAsync(QueryContext context)
        {
            CallCount++;
            return Task.FromResult<IEnumerable<QueryResult>>([]);
        }
    }

    private sealed class InMemorySingleAppRepo : IAppRepository
    {
        private readonly List<AppEntity> _apps;
        public InMemorySingleAppRepo(List<AppEntity> apps) => _apps = apps;
        public Task<IEnumerable<AppEntity>> GetAllAsync() => Task.FromResult<IEnumerable<AppEntity>>(_apps.ToList());
        public Task<AppEntity?> GetByIdAsync(string id) => Task.FromResult(_apps.FirstOrDefault(a => a.Id == id));
        public Task UpsertAsync(AppEntity app) => Task.CompletedTask;
        public Task UpsertBatchAsync(IEnumerable<AppEntity> apps) => Task.CompletedTask;
        public Task IncrementLaunchCountAsync(string id) => Task.CompletedTask;
    }
}
