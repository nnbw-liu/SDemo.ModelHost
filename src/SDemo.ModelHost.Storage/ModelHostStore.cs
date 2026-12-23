using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SDemo.ModelHost.Contracts;

namespace SDemo.ModelHost.Storage;

/// <summary>配置 / 别名 / ACL / token / 审计的 SQL 仓储。业务规则在 Core / Host。</summary>
public sealed partial class ModelHostStore
{
    private readonly ModelHostDatabase _database;

    public ModelHostStore(ModelHostDatabase database)
    {
        _database = database;
    }

    public ModelHostDatabase Database => _database;

    // ---------- token ----------

    public string IssueToken(string appId)
    {
        ValidateAppId(appId);
        var token = ModelHostIds.NewToken();
        var hash = HashToken(token);
        var now = NowIso();

        using var connection = _database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO app_token(app_id, token_hash, created_at, rotated_at)
            VALUES ($app, $hash, $now, $now)
            ON CONFLICT(app_id) DO UPDATE SET token_hash = excluded.token_hash, rotated_at = excluded.rotated_at;
            """;
        command.Parameters.AddWithValue("$app", appId);
        command.Parameters.AddWithValue("$hash", hash);
        command.Parameters.AddWithValue("$now", now);
        command.ExecuteNonQuery();
        return token;
    }

    public string? Authenticate(string? token)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length is < 32 or > 256)
        {
            return null;
        }

        var hash = HashToken(token.Trim());
        using var connection = _database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT app_id FROM app_token WHERE token_hash = $hash;";
        command.Parameters.AddWithValue("$hash", hash);
        return command.ExecuteScalar() as string;
    }

    public bool HasToken(string appId)
    {
        using var connection = _database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM app_token WHERE app_id = $app LIMIT 1;";
        command.Parameters.AddWithValue("$app", appId);
        return command.ExecuteScalar() is not null;
    }

    public IReadOnlyList<string> ListTokenApps()
    {
        using var connection = _database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT app_id FROM app_token ORDER BY app_id;";
        using var reader = command.ExecuteReader();
        var result = new List<string>();
        while (reader.Read())
        {
            result.Add(reader.GetString(0));
        }

        return result;
    }

    // ---------- provider ----------

    public void UpsertProvider(ProviderInput input)
    {
        if (string.IsNullOrWhiteSpace(input.Id) || string.IsNullOrWhiteSpace(input.BaseUrl))
        {
            throw ModelHostException.BadRequest("provider 需要 id 与 baseUrl。");
        }

        var kind = string.IsNullOrWhiteSpace(input.Kind)
            ? ModelHostProviderKinds.OpenAiCompatible
            : input.Kind.Trim().ToLowerInvariant();
        if (!ModelHostProviderKinds.All.Contains(kind, StringComparer.Ordinal))
        {
            throw ModelHostException.BadRequest($"未知 provider kind：{input.Kind}");
        }

        using var connection = _database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO provider(id, display_name, base_url, api_key_secret, kind, enabled, timeout_seconds, created_at)
            VALUES ($id, $name, $url, $secret, $kind, $enabled, $timeout, $created)
            ON CONFLICT(id) DO UPDATE SET
                display_name = excluded.display_name,
                base_url = excluded.base_url,
                api_key_secret = excluded.api_key_secret,
                kind = excluded.kind,
                enabled = excluded.enabled,
                timeout_seconds = excluded.timeout_seconds;
            """;
        command.Parameters.AddWithValue("$id", input.Id);
        command.Parameters.AddWithValue("$name", string.IsNullOrWhiteSpace(input.DisplayName) ? input.Id : input.DisplayName);
        command.Parameters.AddWithValue("$url", input.BaseUrl.TrimEnd('/'));
        command.Parameters.AddWithValue("$secret", (object?)input.ApiKeySecretName ?? DBNull.Value);
        command.Parameters.AddWithValue("$kind", kind);
        command.Parameters.AddWithValue("$enabled", input.Enabled ? 1 : 0);
        command.Parameters.AddWithValue("$timeout", Math.Clamp(input.TimeoutSeconds, 1, 3600));
        command.Parameters.AddWithValue("$created", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        command.ExecuteNonQuery();
    }

    public ProviderRecord? GetProvider(string id) =>
        QueryProvider("WHERE id = $id", ("$id", id)).FirstOrDefault();

    public IReadOnlyList<ProviderRecord> ListProviders() => QueryProvider(string.Empty);

    private List<ProviderRecord> QueryProvider(string where, params (string Name, object Value)[] args)
    {
        using var connection = _database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT id, display_name, base_url, api_key_secret, kind, enabled, timeout_seconds, created_at
            FROM provider {where} ORDER BY id;
            """;
        foreach (var (name, value) in args)
        {
            command.Parameters.AddWithValue(name, value);
        }

        using var reader = command.ExecuteReader();
        var result = new List<ProviderRecord>();
        while (reader.Read())
        {
            result.Add(new ProviderRecord(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.GetString(4),
                reader.GetInt64(5) != 0,
                reader.GetInt32(6),
                reader.GetInt64(7)));
        }

        return result;
    }

    // ---------- alias ----------

    public void UpsertLocalAlias(LocalAliasInput input)
    {
        ValidateAlias(input.Id, input.Capabilities, input.AllowedApps);
        if (string.IsNullOrWhiteSpace(input.ModelPath))
        {
            throw ModelHostException.BadRequest("本地别名需要模型路径。");
        }

        var mode = ResolveLocalMode(input);
        if (mode == ModelHostConstants.LocalModeAsr && string.IsNullOrWhiteSpace(input.MmprojPath))
        {
            throw ModelHostException.BadRequest("ASR 本地别名需要 --mmproj 指向音频投影 GGUF。");
        }

        using var connection = _database.Open();
        using var transaction = connection.BeginTransaction();
        UpsertAliasRow(connection, transaction, new AliasRecord(
            input.Id,
            input.Capabilities,
            ModelHostConstants.BackendLocal,
            true,
            input.Description,
            "llama.cpp",
            Path.GetFullPath(input.ModelPath),
            Path.GetFullPath(input.RuntimeDirectory),
            string.IsNullOrWhiteSpace(input.Device) ? null : input.Device.Trim(),
            string.IsNullOrWhiteSpace(input.OpenVinoDevice) ? null : input.OpenVinoDevice.Trim().ToUpperInvariant(),
            Math.Clamp(input.ContextSize, 0, 1_048_576),
            Math.Clamp(input.GpuLayers, 0, 999),
            mode,
            string.IsNullOrWhiteSpace(input.MmprojPath) ? null : Path.GetFullPath(input.MmprojPath),
            string.IsNullOrWhiteSpace(input.Pooling) ? null : input.Pooling.Trim().ToLowerInvariant(),
            string.IsNullOrWhiteSpace(input.TtsLang) ? null : input.TtsLang.Trim(),
            string.IsNullOrWhiteSpace(input.TtsVoice) ? null : input.TtsVoice.Trim(),
            null,
            null,
            Math.Clamp(input.TimeoutSeconds, 1, 3600),
            DateTimeOffset.UtcNow.ToUnixTimeSeconds()), input.AllowedApps);
        transaction.Commit();
    }

    private static string ResolveLocalMode(LocalAliasInput input)
    {
        var mode = input.Mode;
        if (string.IsNullOrWhiteSpace(mode))
        {
            if (input.Capabilities.Contains(ModelHostConstants.CapabilityRerank, StringComparer.Ordinal))
            {
                mode = ModelHostConstants.LocalModeRerank;
            }
            else if (input.Capabilities.Contains(ModelHostConstants.CapabilityAsr, StringComparer.Ordinal))
            {
                mode = ModelHostConstants.LocalModeAsr;
            }
            else if (input.Capabilities.Contains(ModelHostConstants.CapabilitySpeech, StringComparer.Ordinal))
            {
                mode = ModelHostConstants.LocalModeTts;
            }
            else if (input.Capabilities.Contains(ModelHostConstants.CapabilityEmbedding, StringComparer.Ordinal)
                     && !input.Capabilities.Contains(ModelHostConstants.CapabilityChat, StringComparer.Ordinal))
            {
                mode = ModelHostConstants.LocalModeEmbedding;
            }
            else
            {
                mode = ModelHostConstants.LocalModeChat;
            }
        }

        mode = mode.Trim().ToLowerInvariant();
        if (!ModelHostConstants.LocalModes.Contains(mode, StringComparer.Ordinal))
        {
            throw ModelHostException.BadRequest($"未知本地运行模式：{input.Mode}");
        }

        return mode;
    }

    public void UpsertCloudAlias(CloudAliasInput input)
    {
        ValidateAlias(input.Id, input.Capabilities, input.AllowedApps);
        if (string.IsNullOrWhiteSpace(input.ProviderId) || string.IsNullOrWhiteSpace(input.UpstreamModel))
        {
            throw ModelHostException.BadRequest("云端别名需要 providerId 与 upstreamModel。");
        }

        using var connection = _database.Open();
        using var transaction = connection.BeginTransaction();
        UpsertAliasRow(connection, transaction, new AliasRecord(
            input.Id,
            input.Capabilities,
            ModelHostConstants.BackendCloud,
            true,
            input.Description,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            input.ProviderId,
            input.UpstreamModel,
            Math.Clamp(input.TimeoutSeconds, 1, 3600),
            DateTimeOffset.UtcNow.ToUnixTimeSeconds()), input.AllowedApps);
        transaction.Commit();
    }

    private static void UpsertAliasRow(
        SqliteConnection connection,
        SqliteTransaction transaction,
        AliasRecord alias,
        string[] allowedApps)
    {
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO alias(
                    id, capabilities_json, backend, enabled, description, local_runtime, local_model_path,
                    local_runtime_directory, local_device, local_openvino_device, local_context_size,
                    local_gpu_layers, local_mode, local_mmproj_path, local_pooling, local_tts_lang, local_tts_voice,
                    provider_id, upstream_model, timeout_seconds, created_at)
                VALUES ($id, $caps, $backend, $enabled, $desc, $runtime, $model, $runtimeDir, $device, $ovDevice,
                    $ctx, $ngl, $mode, $mmproj, $pooling, $ttsLang, $ttsVoice, $provider, $upstream, $timeout, $created)
                ON CONFLICT(id) DO UPDATE SET
                    capabilities_json = excluded.capabilities_json,
                    backend = excluded.backend,
                    enabled = excluded.enabled,
                    description = excluded.description,
                    local_runtime = excluded.local_runtime,
                    local_model_path = excluded.local_model_path,
                    local_runtime_directory = excluded.local_runtime_directory,
                    local_device = excluded.local_device,
                    local_openvino_device = excluded.local_openvino_device,
                    local_context_size = excluded.local_context_size,
                    local_gpu_layers = excluded.local_gpu_layers,
                    local_mode = excluded.local_mode,
                    local_mmproj_path = excluded.local_mmproj_path,
                    local_pooling = excluded.local_pooling,
                    local_tts_lang = excluded.local_tts_lang,
                    local_tts_voice = excluded.local_tts_voice,
                    provider_id = excluded.provider_id,
                    upstream_model = excluded.upstream_model,
                    timeout_seconds = excluded.timeout_seconds;
                """;
            command.Parameters.AddWithValue("$id", alias.Id);
            command.Parameters.AddWithValue("$caps", JsonSerializer.Serialize(alias.Capabilities, ModelHostJson.Wire));
            command.Parameters.AddWithValue("$backend", alias.Backend);
            command.Parameters.AddWithValue("$enabled", alias.Enabled ? 1 : 0);
            command.Parameters.AddWithValue("$desc", (object?)alias.Description ?? DBNull.Value);
            command.Parameters.AddWithValue("$runtime", (object?)alias.LocalRuntime ?? DBNull.Value);
            command.Parameters.AddWithValue("$model", (object?)alias.LocalModelPath ?? DBNull.Value);
            command.Parameters.AddWithValue("$runtimeDir", (object?)alias.LocalRuntimeDirectory ?? DBNull.Value);
            command.Parameters.AddWithValue("$device", (object?)alias.LocalDevice ?? DBNull.Value);
            command.Parameters.AddWithValue("$ovDevice", (object?)alias.LocalOpenVinoDevice ?? DBNull.Value);
            command.Parameters.AddWithValue("$ctx", (object?)alias.LocalContextSize ?? DBNull.Value);
            command.Parameters.AddWithValue("$ngl", (object?)alias.LocalGpuLayers ?? DBNull.Value);
            command.Parameters.AddWithValue("$mode", alias.LocalMode ?? ModelHostConstants.LocalModeChat);
            command.Parameters.AddWithValue("$mmproj", (object?)alias.LocalMmprojPath ?? DBNull.Value);
            command.Parameters.AddWithValue("$pooling", (object?)alias.LocalPooling ?? DBNull.Value);
            command.Parameters.AddWithValue("$ttsLang", (object?)alias.LocalTtsLang ?? DBNull.Value);
            command.Parameters.AddWithValue("$ttsVoice", (object?)alias.LocalTtsVoice ?? DBNull.Value);
            command.Parameters.AddWithValue("$provider", (object?)alias.ProviderId ?? DBNull.Value);
            command.Parameters.AddWithValue("$upstream", (object?)alias.UpstreamModel ?? DBNull.Value);
            command.Parameters.AddWithValue("$timeout", alias.TimeoutSeconds);
            command.Parameters.AddWithValue("$created", alias.CreatedAt);
            command.ExecuteNonQuery();
        }

        using (var clear = connection.CreateCommand())
        {
            clear.Transaction = transaction;
            clear.CommandText = "DELETE FROM alias_acl WHERE alias_id = $id;";
            clear.Parameters.AddWithValue("$id", alias.Id);
            clear.ExecuteNonQuery();
        }

        foreach (var appId in allowedApps.Distinct(StringComparer.Ordinal))
        {
            using var acl = connection.CreateCommand();
            acl.Transaction = transaction;
            acl.CommandText = "INSERT INTO alias_acl(alias_id, app_id) VALUES ($id, $app);";
            acl.Parameters.AddWithValue("$id", alias.Id);
            acl.Parameters.AddWithValue("$app", appId);
            acl.ExecuteNonQuery();
        }
    }

