using PCOptimizer.Core.History;
using PCOptimizer.Tests.Fakes;

namespace PCOptimizer.Tests;

public sealed class HistoryTests : IDisposable
{
    private readonly TempDir _tmp = new();
    public void Dispose() => _tmp.Dispose();

    [Fact]
    public void Entries_round_trip_and_append()
    {
        var store = new HistoryStore(_tmp.Path("sub", "history.json"));
        Assert.Empty(store.Load());

        store.Add(new HistoryEntry(DateTime.UtcNow, "Cache", 2048, 3, 1, null, "Cleaned temp"));
        store.Add(new HistoryEntry(DateTime.UtcNow, "Registry", 0, 2, 0, @"C:\b\1", "Fixed 2"));

        var loaded = new HistoryStore(_tmp.Path("sub", "history.json")).Load();
        Assert.Equal(2, loaded.Count);
        Assert.Equal(2048, loaded[0].BytesFreed);
        Assert.Equal(@"C:\b\1", loaded[1].BackupFolder);
    }

    [Fact]
    public void Corrupt_file_is_set_aside()
    {
        var file = _tmp.Path("history.json");
        File.WriteAllText(file, "{ not json");
        Assert.Empty(new HistoryStore(file).Load());
        Assert.Single(Directory.GetFiles(_tmp.Root, "history.json.corrupt-*"));
    }

    [Theory]
    [InlineData(0, "0 B")]
    [InlineData(1023, "1023 B")]
    [InlineData(1536, "1.5 KB")]
    [InlineData(1048576, "1 MB")]
    [InlineData(157286400, "150 MB")]
    [InlineData(5368709120, "5 GB")]
    public void Bytes_are_formatted(long bytes, string expected) => Assert.Equal(expected, ByteFormatter.Format(bytes));
}
