using Microsoft.Data.Sqlite;
using SQLitePCL;
using System.Runtime.InteropServices;

string version = args.Single();
raw.SetProvider(new SQLite3Provider_sqlite3());
string db = Path.Combine(Path.GetTempPath(), $"sqlite-{Guid.NewGuid():N}.db");
try
{
    using (var c = Open())
    {
        Check(c, "SELECT sqlite_version()", version);
        foreach (string feature in new[] { "FTS5", "RTREE", "COLUMN_METADATA", "DBSTAT_VTAB",
                                          "MATH_FUNCTIONS", "STAT4", "SESSION", "PREUPDATE_HOOK" })
            Check(c, $"SELECT sqlite_compileoption_used('ENABLE_{feature}')", 1L);
        c.CreateFunction<long, long>("twice", x => x * 2);
        Check(c, "SELECT twice(21)", 42L);
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            CREATE VIRTUAL TABLE docs USING fts5(body);
            INSERT INTO docs VALUES ($text);
            CREATE VIRTUAL TABLE boxes USING rtree(id, lo, hi);
            INSERT INTO boxes VALUES(1, 2, 4);
            """;
        cmd.Parameters.AddWithValue("$text", "SQLite 静态链接");
        cmd.ExecuteNonQuery();
    }
    using (var c = Open())
    {
        Check(c, "SELECT body FROM docs WHERE docs MATCH 'sqlite'", "SQLite 静态链接");
        Check(c, "SELECT id FROM boxes WHERE lo <= 3 AND hi >= 3", 1L);
        Check(c, "PRAGMA integrity_check", "ok");
    }
    Console.WriteLine($"PASS {RuntimeInformation.RuntimeIdentifier} SQLite {version}, flags, UDF, FTS5, RTree, reopen, integrity");
}
finally { File.Delete(db); }

SqliteConnection Open()
{
    var c = new SqliteConnection($"Data Source={db};Pooling=False");
    c.Open();
    return c;
}

static void Check(SqliteConnection c, string sql, object expected)
{
    using var cmd = c.CreateCommand();
    cmd.CommandText = sql;
    var actual = cmd.ExecuteScalar();
    if (!Equals(expected, actual)) throw new Exception($"{sql} returned {actual}, expected {expected}");
}
