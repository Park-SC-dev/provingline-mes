using System.Threading.Channels;
using Microsoft.Data.Sqlite;

namespace Eap.Gateway;

public static class SpoolKind
{
    public const string TrackIn = ProvingLine.Contracts.TxnKinds.TrackIn;
    public const string Start = ProvingLine.Contracts.TxnKinds.Start;
    public const string TrackOut = ProvingLine.Contracts.TxnKinds.TrackOut;
}

/// <summary>
/// stored: Track-out kept on disk, TrackOutAck not written yet, so it is not forwarded yet.
/// pending: waiting for MES.
/// answered: Track-in has its answer and the equipment has not finished with it. The only state an answer is written from. It ends on Start, or on the request falling with no Start.
/// done: finished. A Track-in that comes back with its request up goes to pending again, because MES decides, not the old answer.
/// held: a Track-in came back, but its Start never reached MES (dead or quarantined), so MES would answer from a run that has in fact started. No answer, a person decides.
/// quarantine: MES refused a Start or Track-out; the equipment already acted, a person looks at it. dead: poison (400, 500, unreadable 200), never re-sent.
/// </summary>
public static class SpoolStatus
{
    public const string Stored = "stored";
    public const string Pending = "pending";
    public const string Answered = "answered";
    public const string Done = "done";
    public const string Held = "held";
    public const string Quarantine = "quarantine";
    public const string Dead = "dead";
}

/// <summary>RequestBody is sent as is on every attempt. RecordHash tells a re-read of the same PLC record from a new record that reuses a number.</summary>
public sealed record NewEntry(string Equipment, long Seq, string Kind, byte[] RecordHash, byte[] RequestBody, string Status);

public sealed record SpoolRow(long Id, string Equipment, long Seq, string Kind, byte[] RequestBody, string Status, int Attempts, int? HttpStatus, string? ResponseJson, string? LastError);

/// <summary>Reopened: back in the queue, MES decides. NotYet: rows are still ahead of it, ask again. Held: its Start was never delivered, it stays refused.</summary>
public enum ReopenResult { Reopened, NotYet, Held }

/// <summary>Dropped: answers nobody consumed. SeqResets: the equipment's numbering went backwards.</summary>
public sealed record EquipmentProgress(string Equipment, long LastSeq, long Gaps, long Dropped, long TornReads, long SeqResets);

public sealed record SpoolSnapshot(long SpoolDepth, long DeadLetters, long Quarantined, long Held, IReadOnlyList<EquipmentProgress> Progress)
{
    /// <summary>Rows per equipment: by kind (a Track-out row also carries a crane's put and an equipment report) and by status.</summary>
    public IReadOnlyList<EquipmentRows> Rows { get; init; } = [];
}

public sealed record EquipmentRows(string Equipment, long TrackIn, long Start, long TrackOut, long Waiting, long Answered, long Done, long Held, long Quarantine, long Dead);

/// <summary>
/// Durable outbox in SQLite (WAL, synchronous=FULL, fullfsync off). One writer thread takes whatever is queued and commits it as one transaction,
/// so parallel callers share an fsync. A write's task completes only after its commit, which is what makes "Ack after commit" true.
/// Reads go through their own short connections; WAL lets them run beside the writer.
/// </summary>
public sealed class Spool : IAsyncDisposable
{
    const int MaxBatch = 256;
    public const int SchemaVersion = 3;
    const string Columns = "id, equipment, seq, kind, request_body, status, attempts, http_status, response_json, last_error";

    // The queries that run on every pass. All of them use ix_spool_work (a test checks EXPLAIN QUERY PLAN).
    public const string NextPendingSql = $"SELECT {Columns} FROM spool WHERE equipment = $eq AND status = 'pending' ORDER BY id LIMIT 1";
    public const string HasStoredSql = "SELECT EXISTS (SELECT 1 FROM spool WHERE equipment = $eq AND status = 'stored')";
    public const string HasAnsweredSql = "SELECT EXISTS (SELECT 1 FROM spool WHERE equipment = $eq AND status = 'answered' AND kind = 'TrackIn' AND ($seq IS NULL OR seq <> $seq))";
    public const string FindAnsweredSql = $"SELECT {Columns} FROM spool WHERE equipment = $eq AND status = 'answered' AND kind = 'TrackIn' AND seq = $seq ORDER BY id LIMIT 1";
    public const string StartNotDeliveredSql = "SELECT EXISTS (SELECT 1 FROM spool WHERE equipment = $eq AND status IN ('dead','quarantine') AND kind = 'Start' AND id > $id)";

