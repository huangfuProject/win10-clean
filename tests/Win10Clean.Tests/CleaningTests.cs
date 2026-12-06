using Win10Clean.Core.Cleaning;
using Win10Clean.Core.Rules;
using Win10Clean.Core.Scanning;

namespace Win10Clean.Tests;

public sealed class JunkFileEnumeratorTests : IDisposable
{
    private readonly Sandbox _sandbox = Sandbox.Create();

    public void Dispose() => _sandbox.Dispose();

    private ResolvedTarget Target(JunkRule rule)
    {
        var context = new ScanContext(_sandbox.Root, @"Z:\Win10Clean.Tests\windows", @"Z:\Win10Clean.Tests\programdata");
        return Assert.Single(rule.Resolve(context));
    }

    [Fact]
    public void EnumerateEligible_finds_old_files_recursively_and_reports_size()
    {
        _sandbox.OldFile("Temp/a.txt", 100);
        _sandbox.OldFile("Temp/sub/b.txt", 250);
        _sandbox.WriteFile("Temp/fresh.txt", 999);
        _sandbox.OldFile("Elsewhere/c.txt", 999);

        var items = JunkFileEnumerator.EnumerateEligible(Target(Rules.Temp()), DateTime.UtcNow).ToList();

        Assert.Equal(2, items.Count);
        Assert.Equal(350, items.Sum(item => item.SizeBytes));
        Assert.All(items, item => Assert.Equal(Rules.Category, item.CategoryId));
        Assert.DoesNotContain(items, item => item.Path.EndsWith("fresh.txt", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(items, item => item.Path.EndsWith("c.txt", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void EnumerateEligible_honours_min_age()
    {
        _sandbox.OldFile("Temp/week.txt", 10, daysOld: 7);
        _sandbox.OldFile("Temp/month.txt", 10, daysOld: 30);

        var items = JunkFileEnumerator.EnumerateEligible(Target(Rules.Temp(minAge: TimeSpan.FromDays(14))), DateTime.UtcNow).ToList();

        var item = Assert.Single(items);
        Assert.EndsWith("month.txt", item.Path, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void EnumerateEligible_respects_file_pattern_case_insensitively()
    {
        _sandbox.OldFile("Temp/a.log", 10);
        _sandbox.OldFile("Temp/B.LOG", 10);
        _sandbox.OldFile("Temp/c.txt", 10);

        var items = JunkFileEnumerator.EnumerateEligible(Target(Rules.Temp(pattern: "*.log")), DateTime.UtcNow).ToList();

        Assert.Equal(2, items.Count);
    }

    [Fact]
    public void EnumerateEligible_skips_excluded_patterns()
    {
        _sandbox.OldFile("Temp/keep.txt", 10);
        _sandbox.OldFile("Temp/remove.txt", 10);

        var items = JunkFileEnumerator.EnumerateEligible(Target(Rules.Temp(excluded: ["keep.*"])), DateTime.UtcNow).ToList();

        var item = Assert.Single(items);
        Assert.EndsWith("remove.txt", item.Path, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void EnumerateEligible_can_stay_shallow()
    {
        _sandbox.OldFile("Temp/top.txt", 10);
        _sandbox.OldFile("Temp/sub/deep.txt", 10);

        var items = JunkFileEnumerator.EnumerateEligible(Target(Rules.Temp(recursive: false)), DateTime.UtcNow).ToList();

        var item = Assert.Single(items);
        Assert.EndsWith("top.txt", item.Path, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void EnumerateEligible_skips_system_files_and_directories()
    {
        var system = _sandbox.OldFile("Temp/system.dat", 10);
        File.SetAttributes(system, File.GetAttributes(system) | FileAttributes.System);
        _sandbox.Dir("Temp/folder");

        var items = JunkFileEnumerator.EnumerateEligible(Target(Rules.Temp()), DateTime.UtcNow).ToList();

        Assert.Empty(items);
    }

    [Fact]
    public void EnumerateEligible_returns_nothing_for_missing_root()
    {
        var rule = new JunkRule("x", "t", "d", "\uE74D", JunkScope.User, [new JunkTarget(Path.Combine(_sandbox.Root, "missing"))], TimeSpan.Zero);
        Assert.Empty(JunkFileEnumerator.EnumerateEligible(Target(rule), DateTime.UtcNow));
    }

    [Fact]
    public void EnumerateEligible_honours_cancellation()
    {
        for (var index = 0; index < 20; index++)
        {
            _sandbox.OldFile($"Temp/file{index}.txt", 10);
        }

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.Throws<OperationCanceledException>(() =>
            JunkFileEnumerator.EnumerateEligible(Target(Rules.Temp()), DateTime.UtcNow, cts.Token).ToList());
    }

    [Fact]
    public async Task ParallelScanner_reports_categories_without_touching_files()
    {
        _sandbox.OldFile("Temp/a.txt", 64);
        _sandbox.OldFile("Temp/sub/b.txt", 96);

        var context = new ScanContext(_sandbox.Root, @"Z:\Win10Clean.Tests\windows", @"Z:\Win10Clean.Tests\programdata");
        var scanner = new Win10Clean.Scanner.ParallelJunkScanner(2, TimeProvider.System);
        var report = await scanner.ScanAsync([Rules.Temp()], context, null, CancellationToken.None);

        var category = Assert.Single(report.Categories);
        Assert.Equal(160, category.Bytes);
        Assert.Equal(2, category.Files);
        Assert.True(File.Exists(Path.Combine(_sandbox.Root, "Temp", "a.txt")));
    }
}

public sealed class QuarantineStoreTests : IDisposable
{
    private readonly Sandbox _sandbox = Sandbox.Create();

    public void Dispose() => _sandbox.Dispose();

    private QuarantineStore Store(MutableClock clock) => new(_sandbox.Dir("quarantine"), clock);

    private static JunkItem Item(string path, int bytes) => new(path, bytes, File.GetLastWriteTimeUtc(path), Rules.Category);

    [Fact]
    public void TryMoveToQuarantine_moves_file_and_keeps_relative_layout()
    {
        var clock = new MutableClock();
        var store = Store(clock);
        var sourceRoot = _sandbox.Dir("Temp");
        var file = _sandbox.OldFile("Temp/sub/a.txt", 42);
        var batch = store.CreateBatch();

        var entry = store.TryMoveToQuarantine(batch, Item(file, 42), sourceRoot);

        Assert.NotNull(entry);
        Assert.False(File.Exists(file));
        Assert.True(File.Exists(entry.StoredPath));
        Assert.Equal(42, entry.SizeBytes);
        Assert.Equal(file, entry.OriginalPath);
        Assert.Equal(42, new FileInfo(entry.StoredPath).Length);
        Assert.StartsWith(batch.Directory, entry.StoredPath, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(Rules.Category, Assert.Single(batch.Entries).CategoryId);
    }

    [Fact]
    public void TryMoveToQuarantine_refuses_files_outside_source_root()
    {
        var store = Store(new MutableClock());
        var sourceRoot = _sandbox.Dir("Temp");
        var outside = _sandbox.OldFile("outside.txt", 10);
        var batch = store.CreateBatch();

        Assert.Null(store.TryMoveToQuarantine(batch, Item(outside, 10), sourceRoot));
        Assert.True(File.Exists(outside));
        Assert.Empty(batch.Entries);
    }

    [Fact]
    public void TryMoveToQuarantine_returns_null_for_locked_file_and_leaves_it_alone()
    {
        var store = Store(new MutableClock());
        var sourceRoot = _sandbox.Dir("Temp");
        var file = _sandbox.OldFile("Temp/locked.txt", 10);
        var batch = store.CreateBatch();

        using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Null(store.TryMoveToQuarantine(batch, Item(file, 10), sourceRoot));
        }

        Assert.True(File.Exists(file));
        Assert.Empty(batch.Entries);
    }

    [Fact]
    public void CompleteBatch_writes_a_manifest_that_summary_and_purge_can_read()
    {
        var clock = new MutableClock();
        var store = Store(clock);
        var sourceRoot = _sandbox.Dir("Temp");
        var file = _sandbox.OldFile("Temp/a.txt", 20);
        var batch = store.CreateBatch();
        store.TryMoveToQuarantine(batch, Item(file, 20), sourceRoot);
        store.CompleteBatch(batch);

        Assert.True(File.Exists(Path.Combine(batch.Directory, "manifest.json")));

        var summary = store.GetSummary();
        Assert.Equal(1, summary.BatchCount);
        Assert.Equal(1, summary.EntryCount);
        Assert.Equal(20, summary.Bytes);
    }

    [Fact]
    public void PurgeExpired_removes_only_batches_past_retention()
    {
        var clock = new MutableClock();
        var store = Store(clock);
        var sourceRoot = _sandbox.Dir("Temp");

        var oldFile = _sandbox.OldFile("Temp/old.txt", 100);
        var oldBatch = store.CreateBatch();
        store.TryMoveToQuarantine(oldBatch, Item(oldFile, 100), sourceRoot);
        store.CompleteBatch(oldBatch);

        clock.Advance(TimeSpan.FromDays(15));

        var newFile = _sandbox.OldFile("Temp/new.txt", 30);
        var newBatch = store.CreateBatch();
        store.TryMoveToQuarantine(newBatch, Item(newFile, 30), sourceRoot);
        store.CompleteBatch(newBatch);

        var result = store.PurgeExpired(TimeSpan.FromDays(14));

        Assert.Equal(1, result.BatchesRemoved);
        Assert.Equal(100, result.BytesFreed);
        Assert.False(Directory.Exists(oldBatch.Directory));
        Assert.True(Directory.Exists(newBatch.Directory));

        var summary = store.GetSummary();
        Assert.Equal(1, summary.BatchCount);
        Assert.Equal(30, summary.Bytes);
    }

    [Fact]
    public void PurgeExpired_leaves_directories_without_a_valid_manifest_alone()
    {
        var clock = new MutableClock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var store = Store(clock);
        var quarantineRoot = _sandbox.Dir("quarantine");
        var stray = _sandbox.Dir("quarantine/not-a-batch");
        var marker = Path.Combine(stray, "marker.txt");
        File.WriteAllText(marker, "keep");
        var forged = _sandbox.Dir("quarantine/forged");
        File.WriteAllText(Path.Combine(forged, "manifest.json"), "{\"batchId\":\"someone-else\",\"createdUtc\":\"2020-01-01T00:00:00Z\",\"completed\":true,\"entries\":[]}");

        clock.Advance(TimeSpan.FromDays(400));
        store.PurgeExpired(TimeSpan.FromDays(14));

        Assert.True(File.Exists(marker));
        Assert.True(File.Exists(Path.Combine(forged, "manifest.json")));
        Assert.True(Directory.Exists(quarantineRoot));
    }

    [Fact]
    public void PurgeExpired_does_not_follow_junctions_out_of_the_quarantine()
    {
        var clock = new MutableClock();
        var store = Store(clock);
        var sourceRoot = _sandbox.Dir("Temp");
        var file = _sandbox.OldFile("Temp/a.txt", 5);
        var batch = store.CreateBatch();
        store.TryMoveToQuarantine(batch, Item(file, 5), sourceRoot);
        store.CompleteBatch(batch);

        // 在批次目录里放一个指向外部的目录联接：过期清除时只能删掉联接本身，不能动外面的文件。
        var outside = _sandbox.Dir("outside");
        var innocent = Path.Combine(outside, "innocent.txt");
        File.WriteAllText(innocent, "keep");
        var link = Path.Combine(batch.Directory, "link");
        if (_sandbox.TryCreateJunction(link, outside) is null)
        {
            return;
        }

        clock.Advance(TimeSpan.FromDays(30));
        store.PurgeExpired(TimeSpan.FromDays(14));

        Assert.False(Directory.Exists(batch.Directory));
        Assert.True(File.Exists(innocent));
    }
}

public sealed class QuarantineCleanerTests : IDisposable
{
    private readonly Sandbox _sandbox = Sandbox.Create();

    public void Dispose() => _sandbox.Dispose();

    private ScanContext Context => new(_sandbox.Root, @"Z:\Win10Clean.Tests\windows", @"Z:\Win10Clean.Tests\programdata");

    [Fact]
    public void Clean_moves_only_files_that_qualify_right_now()
    {
        var clock = new MutableClock();
        var store = new QuarantineStore(_sandbox.Dir("quarantine"), clock);
        var cleaner = new QuarantineCleaner(store, clock);
        var oldFile = _sandbox.OldFile("Temp/old.txt", 100);
        var freshFile = _sandbox.WriteFile("Temp/fresh.txt", 50);

        var progress = new List<CleanProgress>();
        var report = cleaner.Clean([Rules.Temp()], Context, new SynchronousProgress<CleanProgress>(progress.Add), CancellationToken.None);

        Assert.False(File.Exists(oldFile));
        Assert.True(File.Exists(freshFile));
        Assert.Equal(1, report.CleanedFiles);
        Assert.Equal(100, report.CleanedBytes);
        Assert.Equal(0, report.SkippedLocked);
        Assert.NotEqual(string.Empty, report.QuarantineBatchId);
        var category = Assert.Single(report.Categories);
        Assert.Equal(Rules.Category, category.CategoryId);
        Assert.NotEmpty(progress);
        Assert.Equal(1, store.GetSummary().EntryCount);
    }

    [Fact]
    public void Clean_counts_locked_files_as_skipped_not_failed()
    {
        var clock = new MutableClock();
        var store = new QuarantineStore(_sandbox.Dir("quarantine"), clock);
        var cleaner = new QuarantineCleaner(store, clock);
        var locked = _sandbox.OldFile("Temp/locked.txt", 10);
        var free = _sandbox.OldFile("Temp/free.txt", 20);

        CleanReport report;
        using (new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            report = cleaner.Clean([Rules.Temp()], Context, null, CancellationToken.None);
        }

        Assert.True(File.Exists(locked));
        Assert.False(File.Exists(free));
        Assert.Equal(1, report.CleanedFiles);
        Assert.Equal(1, report.SkippedLocked);
    }

    [Fact]
    public void Clean_skips_targets_whose_root_is_a_protected_location()
    {
        var clock = new MutableClock();
        var store = new QuarantineStore(_sandbox.Dir("quarantine"), clock);
        var cleaner = new QuarantineCleaner(store, clock);
        var file = _sandbox.OldFile("profile-file.txt", 10);

        // 规则的目标直接指向上下文里的“用户目录”，这种根目录必须被拒绝，文件原地不动。
        var rule = new JunkRule("evil", "t", "d", "\uE74D", JunkScope.User, [new JunkTarget("%USERPROFILE%")], TimeSpan.Zero);
        var context = new ScanContext(_sandbox.Root, @"Z:\Win10Clean.Tests\windows", @"Z:\Win10Clean.Tests\programdata");

        var report = cleaner.Clean([rule], context, null, CancellationToken.None);

        Assert.True(File.Exists(file));
        Assert.Equal(0, report.CleanedFiles);
        Assert.Equal(0, store.GetSummary().EntryCount);
    }

    [Fact]
    public void Clean_stops_on_cancellation_and_still_writes_the_manifest()
    {
        var clock = new MutableClock();
        var store = new QuarantineStore(_sandbox.Dir("quarantine"), clock);
        var cleaner = new QuarantineCleaner(store, clock);
        _sandbox.OldFile("Temp/a.txt", 10);
        _sandbox.OldFile("Temp/b.txt", 10);

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.Throws<OperationCanceledException>(() => cleaner.Clean([Rules.Temp()], Context, null, cts.Token));

        // 即使中途停止，已经创建的批次也留下了一份清单，之后会被正常清除。
        Assert.Equal(1, store.GetSummary().BatchCount);
    }

    private sealed class SynchronousProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
