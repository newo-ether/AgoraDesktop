using System.Diagnostics;
using Microsoft.Data.Sqlite;
using Xunit;
using static Agora.Runtime.Tests.SqliteStorageSchemaTests;

namespace Agora.Runtime.Tests.Sync;

public sealed class SyncRunScaleTests(ITestOutputHelper output)
{
    public static bool Enabled => Environment.GetEnvironmentVariable("AGORA_RUN_SCALE") == "1";
    private const int Count = 128;
    private static double Median(IEnumerable<double> samples) => samples.Order().ElementAt(1);

    [Fact(SkipUnless = nameof(Enabled), Skip = "Opt-in isolated history and receipt benchmark")]
    public async Task ComparePages()
    {
        foreach (var perRoot in new[] { 1, 100, 1000 })
        {
            using var lab = new PeerPageLab(Count, perRoot);
            int total = Count * perRoot;
            await lab.Page(settle: true);
            var grants = lab.Store.SharedSync(lab.Pair);
            Assert.Equal(Count, grants.Count);
            Assert.All(lab.Roots, r => Assert.Equal(320, lab.Store.SyncProofs.Read(lab.Pair, r)!.Length));
            using var db = Open(lab.PathName);
            using var query = db.CreateCommand();
            query.CommandText = "SELECT count(*) FROM runs WHERE active_slot IS NULL";
            Assert.Equal((long)total, query.ExecuteScalar());
            RunSql(db, grants.Keys.ToArray(), total);
            var access = lab.Store.SyncProofs;
            double Probe(bool legacy)
            {
                var clock = Stopwatch.StartNew();
                foreach (var key in lab.Roots)
                {
                    bool? value = legacy
                        ? lab.Store.SyncConversationId(lab.Pair, key) is { } id && lab.Store.ReadGeneratingConversations().Contains(id)
                        : access.GenerationActive(lab.Pair, key);
                    Assert.False(value);
                }
                return clock.Elapsed.TotalMilliseconds;
            }
            var old = new List<double>();
            var current = new List<double>();
            var oldPage = new List<double>();
            var currentPage = new List<double>();
            for (int i = 0; i <= 3; i++)
            {
                foreach (bool legacy in new[] { i % 2 == 0, i % 2 != 0 })
                {
                    double probe = Probe(legacy);
                    var sample = await lab.Page(legacy: legacy);
                    CheckPage(sample, Count);
                    if (i == 0) continue;
                    (legacy ? old : current).Add(probe);
                    (legacy ? oldPage : currentPage).Add(sample.Ms);
                }
            }
            output.WriteLine($"SCALE runs={total} storeMs={Median(old):F3}/{Median(current):F3} " +
                $"pageMs={Median(oldPage):F3}/{Median(currentPage):F3} checks={Count*2} projected=0 applied=0");
            if (perRoot == 1) await Latency(lab);
        }
    }

    private static void CheckPage(PeerPageLab.Sample sample, int count) =>
        Assert.Equal((count * 2, count * 2, 0, 0), (sample.Checks, sample.Acks, sample.Exports, sample.Applies));

    private async Task Latency(PeerPageLab lab)
    {
        foreach (int count in new[] { 1, 16, Count })
        foreach (int delay in new[] { 0, 10, 30 })
        {
            var samples = new List<PeerPageLab.Sample>();
            for (int i = 0; i < 3; i++)
            {
                var page = await lab.Page(count: count, delayMs: delay);
                CheckPage(page, count);
                samples.Add(page);
            }
            output.WriteLine($"RTT roots={count} delayMs={delay} acks={count*2} " +
                $"injectedMs={Median(samples.Select(s => s.WaitMs)):F2} pageMs={Median(samples.Select(s => s.Ms)):F2}");
        }
    }

    private void RunSql(SqliteConnection file, string[] ids, int total)
    {
        // Same DDL, rows and owner IDs as the paired fixture. Keep copying and preparation outside timing.
        using var db = new SqliteConnection("Data Source=:memory:;Pooling=False;Foreign Keys=True");
        db.Open();
        using (var setup = db.CreateCommand())
        {
            setup.CommandText = "ATTACH DATABASE $file AS fixture";
            setup.Parameters.AddWithValue("$file", file.DataSource);
            setup.ExecuteNonQuery();
            foreach (string table in new[] { "conversations", "runs" })
            {
                setup.CommandText = $"SELECT sql FROM fixture.sqlite_master WHERE name='{table}'";
                Sql(db, (string)setup.ExecuteScalar()!);
                Sql(db, $"INSERT INTO main.{table} SELECT * FROM fixture.{table}");
            }
            Sql(db, "DETACH DATABASE fixture");
        }
        foreach (bool legacy in new[] { true, false })
        {
            using var cmd = db.CreateCommand();
            const string scan = "SELECT DISTINCT conversation_id FROM runs WHERE active_slot=1";
            const string seek = "SELECT EXISTS(SELECT 1 FROM runs WHERE conversation_id=$c AND active_slot=1)";
            cmd.CommandText = "EXPLAIN QUERY PLAN " + (legacy ? scan : seek);
            if (!legacy) cmd.Parameters.AddWithValue("$c", ids[0]);
            using (var plan = cmd.ExecuteReader())
            {
                while (plan.Read())
                    if (plan.GetString(3).Contains("runs")) output.WriteLine($"PLAN {plan.GetString(3)}");
            }
            cmd.CommandText = legacy ? scan : seek;
            cmd.Prepare();
            double Measure()
            {
                var timer = Stopwatch.StartNew();
                foreach (string id in ids)
                {
                    if (!legacy) cmd.Parameters[0].Value = id;
                    if (legacy ? cmd.ExecuteScalar() != null : !Equals(0L, cmd.ExecuteScalar()))
                        throw new InvalidDataException("Expected an idle fixture");
                }
                return timer.Elapsed.TotalMilliseconds;
            }
            Measure();
            var samples = Enumerable.Range(0, 3).Select(_ => Measure()).ToArray();
            output.WriteLine($"SQL version={db.ServerVersion} runs={total} legacy={legacy} ms={Median(samples):F3}");
        }
    }
}
