using Microsoft.Data.Sqlite;
using SDemo.ModelHost.Contracts;

namespace SDemo.ModelHost.Storage;

public sealed partial class ModelHostStore
{
    public void InsertJob(JobRecord job)
    {
        using var connection = _database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO job(id, app_id, kind, alias_id, status, progress, error_code, error_message,
                input_path, result_path, idempotency_key, is_cloud, consent, upstream_model,
                prompt_tokens, completion_tokens, total_tokens, audio_seconds, duration_ms,
                created_at, updated_at, expires_at)
            VALUES ($id,$app,$kind,$alias,$status,$progress,$ec,$em,$input,$result,$idem,$cloud,$consent,
                $upstream,$pt,$ct,$tt,$audio,$dur,$created,$updated,$expires);
            """;
        BindJob(command, job);
        command.ExecuteNonQuery();
    }

    public void UpdateJob(JobRecord job)
    {
        using var connection = _database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE job SET status=$status, progress=$progress, error_code=$ec, error_message=$em,
                input_path=$input, result_path=$result, idempotency_key=$idem, is_cloud=$cloud,
                consent=$consent, upstream_model=$upstream, prompt_tokens=$pt, completion_tokens=$ct,
                total_tokens=$tt, audio_seconds=$audio, duration_ms=$dur, updated_at=$updated, expires_at=$expires
            WHERE id=$id;
            """;
        BindJob(command, job);
        command.ExecuteNonQuery();
    }

    public JobRecord? GetJob(string id) => QueryJobs("WHERE id = $id", ("$id", id)).FirstOrDefault();

    public JobRecord? FindJobByIdempotency(string appId, string key) =>
        QueryJobs("WHERE app_id = $app AND idempotency_key = $key", ("$app", appId), ("$key", key)).FirstOrDefault();

    public IReadOnlyList<JobRecord> ListJobs(string? appId = null) =>
        appId is null ? QueryJobs(string.Empty) : QueryJobs("WHERE app_id = $app", ("$app", appId));

    public bool DeleteJob(string id)
    {
        using var connection = _database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM job WHERE id = $id;";
        command.Parameters.AddWithValue("$id", id);
        return command.ExecuteNonQuery() > 0;
    }

    public int FailInterruptedJobs(string now, string expiresAt)
    {
        using var connection = _database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE job SET status = 'failed', error_code = 'MODELHOST_BACKEND_UNAVAILABLE',
                error_message = 'ModelHost 重启导致任务中断。', updated_at = $now, expires_at = $expires
            WHERE status IN ('queued', 'running');
            """;
        command.Parameters.AddWithValue("$now", now);
        command.Parameters.AddWithValue("$expires", expiresAt);
        return command.ExecuteNonQuery();
    }

    public IReadOnlyList<JobRecord> ListExpiredJobs(string now) =>
        QueryJobs("WHERE expires_at IS NOT NULL AND expires_at <= $now", ("$now", now));

    private static void BindJob(SqliteCommand command, JobRecord job)
    {
        command.Parameters.AddWithValue("$id", job.Id);
        command.Parameters.AddWithValue("$app", job.AppId);
        command.Parameters.AddWithValue("$kind", job.Kind);
        command.Parameters.AddWithValue("$alias", job.AliasId);
        command.Parameters.AddWithValue("$status", job.Status);
        command.Parameters.AddWithValue("$progress", (object?)job.Progress ?? DBNull.Value);
        command.Parameters.AddWithValue("$ec", (object?)job.ErrorCode ?? DBNull.Value);
        command.Parameters.AddWithValue("$em", (object?)job.ErrorMessage ?? DBNull.Value);
        command.Parameters.AddWithValue("$input", (object?)job.InputPath ?? DBNull.Value);
        command.Parameters.AddWithValue("$result", (object?)job.ResultPath ?? DBNull.Value);
        command.Parameters.AddWithValue("$idem", (object?)job.IdempotencyKey ?? DBNull.Value);
        command.Parameters.AddWithValue("$cloud", job.IsCloud ? 1 : 0);
        command.Parameters.AddWithValue("$consent", job.Consent ? 1 : 0);
        command.Parameters.AddWithValue("$upstream", (object?)job.UpstreamModel ?? DBNull.Value);
        command.Parameters.AddWithValue("$pt", (object?)job.PromptTokens ?? DBNull.Value);
        command.Parameters.AddWithValue("$ct", (object?)job.CompletionTokens ?? DBNull.Value);
        command.Parameters.AddWithValue("$tt", (object?)job.TotalTokens ?? DBNull.Value);
        command.Parameters.AddWithValue("$audio", (object?)job.AudioSeconds ?? DBNull.Value);
        command.Parameters.AddWithValue("$dur", job.DurationMs);
        command.Parameters.AddWithValue("$created", job.CreatedAt);
        command.Parameters.AddWithValue("$updated", job.UpdatedAt);
        command.Parameters.AddWithValue("$expires", (object?)job.ExpiresAt ?? DBNull.Value);
    }

    private List<JobRecord> QueryJobs(string where, params (string Name, object Value)[] args)
    {
        using var connection = _database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT id, app_id, kind, alias_id, status, progress, error_code, error_message,
                   input_path, result_path, idempotency_key, is_cloud, consent, upstream_model,
                   prompt_tokens, completion_tokens, total_tokens, audio_seconds, duration_ms,
                   created_at, updated_at, expires_at
            FROM job {where} ORDER BY created_at DESC;
            """;
        foreach (var (name, value) in args)
        {
            command.Parameters.AddWithValue(name, value);
        }

        using var reader = command.ExecuteReader();
        var result = new List<JobRecord>();
        while (reader.Read())
        {
            result.Add(new JobRecord(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetDouble(5),
                reader.IsDBNull(6) ? null : reader.GetString(6),
                reader.IsDBNull(7) ? null : reader.GetString(7),
                reader.IsDBNull(8) ? null : reader.GetString(8),
                reader.IsDBNull(9) ? null : reader.GetString(9),
                reader.IsDBNull(10) ? null : reader.GetString(10),
                reader.GetInt64(11) != 0,
                reader.GetInt64(12) != 0,
                reader.IsDBNull(13) ? null : reader.GetString(13),
                reader.IsDBNull(14) ? null : reader.GetInt32(14),
                reader.IsDBNull(15) ? null : reader.GetInt32(15),
                reader.IsDBNull(16) ? null : reader.GetInt32(16),
                reader.IsDBNull(17) ? null : reader.GetDouble(17),
                reader.GetInt64(18),
                reader.GetString(19),
                reader.GetString(20),
                reader.IsDBNull(21) ? null : reader.GetString(21)));
        }

        return result;
    }
}
