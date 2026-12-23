using Microsoft.Data.Sqlite;
using SDemo.ModelHost.Contracts;

namespace SDemo.ModelHost.Storage;

/// <summary>ModelHost 的 SQLite 连接工厂：每次操作一条短连接（WAL + 外键 + busy_timeout）。</summary>
public sealed class ModelHostDatabase
{
    private readonly string _connectionString;

    public ModelHostDatabase(string? appDataDirectory = null)
    {
        AppDataDirectory = appDataDirectory ?? ModelHostPaths.DefaultAppDataDirectory;
        Directory.CreateDirectory(AppDataDirectory);
        DatabasePath = ModelHostPaths.DatabaseFile(AppDataDirectory);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            Pooling = true,
        }.ToString();
    }

    public string AppDataDirectory { get; }

    public string DatabasePath { get; }

    public SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();

        using var command = connection.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode = WAL;
            PRAGMA foreign_keys = ON;
            PRAGMA busy_timeout = 5000;
            """;
        command.ExecuteNonQuery();

        return connection;
    }

    public void EnsureSchema()
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();

        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = ModelHostSchema.Sql;
            command.ExecuteNonQuery();
        }

        // v1 -> v2：已有库补齐 local_mode / local_mmproj_path / audio_seconds。
        var currentVersion = 0;
        using (var readVersion = connection.CreateCommand())
        {
            readVersion.Transaction = transaction;
            readVersion.CommandText = "PRAGMA user_version;";
            currentVersion = Convert.ToInt32(readVersion.ExecuteScalar());
        }

        if (currentVersion < 2)
        {
            AddColumnIfMissing(connection, transaction, "alias", "local_mode", "TEXT NOT NULL DEFAULT 'chat'");
            AddColumnIfMissing(connection, transaction, "alias", "local_mmproj_path", "TEXT NULL");
            AddColumnIfMissing(connection, transaction, "audit", "audio_seconds", "REAL NULL");
        }

        if (currentVersion < 3)
        {
            AddColumnIfMissing(connection, transaction, "alias", "local_pooling", "TEXT NULL");
        }

        if (currentVersion < 5)
        {
            AddColumnIfMissing(connection, transaction, "alias", "local_tts_lang", "TEXT NULL");
            AddColumnIfMissing(connection, transaction, "alias", "local_tts_voice", "TEXT NULL");
        }

        using (var version = connection.CreateCommand())
        {
            version.Transaction = transaction;
            version.CommandText = $"PRAGMA user_version = {ModelHostSchema.Version};";
            version.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    private static void AddColumnIfMissing(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string table,
        string column,
        string definition)
    {
        using (var info = connection.CreateCommand())
        {
            info.Transaction = transaction;
            info.CommandText = $"PRAGMA table_info({table});";
            using var reader = info.ExecuteReader();
            while (reader.Read())
            {
                if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
            }
        }

        using var alter = connection.CreateCommand();
        alter.Transaction = transaction;
        alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {definition};";
        alter.ExecuteNonQuery();
    }
}

public static class ModelHostSchema
{
    public const int Version = 5;

    /// <summary>只存元数据，禁止出现 prompt / 正文 / 音频 / 密钥明文字段。</summary>
    public const string Sql = """
        CREATE TABLE IF NOT EXISTS app_token (
            app_id      TEXT PRIMARY KEY,
            token_hash  TEXT NOT NULL UNIQUE,
            created_at  TEXT NOT NULL,
            rotated_at  TEXT NOT NULL
        );

        CREATE TABLE IF NOT EXISTS provider (
            id                TEXT PRIMARY KEY,
            display_name      TEXT NOT NULL,
            base_url          TEXT NOT NULL,
            api_key_secret    TEXT NULL,
            kind              TEXT NOT NULL DEFAULT 'openai-compatible',
            enabled           INTEGER NOT NULL DEFAULT 1,
            timeout_seconds   INTEGER NOT NULL DEFAULT 60,
            created_at        INTEGER NOT NULL
        );

        CREATE TABLE IF NOT EXISTS alias (
            id                       TEXT PRIMARY KEY,
            capabilities_json        TEXT NOT NULL,
            backend                  TEXT NOT NULL CHECK (backend IN ('local', 'cloud')),
            enabled                  INTEGER NOT NULL DEFAULT 1,
            description              TEXT NULL,
            local_runtime            TEXT NULL,
            local_model_path         TEXT NULL,
            local_runtime_directory  TEXT NULL,
            local_device             TEXT NULL,
            local_openvino_device    TEXT NULL,
            local_context_size       INTEGER NULL,
            local_gpu_layers         INTEGER NULL,
            local_mode               TEXT NOT NULL DEFAULT 'chat',
            local_mmproj_path        TEXT NULL,
            local_pooling            TEXT NULL,
            local_tts_lang           TEXT NULL,
            local_tts_voice          TEXT NULL,
            provider_id              TEXT NULL,
            upstream_model           TEXT NULL,
            timeout_seconds          INTEGER NOT NULL DEFAULT 120,
            created_at               INTEGER NOT NULL
        );

        CREATE TABLE IF NOT EXISTS alias_acl (
            alias_id  TEXT NOT NULL REFERENCES alias(id) ON DELETE CASCADE,
            app_id    TEXT NOT NULL,
            PRIMARY KEY (alias_id, app_id)
        );
        CREATE INDEX IF NOT EXISTS ix_alias_acl_app ON alias_acl(app_id);

        CREATE TABLE IF NOT EXISTS audit (
            id                 INTEGER PRIMARY KEY AUTOINCREMENT,
            request_id         TEXT NOT NULL UNIQUE,
            app_id             TEXT NOT NULL,
            alias_id           TEXT NULL,
            backend            TEXT NULL,
            upstream_model     TEXT NULL,
            is_cloud           INTEGER NOT NULL,
            consent            INTEGER NOT NULL,
            status             TEXT NOT NULL,
            error_code         TEXT NULL,
            prompt_tokens      INTEGER NULL,
            completion_tokens  INTEGER NULL,
            total_tokens       INTEGER NULL,
            audio_seconds      REAL NULL,
            cost_cny           REAL NULL,
            bytes_in           INTEGER NOT NULL DEFAULT 0,
            bytes_out          INTEGER NOT NULL DEFAULT 0,
            duration_ms        INTEGER NOT NULL,
            created_at         TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_audit_app_time ON audit(app_id, created_at);
        CREATE INDEX IF NOT EXISTS ix_audit_time ON audit(created_at);

        CREATE TABLE IF NOT EXISTS job (
            id                 TEXT PRIMARY KEY,
            app_id             TEXT NOT NULL,
            kind               TEXT NOT NULL,
            alias_id           TEXT NOT NULL,
            status             TEXT NOT NULL,
            progress           REAL NULL,
            error_code         TEXT NULL,
            error_message      TEXT NULL,
            input_path         TEXT NULL,
            result_path        TEXT NULL,
            idempotency_key    TEXT NULL,
            is_cloud           INTEGER NOT NULL DEFAULT 0,
            consent            INTEGER NOT NULL DEFAULT 0,
            upstream_model     TEXT NULL,
            prompt_tokens      INTEGER NULL,
            completion_tokens  INTEGER NULL,
            total_tokens       INTEGER NULL,
            audio_seconds      REAL NULL,
            duration_ms        INTEGER NOT NULL DEFAULT 0,
            created_at         TEXT NOT NULL,
            updated_at         TEXT NOT NULL,
            expires_at         TEXT NULL
        );
        CREATE UNIQUE INDEX IF NOT EXISTS ux_job_idem ON job(app_id, idempotency_key) WHERE idempotency_key IS NOT NULL;
        CREATE INDEX IF NOT EXISTS ix_job_expires ON job(expires_at);
        """;
}