    public bool DeleteAlias(string aliasId)
    {
        using var connection = _database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM alias WHERE id = $id;";
        command.Parameters.AddWithValue("$id", aliasId);
        return command.ExecuteNonQuery() > 0;
    }

    public AliasRecord? GetAlias(string aliasId) =>
        QueryAliases("WHERE id = $id", ("$id", aliasId)).FirstOrDefault();

    public IReadOnlyList<AliasRecord> ListAliases() => QueryAliases(string.Empty);

    public IReadOnlyList<AliasRecord> ListAliasesForApp(string appId) =>
        QueryAliases(
            "WHERE a.enabled = 1 AND EXISTS (SELECT 1 FROM alias_acl l WHERE l.alias_id = a.id AND l.app_id = $app)",
            ("$app", appId));

    public IReadOnlyList<string> ListAliasAcl(string aliasId)
    {
        using var connection = _database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT app_id FROM alias_acl WHERE alias_id = $id ORDER BY app_id;";
        command.Parameters.AddWithValue("$id", aliasId);
        using var reader = command.ExecuteReader();
        var result = new List<string>();
        while (reader.Read())
        {
            result.Add(reader.GetString(0));
        }

        return result;
    }

    public bool IsAliasAllowed(string aliasId, string appId)
    {
        using var connection = _database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM alias_acl WHERE alias_id = $id AND app_id = $app LIMIT 1;";
        command.Parameters.AddWithValue("$id", aliasId);
        command.Parameters.AddWithValue("$app", appId);
        return command.ExecuteScalar() is not null;
    }

