using System.Threading.Channels;
using Microsoft.Data.Sqlite;

namespace Agora.Storage;

public sealed record UsageEntry(long Bucket, string Model, long Requests, long Tokens, long Input, long Output,
    long Cached, long ReportedInput);

// Statistics have a different lifetime from the conversation graph. No prompts, keys, endpoints or chat IDs.
public sealed class UsageLedger(string directory) : IAsyncDisposable
{
    private readonly Channel<UsageEntry> queue = Channel.CreateUnbounded<UsageEntry>(
        new UnboundedChannelOptions { SingleReader = true });
    private readonly string path = Path.Combine(directory, "usage.sqlite");
    private readonly object gate = new();
    private Task? writer;
    public event Action? Changed;
    public Exception? WriteError { get; private set; }

    public void Record(UsageEntry item)
    {
        lock (gate)
        {
            if (!queue.Writer.TryWrite(item)) return;
            writer ??= Task.Run(WriteAsync);
        }
    }

    private SqliteConnection Open()
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        try
        {
            db.Open();
            using var schema = db.CreateCommand();
            schema.CommandText = """
                CREATE TABLE IF NOT EXISTS usage (
                    bucket INTEGER NOT NULL, model TEXT NOT NULL, requests INTEGER NOT NULL, tokens INTEGER NOT NULL,
                    input INTEGER NOT NULL, output INTEGER NOT NULL, cached INTEGER NOT NULL,
                    reported INTEGER NOT NULL, PRIMARY KEY(bucket,model)) WITHOUT ROWID
                """;
            schema.ExecuteNonQuery();
            return db;
        }
        catch { db.Dispose(); throw; }
    }

    private async Task WriteAsync()
    {
        await foreach (var item in queue.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                using var db = Open();
                using var cmd = db.CreateCommand();
                cmd.CommandText = """
                    INSERT INTO usage VALUES($bucket,$model,$requests,$tokens,$input,$output,$cached,$reported)
                    ON CONFLICT(bucket,model) DO UPDATE SET requests=requests+excluded.requests, tokens=tokens+excluded.tokens,
                    input=input+excluded.input, output=output+excluded.output, cached=cached+excluded.cached, reported=reported+excluded.reported
                    """;
                cmd.Parameters.AddWithValue("$bucket", item.Bucket);
                cmd.Parameters.AddWithValue("$model", item.Model);
                cmd.Parameters.AddWithValue("$requests", item.Requests);
                cmd.Parameters.AddWithValue("$tokens", item.Tokens);
                cmd.Parameters.AddWithValue("$input", item.Input);
                cmd.Parameters.AddWithValue("$output", item.Output);
                cmd.Parameters.AddWithValue("$cached", item.Cached);
                cmd.Parameters.AddWithValue("$reported", item.ReportedInput);
                cmd.ExecuteNonQuery();
                WriteError = null;
            }
            catch (Exception error) { WriteError = error; }
            try { Changed?.Invoke(); } catch (Exception) { /* A detached view cannot block a write. */ }
        }
    }

    public IReadOnlyList<UsageEntry> Read()
    {
        if (!File.Exists(path)) return [];
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT bucket,model,requests,tokens,input,output,cached,reported FROM usage ORDER BY bucket";
        using var reader = cmd.ExecuteReader();
        var rows = new List<UsageEntry>();
        while (reader.Read()) rows.Add(new(reader.GetInt64(0), reader.GetString(1), reader.GetInt64(2),
            reader.GetInt64(3), reader.GetInt64(4), reader.GetInt64(5), reader.GetInt64(6), reader.GetInt64(7)));
        return rows;
    }

    public ValueTask DisposeAsync()
    {
        lock (gate)
        {
            queue.Writer.TryComplete();
            return new ValueTask(writer ?? Task.CompletedTask);
        }
    }
}
