using Microsoft.Data.Sqlite;
using RustCompanion.Core.Data;
using Xunit;

namespace RustCompanion.Tests;

/// <summary>
/// Миграции должны переживать базы, у которых нужные столбцы/таблицы уже есть (база другой сборки, откатили user_version): повторное «ALTER TABLE … ADD COLUMN» раньше
/// падало с «duplicate column name: alarm_text». Здесь проверяются базы старых версий (настоящие и с лишними столбцами), чистая база и сохранность данных.
/// </summary>
public class MigrationIdempotencyTests
{
    private static string Scalar(SqliteConnection c, string sql) { using var cmd = c.CreateCommand(); cmd.CommandText = sql; return Convert.ToString(cmd.ExecuteScalar()) ?? ""; }
    private static void X(SqliteConnection c, string sql) { using var cmd = c.CreateCommand(); cmd.CommandText = sql; cmd.ExecuteNonQuery(); }
    private static bool Col(SqliteConnection c, string table, string col) => Scalar(c, $"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name='{col}'") == "1";

    private static void SeedUserData(SqliteConnection c)
    {
        X(c, "INSERT INTO rp_servers(name,ip,port,player_id,paired_at) VALUES('Old Rust','1.2.3.4',28082,'76561198000000000','2026-01-02T03:04:05.0000000+00:00')");
        X(c, "INSERT INTO rp_devices(server_id,entity_id,kind,name,alarm_notify) VALUES(1,'55',2,'Legacy Alarm',1)");
        X(c, "INSERT INTO servers(name,host,port,source_key) VALUES('Watch','5.5.5.5',28015,'5.5.5.5:28015')");
        X(c, "INSERT INTO watch_entries(server_id,player_key,name) VALUES(1,'Enemy','Enemy')");
    }

    private static void AssertUserDataIntact(SqliteConnection c)
    {
        Assert.Equal("Old Rust", Scalar(c, "SELECT name FROM rp_servers"));
        Assert.Equal("Legacy Alarm", Scalar(c, "SELECT name FROM rp_devices"));
        Assert.Equal("1", Scalar(c, "SELECT alarm_notify FROM rp_devices"));
        Assert.Equal("5.5.5.5:28015", Scalar(c, "SELECT source_key FROM servers"));
        Assert.Equal("Enemy", Scalar(c, "SELECT name FROM watch_entries"));
    }

    [Fact]
    public void FreshDatabase_ReachesCurrentSchemaVersion_AndAllMigrationColumnsExist()
    {
        var path = TempDb.NewPath(); new Database(path).Initialize();
        using var c = new SqliteConnection($"Data Source={path}"); c.Open();
        Assert.Equal(Database.SchemaVersion.ToString(), Scalar(c, "PRAGMA user_version"));
        Assert.True(Database.SchemaVersion >= 14);
        Assert.True(Col(c, "rp_devices", "alarm_text")); Assert.True(Col(c, "rp_devices", "alarm_channel"));
    }

    [Fact]
    public void GenuineV9Database_WithoutAlarmColumns_AddsThemAndKeepsData()
    {
        var path = TempDb.NewPath(); var db = new Database(path); db.Initialize();
        using (var c = db.Open())
        {
            X(c, "DROP TABLE rp_device_pairing_requests");
            X(c, "ALTER TABLE rp_servers DROP COLUMN rustplus_id");
            foreach (var col in new[] { "added_at", "last_sync_at", "last_is_on", "alarm_text", "alarm_channel" }) X(c, $"ALTER TABLE rp_devices DROP COLUMN {col}");   // настоящая v9: столбцов v10–v12 ещё нет
            SeedUserData(c);
            X(c, "PRAGMA user_version=9");
        }
        new Database(path).Initialize();
        using var v = new SqliteConnection($"Data Source={path}"); v.Open();
        Assert.Equal(Database.SchemaVersion.ToString(), Scalar(v, "PRAGMA user_version"));
        Assert.True(Col(v, "rp_devices", "alarm_text")); Assert.True(Col(v, "rp_devices", "alarm_channel"));
        Assert.Equal("", Scalar(v, "SELECT alarm_text FROM rp_devices"));          // значения по умолчанию у уже существующих записей
        Assert.Equal("2", Scalar(v, "SELECT alarm_channel FROM rp_devices"));
        AssertUserDataIntact(v);
    }

    [Theory]
    [InlineData(7)] [InlineData(8)] [InlineData(9)] [InlineData(10)] [InlineData(11)] [InlineData(12)]
    public void OldVersionNumber_OnDatabaseThatAlreadyHasTheColumns_MigratesWithoutDuplicateColumnErrors(int version)
    {
        var path = TempDb.NewPath(); var db = new Database(path); db.Initialize();
        using (var c = db.Open()) { SeedUserData(c); X(c, $"PRAGMA user_version={version}"); }      // схема уже полная, номер версии «отстаёт»
        var ex = Record.Exception(() => new Database(path).Initialize());
        Assert.Null(ex);
        using var v = new SqliteConnection($"Data Source={path}"); v.Open();
        Assert.Equal(Database.SchemaVersion.ToString(), Scalar(v, "PRAGMA user_version"));
        Assert.Equal("1", Scalar(v, "SELECT COUNT(*) FROM pragma_table_info('rp_devices') WHERE name='alarm_text'"));      // столбец не продублирован
        AssertUserDataIntact(v);
        Assert.Equal("0", Scalar(v, "SELECT COUNT(*) FROM pragma_table_info('servers') WHERE name='bm_id'"));
    }

    [Fact]
    public void InitializeTwice_IsHarmless_AndMigrationsNeverDropUserTables()
    {
        var path = TempDb.NewPath(); var db = new Database(path); db.Initialize();
        using (var c = db.Open()) SeedUserData(c);
        new Database(path).Initialize(); new Database(path).Initialize();
        using var v = new SqliteConnection($"Data Source={path}"); v.Open();
        AssertUserDataIntact(v);
        foreach (var t in new[] { "servers", "watch_entries", "rp_servers", "rp_devices", "rp_device_commands", "known_servers", "player_names", "presence_history" })
            Assert.Equal("1", Scalar(v, $"SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='{t}'"));
    }

    [Fact]
    public void IntermediateBuildDatabaseAtV13_MigratesToCurrent_WithoutDeletingAnyTableOrRow()
    {
        var path = TempDb.NewPath(); var db = new Database(path); db.Initialize();
        using (var c = db.Open())
        {
            SeedUserData(c);
            X(c, "CREATE TABLE rp_user_markers(id INTEGER PRIMARY KEY, server_id INTEGER, kind INTEGER, x REAL, y REAL, label TEXT, created_at TEXT)");
            X(c, "INSERT INTO rp_user_markers(server_id,kind,x,y,label,created_at) VALUES(1,0,10,20,'my bag','2026-01-01')");
            X(c, "PRAGMA user_version=13");                                            // база промежуточной сборки stage19
        }
        new Database(path).Initialize();
        using var v = new SqliteConnection($"Data Source={path}"); v.Open();
        Assert.Equal(Database.SchemaVersion.ToString(), Scalar(v, "PRAGMA user_version"));
        AssertUserDataIntact(v);
        Assert.Equal("my bag", Scalar(v, "SELECT label FROM rp_user_markers"));      // чужая таблица и её записи не удаляются
    }
}