    private List<AliasRecord> QueryAliases(string where, params (string Name, object Value)[] args)
    {
        using var connection = _database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT a.id, a.capabilities_json, a.backend, a.enabled, a.description, a.local_runtime,
                   a.local_model_path, a.local_runtime_directory, a.local_device, a.local_openvino_device,
                   a.local_context_size, a.local_gpu_layers, a.local_mode, a.local_mmproj_path, a.local_pooling,
                   a.local_tts_lang, a.local_tts_voice, a.provider_id, a.upstream_model, a.timeout_seconds, a.created_at
            FROM alias a {where} ORDER BY a.id;
            """;
        foreach (var (name, value) in args)
        {
            command.Parameters.AddWithValue(name, value);
        }

        using var reader = command.ExecuteReader();
        var result = new List<AliasRecord>();
        while (reader.Read())
        {
            var capabilities = JsonSerializer.Deserialize<string[]>(reader.GetString(1), ModelHostJson.Wire) ?? [];
            result.Add(new AliasRecord(
                reader.GetString(0),
                capabilities,
                reader.GetString(2),
                reader.GetInt64(3) != 0,
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetString(6),
                reader.IsDBNull(7) ? null : reader.GetString(7),
                reader.IsDBNull(8) ? null : reader.GetString(8),
                reader.IsDBNull(9) ? null : reader.GetString(9),
                reader.IsDBNull(10) ? null : reader.GetInt32(10),
                reader.IsDBNull(11) ? null : reader.GetInt32(11),
                reader.IsDBNull(12) ? ModelHostConstants.LocalModeChat : reader.GetString(12),
                reader.IsDBNull(13) ? null : reader.GetString(13),
                reader.IsDBNull(14) ? null : reader.GetString(14),
                reader.IsDBNull(15) ? null : reader.GetString(15),
                reader.IsDBNull(16) ? null : reader.GetString(16),
                reader.IsDBNull(17) ? null : reader.GetString(17),
                reader.IsDBNull(18) ? null : reader.GetString(18),
                reader.GetInt32(19),
                reader.GetInt64(20)));
        }

        return result;
    }

    // ---------- audit ----------

    public void AddAudit(AuditRecord record)
    {
        using var connection = _database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO audit(
                request_id, app_id, alias_id, backend, upstream_model, is_cloud, consent, status, error_code,
                prompt_tokens, completion_tokens, total_tokens, audio_seconds, cost_cny, bytes_in, bytes_out, duration_ms, created_at)
            VALUES ($req, $app, $alias, $backend, $upstream, $cloud, $consent, $status, $error,
                $pt, $ct, $tt, $audio, $cost, $bin, $bout, $dur, $created)
            ON CONFLICT(request_id) DO NOTHING;
            """;
        command.Parameters.AddWithValue("$req", record.RequestId);
        command.Parameters.AddWithValue("$app", record.AppId);
        command.Parameters.AddWithValue("$alias", (object?)record.AliasId ?? DBNull.Value);
        command.Parameters.AddWithValue("$backend", (object?)record.Backend ?? DBNull.Value);
        command.Parameters.AddWithValue("$upstream", (object?)record.UpstreamModel ?? DBNull.Value);
        command.Parameters.AddWithValue("$cloud", record.IsCloud ? 1 : 0);
        command.Parameters.AddWithValue("$consent", record.Consent ? 1 : 0);
        command.Parameters.AddWithValue("$status", record.Status);
        command.Parameters.AddWithValue("$error", (object?)record.ErrorCode ?? DBNull.Value);
        command.Parameters.AddWithValue("$pt", (object?)record.PromptTokens ?? DBNull.Value);
        command.Parameters.AddWithValue("$ct", (object?)record.CompletionTokens ?? DBNull.Value);
        command.Parameters.AddWithValue("$tt", (object?)record.TotalTokens ?? DBNull.Value);
        command.Parameters.AddWithValue("$audio", (object?)record.AudioSeconds ?? DBNull.Value);
        command.Parameters.AddWithValue("$cost", (object?)record.CostCny ?? DBNull.Value);
        command.Parameters.AddWithValue("$bin", record.BytesIn);
        command.Parameters.AddWithValue("$bout", record.BytesOut);
        command.Parameters.AddWithValue("$dur", record.DurationMs);
        command.Parameters.AddWithValue("$created", record.CreatedAt);
        command.ExecuteNonQuery();
    }