    readonly string _connectionString;
    readonly SqliteConnection _writer;
    readonly Channel<WriteOp> _queue = Channel.CreateUnbounded<WriteOp>(new UnboundedChannelOptions { SingleReader = true });
    readonly Thread _thread;
    long _commits;

    Spool(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = path, DefaultTimeout = 30 }.ToString();
        _writer = new SqliteConnection(_connectionString);
        _writer.Open();
        try { PrepareFile(path); }
        catch
        {
            _writer.Dispose();
            SqliteConnection.ClearPool(_writer);
            throw;
        }
        _thread = new Thread(WriterLoop) { IsBackground = true, Name = "spool-writer" };
        _thread.Start();
    }

    void PrepareFile(string path)
    {
        Exec(_writer, """
            PRAGMA journal_mode=WAL;
            PRAGMA synchronous=FULL;
            PRAGMA fullfsync=OFF;
            PRAGMA checkpoint_fullfsync=OFF;
            """);
        using (var existing = Command(_writer, null, "SELECT (SELECT count(*) FROM sqlite_master WHERE name = 'spool'), user_version FROM pragma_user_version"))
        using (var r = existing.ExecuteReader())
        {
            r.Read();
            if (r.GetInt64(0) > 0 && r.GetInt64(1) != SchemaVersion)
                throw new InvalidOperationException($"스풀 파일 {path} 은 {r.GetInt64(1)}판 형식이라 이 Gateway({SchemaVersion}판)가 열 수 없습니다. 남은 행을 확인한 뒤 './demo reset --yes'로 지우고 다시 시작하세요.");
        }
        Exec(_writer, $"""
            CREATE TABLE IF NOT EXISTS spool (
              id            INTEGER PRIMARY KEY AUTOINCREMENT,
              equipment     TEXT    NOT NULL,
              seq           INTEGER NOT NULL,
              kind          TEXT    NOT NULL CHECK (kind IN ('TrackIn','Start','TrackOut')),
              record_hash   BLOB    NOT NULL,
              request_body  BLOB    NOT NULL,
              status        TEXT    NOT NULL CHECK (status IN ('stored','pending','answered','done','held','quarantine','dead')),
              attempts      INTEGER NOT NULL DEFAULT 0,
              http_status   INTEGER,
              response_json TEXT,
              last_error    TEXT,
              UNIQUE (equipment, seq, record_hash)
            );
            CREATE INDEX IF NOT EXISTS ix_spool_work ON spool (equipment, status, id);
            CREATE TABLE IF NOT EXISTS equipment_progress (
              equipment  TEXT PRIMARY KEY,
              last_seq   INTEGER NOT NULL DEFAULT 0,
              gaps       INTEGER NOT NULL DEFAULT 0,
              dropped    INTEGER NOT NULL DEFAULT 0,
              torn_reads INTEGER NOT NULL DEFAULT 0,
              seq_resets INTEGER NOT NULL DEFAULT 0
            );
            PRAGMA user_version = {SchemaVersion};
            """);
    }

    public static Spool Open(string path) => new(path);

    /// <summary>
    /// The spool of a checkpoint (checkpoint.md section 3): lockstep has no Gateway, so this makes the file a Gateway would open after a restore, with the same schema,
    /// an empty outbox and each equipment's last seq, from which the gap check starts. Closing the only connection folds the write-ahead log in, so one file holds everything.
    /// </summary>
    public static async Task WriteForCheckpointAsync(string path, IReadOnlyDictionary<string, long> lastSeq)
    {
        await using var spool = Open(path);
        foreach (var (equipment, seq) in lastSeq.OrderBy(p => p.Key, StringComparer.Ordinal))
            await spool.Exec("INSERT INTO equipment_progress (equipment, last_seq) VALUES ($eq, $seq)", ("$eq", equipment), ("$seq", seq));
    }

    /// <summary>Transactions committed so far. A batch of many writes counts once.</summary>
    public long CommitCount => Interlocked.Read(ref _commits);

    /// <summary>Reads a pragma on the writer connection (synchronous and fullfsync are per connection).</summary>
    public Task<string?> PragmaAsync(string name) =>
        Enqueue((c, tx) => { using var cmd = Command(c, tx, $"PRAGMA {name}"); return Convert.ToString(cmd.ExecuteScalar()); });

    /// <summary>
    /// Stores a new row, or returns the existing row when this exact record was stored before. Complete means committed.
    /// The numbering check runs in the same transaction, so a gap is counted once however often the record is read.
    /// </summary>
    public Task<SpoolRow> AppendAsync(NewEntry e) => Enqueue((c, tx) => Append(c, tx, e));

    /// <summary>The Start event goes in and the Track-in it belongs to closes, in one commit: the Track-in closes on Start, not on Ack.</summary>
    public Task<SpoolRow> AppendStartAsync(NewEntry start, long trackInSeq) => Enqueue((c, tx) =>
    {
        var row = Append(c, tx, start);
        CloseAnswered(c, tx, start.Equipment, trackInSeq, note: null);
        return row;
    });

    static SpoolRow Append(SqliteConnection c, SqliteTransaction tx, NewEntry e)
    {
        using (var find = Command(c, tx, $"SELECT {Columns} FROM spool WHERE equipment = $eq AND seq = $seq AND record_hash = $hash"))
        {
            find.Parameters.AddWithValue("$eq", e.Equipment);
            find.Parameters.AddWithValue("$seq", e.Seq);
            find.Parameters.AddWithValue("$hash", e.RecordHash);
            using var r = find.ExecuteReader();
            if (r.Read()) return ReadRow(r);
        }
        using (var ensure = Command(c, tx, "INSERT INTO equipment_progress (equipment) VALUES ($eq) ON CONFLICT DO NOTHING"))
        {
            ensure.Parameters.AddWithValue("$eq", e.Equipment);
            ensure.ExecuteNonQuery();
        }
        // Equipment numbers from 1, so starting from 0 reports numbers nobody here ever saw.
        // Going backwards means the equipment restarted its numbering: follow it and count it, it is not a gap.
        using (var numbering = Command(c, tx, """
            UPDATE equipment_progress
            SET gaps = gaps + CASE WHEN $seq > last_seq + 1 THEN $seq - last_seq - 1 ELSE 0 END,
                seq_resets = seq_resets + CASE WHEN $seq < last_seq THEN 1 ELSE 0 END,
                last_seq = $seq
            WHERE equipment = $eq AND last_seq <> $seq
            """))
        {
            numbering.Parameters.AddWithValue("$eq", e.Equipment);
            numbering.Parameters.AddWithValue("$seq", e.Seq);
            numbering.ExecuteNonQuery();
        }
        using var insert = Command(c, tx, $"""
            INSERT INTO spool (equipment, seq, kind, record_hash, request_body, status) VALUES ($eq, $seq, $kind, $hash, $body, $status)
            RETURNING {Columns}
            """);
        insert.Parameters.AddWithValue("$eq", e.Equipment);
        insert.Parameters.AddWithValue("$seq", e.Seq);
        insert.Parameters.AddWithValue("$kind", e.Kind);
        insert.Parameters.AddWithValue("$hash", e.RecordHash);
        insert.Parameters.AddWithValue("$body", e.RequestBody);
        insert.Parameters.AddWithValue("$status", e.Status);
        using var ins = insert.ExecuteReader();
        ins.Read();
        return ReadRow(ins);
    }

    static int CloseAnswered(SqliteConnection c, SqliteTransaction tx, string equipment, long seq, string? note)
    {
        using var close = Command(c, tx, """
            UPDATE spool SET status = 'done', last_error = coalesce($note, last_error)
            WHERE equipment = $eq AND status = 'answered' AND kind = 'TrackIn' AND seq = $seq
            """);
        close.Parameters.AddWithValue("$eq", equipment);
        close.Parameters.AddWithValue("$seq", seq);
        close.Parameters.AddWithValue("$note", (object?)note ?? DBNull.Value);
        return close.ExecuteNonQuery();
    }

    static void CountDropped(SqliteConnection c, SqliteTransaction tx, string equipment, int n)
    {
        using var count = Command(c, tx, """
            INSERT INTO equipment_progress (equipment, dropped) VALUES ($eq, $n)
            ON CONFLICT (equipment) DO UPDATE SET dropped = dropped + $n
            """);
        count.Parameters.AddWithValue("$eq", equipment);
        count.Parameters.AddWithValue("$n", n);
        count.ExecuteNonQuery();
    }

    /// <summary>The Ack is on the wire: the forwarder may take this row.</summary>
    public Task ReleaseStoredAsync(long id) => Exec("UPDATE spool SET status = 'pending' WHERE id = $id AND status = 'stored'", ("$id", id));

    /// <summary>A stored row whose request bit is gone was acknowledged before a restart; its Ack is no longer in question. True if any row was released.</summary>
    public async Task<bool> ReleaseAllStoredAsync(string equipment, CancellationToken ct = default)
    {
        await using var c = await OpenReaderAsync(ct);
        using var any = Command(c, null, HasStoredSql);
        any.Parameters.AddWithValue("$eq", equipment);
        if (Convert.ToInt64(await any.ExecuteScalarAsync(ct)) == 0) return false; // the usual case, stays off the writer and off the disk
        await Exec("UPDATE spool SET status = 'pending' WHERE equipment = $eq AND status = 'stored'", ("$eq", equipment));
        return true;
    }

    public Task ResolveAsync(long id, string status, int? http, string? responseJson, string? error = null) =>
        Exec("UPDATE spool SET status = $status, http_status = $http, response_json = $json, last_error = $err WHERE id = $id",
            ("$id", id), ("$status", status), ("$http", http), ("$json", responseJson), ("$err", error));

    public Task NoteRetryAsync(long id, string error) =>
        Exec("UPDATE spool SET attempts = attempts + 1, last_error = $err WHERE id = $id", ("$id", id), ("$err", error));

    /// <summary>
    /// The request behind this answer is over and no Start came. unconsumed: it was an allow, so nobody used it; counted as dropped.
    /// A refusal has nothing to start, so it just closes.
    /// </summary>
    public Task FinishAnsweredAsync(string equipment, long seq, bool unconsumed) => Enqueue<object?>((c, tx) =>
    {
        var closed = CloseAnswered(c, tx, equipment, seq, unconsumed ? "request ended with no start: allow not consumed" : null);
        if (unconsumed && closed > 0) CountDropped(c, tx, equipment, closed);
        return null;
    });

    /// <summary>
    /// A closed Track-in whose request is up again goes back to the queue with the same bytes, so MES decides and the old answer is forgotten. Two things stop that,
    /// both because MES would answer from a run that has in fact started, and an allow would start it twice:
    /// a Start after this row that is dead or quarantined never reached MES and never will, so the row is held, visibly, until a person decides;
    /// and anything of this equipment still queued is ahead of it (the row is older than a waiting Start and would overtake it), so it waits. The forwarder wakes the worker.
    /// </summary>
    public Task<ReopenResult> ReopenAsync(long id, string equipment) => Enqueue((c, tx) =>
    {
        using (var undelivered = Command(c, tx, StartNotDeliveredSql))
        {
            undelivered.Parameters.AddWithValue("$eq", equipment);
            undelivered.Parameters.AddWithValue("$id", id);
            if (Convert.ToInt64(undelivered.ExecuteScalar()) == 1)
            {
                using var hold = Command(c, tx, "UPDATE spool SET status = 'held', last_error = 'requested again but its start never reached MES' WHERE id = $id AND status = 'done'");
                hold.Parameters.AddWithValue("$id", id);
                hold.ExecuteNonQuery();
                return ReopenResult.Held;
            }
        }
        using var reopen = Command(c, tx, """
            UPDATE spool SET status = 'pending', http_status = NULL, response_json = NULL, last_error = 'requested again by the equipment'
            WHERE id = $id AND status = 'done'
              AND NOT EXISTS (SELECT 1 FROM spool WHERE equipment = $eq AND status = 'stored')
              AND NOT EXISTS (SELECT 1 FROM spool WHERE equipment = $eq AND status = 'pending')
            """);
        reopen.Parameters.AddWithValue("$id", id);
        reopen.Parameters.AddWithValue("$eq", equipment);
        return reopen.ExecuteNonQuery() == 1 ? ReopenResult.Reopened : ReopenResult.NotYet;
    });

    public Task CountTornReadAsync(string equipment) => Exec("""
        INSERT INTO equipment_progress (equipment, torn_reads) VALUES ($eq, 1)
        ON CONFLICT (equipment) DO UPDATE SET torn_reads = torn_reads + 1
        """, ("$eq", equipment));

    /// <summary>
    /// Track-in answers nobody is waiting for any more: the equipment took its request away before the answer got there. Counted as dropped.
    /// currentSeq is the number still on the wire, or null when no Track-in request is up.
    /// </summary>
    public async Task DropWithdrawnAsync(string equipment, long? currentSeq, CancellationToken ct = default)
    {
        if (!await HasAnsweredAsync(equipment, currentSeq, ct)) return; // the usual case, stays off the writer and off the disk
        await Enqueue<object?>((c, tx) =>
        {
            using var close = Command(c, tx, """
                UPDATE spool SET status = 'done', last_error = 'withdrawn by equipment before the answer'
                WHERE equipment = $eq AND status = 'answered' AND kind = 'TrackIn' AND ($seq IS NULL OR seq <> $seq)
                """);
            close.Parameters.AddWithValue("$eq", equipment);
            close.Parameters.AddWithValue("$seq", (object?)currentSeq ?? DBNull.Value);
            CountDropped(c, tx, equipment, close.ExecuteNonQuery());
            return null;
        });
    }

    async Task<bool> HasAnsweredAsync(string equipment, long? currentSeq, CancellationToken ct)
    {
        await using var c = await OpenReaderAsync(ct);
        using var cmd = Command(c, null, HasAnsweredSql);
        cmd.Parameters.AddWithValue("$eq", equipment);
        cmd.Parameters.AddWithValue("$seq", (object?)currentSeq ?? DBNull.Value);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct)) == 1;
    }

    /// <summary>The Track-in answer for this number that the equipment has not finished with, if there is one.</summary>
    public async Task<SpoolRow?> FindAnsweredAsync(string equipment, long seq, CancellationToken ct = default)
    {
        await using var c = await OpenReaderAsync(ct);
        using var cmd = Command(c, null, FindAnsweredSql);
        cmd.Parameters.AddWithValue("$eq", equipment);
        cmd.Parameters.AddWithValue("$seq", seq);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? ReadRow(r) : null;
    }

    public async Task<SpoolRow?> FindAsync(string equipment, long seq, byte[] recordHash, CancellationToken ct = default)
    {
        await using var c = await OpenReaderAsync(ct);
        using var cmd = Command(c, null, $"SELECT {Columns} FROM spool WHERE equipment = $eq AND seq = $seq AND record_hash = $hash");
        cmd.Parameters.AddWithValue("$eq", equipment);
        cmd.Parameters.AddWithValue("$seq", seq);
        cmd.Parameters.AddWithValue("$hash", recordHash);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? ReadRow(r) : null;
    }

    /// <summary>Oldest row of one equipment that MES has not answered. Arrival order is the equipment's own order.</summary>
    public async Task<SpoolRow?> NextPendingAsync(string equipment, CancellationToken ct = default)
    {
        await using var c = await OpenReaderAsync(ct);
        using var cmd = Command(c, null, NextPendingSql);
        cmd.Parameters.AddWithValue("$eq", equipment);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? ReadRow(r) : null;
    }

    public async Task<SpoolSnapshot> SnapshotAsync(CancellationToken ct = default)
    {
        await using var c = await OpenReaderAsync(ct);
        using var cmd = Command(c, null, """
            SELECT coalesce(sum(status IN ('stored','pending')), 0), coalesce(sum(status = 'dead'), 0), coalesce(sum(status = 'quarantine'), 0), coalesce(sum(status = 'held'), 0) FROM spool
            """);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        await r.ReadAsync(ct);
        var (depth, dead, quarantined, held) = (r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3));
        var progress = new List<EquipmentProgress>();
        using var p = Command(c, null, "SELECT equipment, last_seq, gaps, dropped, torn_reads, seq_resets FROM equipment_progress ORDER BY equipment");
        await using var pr = await p.ExecuteReaderAsync(ct);
        while (await pr.ReadAsync(ct)) progress.Add(new(pr.GetString(0), pr.GetInt64(1), pr.GetInt64(2), pr.GetInt64(3), pr.GetInt64(4), pr.GetInt64(5)));
        var rows = new List<EquipmentRows>();
        using var q = Command(c, null, """
            SELECT equipment, sum(kind = 'TrackIn'), sum(kind = 'Start'), sum(kind = 'TrackOut'), sum(status IN ('stored','pending')), sum(status = 'answered'),
                   sum(status = 'done'), sum(status = 'held'), sum(status = 'quarantine'), sum(status = 'dead')
            FROM spool GROUP BY equipment ORDER BY equipment
            """);
        await using var qr = await q.ExecuteReaderAsync(ct);
        while (await qr.ReadAsync(ct)) rows.Add(new(qr.GetString(0), qr.GetInt64(1), qr.GetInt64(2), qr.GetInt64(3), qr.GetInt64(4), qr.GetInt64(5), qr.GetInt64(6), qr.GetInt64(7), qr.GetInt64(8), qr.GetInt64(9)));
        return new SpoolSnapshot(depth, dead, quarantined, held, progress) { Rows = rows };
    }

    async Task<SqliteConnection> OpenReaderAsync(CancellationToken ct)
    {
        var c = new SqliteConnection(_connectionString);
        await c.OpenAsync(ct);
        return c;
    }

    static SpoolRow ReadRow(SqliteDataReader r) => new(
        r.GetInt64(0), r.GetString(1), r.GetInt64(2), r.GetString(3), (byte[])r[4], r.GetString(5), r.GetInt32(6),
        r.IsDBNull(7) ? null : r.GetInt32(7), r.IsDBNull(8) ? null : r.GetString(8), r.IsDBNull(9) ? null : r.GetString(9));

    static SqliteCommand Command(SqliteConnection c, SqliteTransaction? tx, string sql)
    {
        var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        return cmd;
    }

    static void Exec(SqliteConnection c, string sql)
    {
        using var cmd = Command(c, null, sql);
        cmd.ExecuteNonQuery();
    }

    Task Exec(string sql, params (string Name, object? Value)[] args) => Enqueue<object?>((c, tx) =>
    {
        using var cmd = Command(c, tx, sql);
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        cmd.ExecuteNonQuery();
        return null;
    });

    Task<T> Enqueue<T>(Func<SqliteConnection, SqliteTransaction, T> work)
    {
        var op = new WriteOp<T>(work);
        if (!_queue.Writer.TryWrite(op)) throw new ObjectDisposedException(nameof(Spool));
        return op.Task;
    }

    void WriterLoop()
    {
        var batch = new List<WriteOp>(MaxBatch);
        while (_queue.Reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult())
        {
            while (batch.Count < MaxBatch && _queue.Reader.TryRead(out var op)) batch.Add(op);
            Commit(batch);
            batch.Clear();
        }
    }

    /// <summary>One transaction for the whole batch. Each write has a savepoint, so one that fails is undone alone and the others still commit.</summary>
    void Commit(List<WriteOp> batch)
    {
        try
        {
            using var tx = _writer.BeginTransaction(deferred: false);
            foreach (var op in batch)
            {
                tx.Save("op");
                try { op.Run(_writer, tx); }
                catch (SqliteException e) { tx.Rollback("op"); op.Failure = e; }
                tx.Release("op");
            }
            tx.Commit();
            Interlocked.Increment(ref _commits);
        }
        catch (Exception e)
        {
            foreach (var op in batch) op.Fail(e); // nothing of this batch is on disk
            return;
        }
        foreach (var op in batch) op.Finish();
    }

    public async ValueTask DisposeAsync()
    {
        if (!_queue.Writer.TryComplete()) return; // already disposed
        await Task.Run(_thread.Join);
        await _writer.DisposeAsync();
        SqliteConnection.ClearPool(new SqliteConnection(_connectionString));
    }

    abstract class WriteOp
    {
        public Exception? Failure;
        public abstract void Run(SqliteConnection c, SqliteTransaction tx);
        public abstract void Finish();
        public abstract void Fail(Exception e);
    }

    sealed class WriteOp<T>(Func<SqliteConnection, SqliteTransaction, T> work) : WriteOp
    {
        readonly TaskCompletionSource<T> _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        T _result = default!;
        public Task<T> Task => _done.Task;
        public override void Run(SqliteConnection c, SqliteTransaction tx) => _result = work(c, tx);
        public override void Finish()
        {
            if (Failure is null) _done.TrySetResult(_result);
            else _done.TrySetException(Failure);
        }
        public override void Fail(Exception e) => _done.TrySetException(e);
    }
}