    public IReadOnlyList<AuditRecord> ListAudit(int limit = 100)
    {
        using var connection = _database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT request_id, app_id, alias_id, backend, upstream_model, is_cloud, consent, status, error_code,
                   prompt_tokens, completion_tokens, total_tokens, audio_seconds, cost_cny, bytes_in, bytes_out,
                   duration_ms, created_at
            FROM audit ORDER BY id DESC LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 10_000));
        using var reader = command.ExecuteReader();
        var result = new List<AuditRecord>();
        while (reader.Read())
        {
            result.Add(new AuditRecord(
                reader.GetString(0),
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.GetInt64(5) != 0,
                reader.GetInt64(6) != 0,
                reader.GetString(7),
                reader.IsDBNull(8) ? null : reader.GetString(8),
                reader.IsDBNull(9) ? null : reader.GetInt32(9),
                reader.IsDBNull(10) ? null : reader.GetInt32(10),
                reader.IsDBNull(11) ? null : reader.GetInt32(11),
                reader.IsDBNull(12) ? null : reader.GetDouble(12),
                reader.IsDBNull(13) ? null : reader.GetDouble(13),
                reader.GetInt64(14),
                reader.GetInt64(15),
                reader.GetInt64(16),
                reader.GetString(17)));
        }

        return result;
    }

    public IReadOnlyList<UsageSummaryRow> GetUsageSummary(int days)
    {
        var cutoff = DateTimeOffset.UtcNow.AddDays(-Math.Clamp(days, 1, 3650)).ToString("O");
        using var connection = _database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT app_id, alias_id, COUNT(*),
                   COALESCE(SUM(prompt_tokens), 0), COALESCE(SUM(completion_tokens), 0),
                   COALESCE(SUM(total_tokens), 0), COALESCE(SUM(audio_seconds), 0),
                   COALESCE(SUM(bytes_in), 0), COALESCE(SUM(bytes_out), 0), SUM(cost_cny)
            FROM audit
            WHERE created_at >= $cutoff AND status = 'ok'
            GROUP BY app_id, alias_id
            ORDER BY app_id, alias_id;
            """;
        command.Parameters.AddWithValue("$cutoff", cutoff);
        using var reader = command.ExecuteReader();
        var rows = new List<UsageSummaryRow>();
        while (reader.Read())
        {
            rows.Add(new UsageSummaryRow(
                reader.GetString(0),
                reader.IsDBNull(1) ? null : reader.GetString(1),
                reader.GetInt64(2),
                reader.GetInt64(3),
                reader.GetInt64(4),
                reader.GetInt64(5),
                reader.GetDouble(6),
                reader.GetInt64(7),
                reader.GetInt64(8),
                reader.IsDBNull(9) ? null : reader.GetDouble(9)));
        }

        return rows;
    }

    // ---------- helpers ----------

    private static void ValidateAlias(string aliasId, string[] capabilities, string[] allowedApps)
    {
        if (!ModelHostIds.IsValidAliasId(aliasId))
        {
            throw ModelHostException.BadRequest($"别名不合法：{aliasId}");
        }

        if (capabilities.Length == 0)
        {
            throw ModelHostException.BadRequest("别名至少需要一个 capability。");
        }

        foreach (var capability in capabilities)
        {
            if (!ModelHostConstants.AllCapabilities.Contains(capability, StringComparer.Ordinal))
            {
                throw ModelHostException.BadRequest($"未知 capability：{capability}");
            }
        }

        foreach (var app in allowedApps)
        {
            ValidateAppId(app);
        }
    }

    private static void ValidateAppId(string appId)
    {
        if (string.IsNullOrWhiteSpace(appId)
            || appId.Contains('/')
            || appId.Contains('\\')
            || appId.Contains("..", StringComparison.Ordinal)
            || appId.Length > 128)
        {
            throw ModelHostException.BadRequest("appId 不合法。");
        }
    }

    private static string HashToken(string token) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    private static string NowIso() => DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
}
