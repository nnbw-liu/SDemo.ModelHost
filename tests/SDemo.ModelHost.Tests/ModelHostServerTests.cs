using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using SDemo.ModelHost.Contracts;
using SDemo.ModelHost.Core;
using SDemo.ModelHost.Host;
using SDemo.ModelHost.Storage;

namespace SDemo.ModelHost.Tests;

public sealed class ModelHostServerTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "sdemo-modelhost-tests",
        Guid.NewGuid().ToString("N"));
    private ModelHostStore _store = null!;
    private ModelHostService _service = null!;
    private FakeBackend _local = null!;
    private FakeBackend _cloud = null!;
    private ModelHostServer _server = null!;
    private HttpClient _http = null!;
    private string _agentToken = null!;
    private string _meetingToken = null!;
    private string _agentTokenPath = null!;

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_root);
        var database = new ModelHostDatabase(Path.Combine(_root, "appdata"));
        database.EnsureSchema();
        _store = new ModelHostStore(database);
        _service = new ModelHostService(_store);
        var tokenDir = Path.Combine(_root, "tokens");
        _agentTokenPath = Path.Combine(tokenDir, "sdemo.agent.token");
        _agentToken = _store.IssueToken("sdemo.agent");
        _meetingToken = _store.IssueToken("sdemo.meeting");

        _local = new FakeBackend
        {
            Responder = (alias, endpoint, body, stream) =>
            {
                if (stream)
                {
                    return BackendResponse.FromStream(
                        new MemoryStream(Encoding.UTF8.GetBytes("data: {\"choices\":[{\"delta\":{\"content\":\"hi\"}}]}\n\ndata: [DONE]\n\n")),
                        "text/event-stream",
                        () => ValueTask.CompletedTask);
                }

                return BackendResponse.FromBytes(Encoding.UTF8.GetBytes(
                    """{"id":"chatcmpl-1","object":"chat.completion","model":"chat.default","choices":[{"index":0,"message":{"role":"assistant","content":"pong"},"finish_reason":"stop"}],"usage":{"prompt_tokens":3,"completion_tokens":2,"total_tokens":5}}"""));
            },
        };
        _cloud = new FakeBackend
        {
            Responder = (alias, endpoint, body, stream) =>
                BackendResponse.FromBytes(Encoding.UTF8.GetBytes(
                    """{"id":"cloud-1","object":"chat.completion","model":"upstream-x","choices":[{"index":0,"message":{"role":"assistant","content":"cloud"},"finish_reason":"stop"}],"usage":{"prompt_tokens":7,"completion_tokens":4,"total_tokens":11}}""")),
        };

        _store.UpsertLocalAlias(new LocalAliasInput(
            "chat.default",
            Path.Combine(_root, "model.gguf"),
            Path.Combine(_root, "runtime"),
            "Vulkan0",
            null,
            0,
            99,
            [ModelHostConstants.CapabilityChat],
            ["sdemo.agent"],
            "local test alias",
            30));
        _store.UpsertProvider(new ProviderInput("cloud-provider", "cloud", "https://example.invalid/v1", "provider:cloud", ["chat"], true, 30));
        _store.UpsertCloudAlias(new CloudAliasInput(
            "chat.cloud",
            "cloud-provider",
            "upstream-x",
            [ModelHostConstants.CapabilityChat],
            ["sdemo.agent", "sdemo.meeting"],
            "cloud test alias",
            30));

        _server = new ModelHostServer(_service, _local, _cloud,
            localDataDirectory: Path.Combine(_root, "local"), adminToken: "admin-secret-token");
        _server.Start(0);
        _http = new HttpClient { BaseAddress = new Uri(_server.BaseUrl) };
        return Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        _http.Dispose();
        _server.Dispose();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }

        return Task.CompletedTask;
    }

    [Fact]
    public async Task Health_NoAuth_Ok()
    {
        var response = await _http.GetAsync("/v1/health");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);
        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal(ModelHostConstants.AppId, doc.RootElement.GetProperty("appId").GetString());
    }

    [Fact]
    public async Task MissingOrWrongToken_ReturnsAuthFailed()
    {
        var noToken = await _http.GetAsync("/v1/models");
        Assert.Equal(HttpStatusCode.Unauthorized, noToken.StatusCode);
        Assert.Equal(ModelHostErrorCodes.AuthFailed, await ErrorCode(noToken));

        using var request = new HttpRequestMessage(HttpMethod.Get, "/v1/models");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", new string('x', 64));
        var wrong = await _http.SendAsync(request);
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        Assert.Equal(ModelHostErrorCodes.AuthFailed, await ErrorCode(wrong));
    }

    [Fact]
    public async Task NonLoopbackHost_IsRejected()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/v1/health");
        request.Headers.Host = "evil.example";
        var response = await _http.SendAsync(request);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(ModelHostErrorCodes.BadRequest, await ErrorCode(response));
    }

    [Fact]
    public async Task Models_FilteredByAcl()
    {
        using var agentRequest = new HttpRequestMessage(HttpMethod.Get, "/v1/models");
        agentRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _agentToken);
        var agentResponse = await _http.SendAsync(agentRequest);
        Assert.Equal(HttpStatusCode.OK, agentResponse.StatusCode);
        using var agentJson = JsonDocument.Parse(await agentResponse.Content.ReadAsStringAsync());
        var agentItems = agentJson.RootElement.GetProperty("data").EnumerateArray().ToArray();
        Assert.Equal(["chat.cloud", "chat.default"], agentItems.Select(item => item.GetProperty("id").GetString()!).ToArray());
        Assert.All(agentItems, item => Assert.Equal("sdemo.modelhost", item.GetProperty("owned_by").GetString()));
        Assert.Equal("local", agentItems[1].GetProperty("sdemo").GetProperty("backend").GetString());
        Assert.True(agentResponse.Headers.Contains(ModelHostConstants.RequestIdHeader));

        using var meetingRequest = new HttpRequestMessage(HttpMethod.Get, "/v1/models");
        meetingRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _meetingToken);
        var meetingResponse = await _http.SendAsync(meetingRequest);
        using var meetingJson = JsonDocument.Parse(await meetingResponse.Content.ReadAsStringAsync());
        var meetingIds = meetingJson.RootElement.GetProperty("data").EnumerateArray()
            .Select(item => item.GetProperty("id").GetString()!).ToArray();
        Assert.Equal(["chat.cloud"], meetingIds);
    }

    [Fact]
    public async Task AclDenied_DoesNotReachBackend()
    {
        var response = await PostJsonAsync("/v1/chat/completions", _meetingToken, """{"model":"chat.default","messages":[{"role":"user","content":"hi"}]}""");
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(ModelHostErrorCodes.AclDenied, await ErrorCode(response));
        Assert.Empty(_local.Calls);
    }

    [Fact]
    public async Task LocalChat_ReturnsOpenAiShape_AndAuditsWithoutContent()
    {
        const string prompt = "SECRET_PROMPT_BODY";
        var response = await PostJsonAsync(
            "/v1/chat/completions",
            _agentToken,
            $$"""{"model":"chat.default","messages":[{"role":"user","content":"{{prompt}}"}]}""");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(body);
        Assert.Equal("chat.default", doc.RootElement.GetProperty("model").GetString());
        Assert.Equal("pong", doc.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString());

        Assert.Single(_local.Calls);
        using var sent = JsonDocument.Parse(_local.Calls[0].Body);
        Assert.Equal("chat.default", sent.RootElement.GetProperty("model").GetString());
        Assert.Equal("chat/completions", _local.Calls[0].Endpoint);

        var audit = Assert.Single(_store.ListAudit());
        Assert.Equal("sdemo.agent", audit.AppId);
        Assert.Equal("chat.default", audit.AliasId);
        Assert.Equal("local", audit.Backend);
        Assert.Equal("ok", audit.Status);
        Assert.Equal(3, audit.PromptTokens);
        Assert.Equal(2, audit.CompletionTokens);
        Assert.Equal(5, audit.TotalTokens);
        Assert.Null(audit.CostCny);
        Assert.DoesNotContain(prompt, JsonSerializer.Serialize(audit));
    }

    [Fact]
    public async Task CloudConsent_Required_ThenForwardedWithUpstreamModel()
    {
        var missing = await PostJsonAsync("/v1/chat/completions", _agentToken, """{"model":"chat.cloud","messages":[]}""");
        Assert.Equal(HttpStatusCode.Forbidden, missing.StatusCode);
        Assert.Equal(ModelHostErrorCodes.ConsentRequired, await ErrorCode(missing));
        Assert.Empty(_cloud.Calls);

        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = new StringContent("""{"model":"chat.cloud","messages":[]}""", Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _agentToken);
        request.Headers.Add(ModelHostConstants.CloudConsentHeader, ModelHostConstants.CloudConsentConfirmed);
        var ok = await _http.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Single(_cloud.Calls);
        using var sent = JsonDocument.Parse(_cloud.Calls[0].Body);
        Assert.Equal("upstream-x", sent.RootElement.GetProperty("model").GetString());
        var audit = _store.ListAudit().OrderByDescending(item => item.CreatedAt).First();
        Assert.True(audit.IsCloud);
        Assert.True(audit.Consent);
        Assert.Equal("upstream-x", audit.UpstreamModel);
        Assert.Equal(11, audit.TotalTokens);
    }

    [Fact]
    public async Task CloudFailure_DoesNotFallbackToLocal()
    {
        _cloud.Responder = (_, _, _, _) => throw ModelHostException.BackendError("upstream failed");
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = new StringContent("""{"model":"chat.cloud","messages":[]}""", Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _meetingToken);
        request.Headers.Add(ModelHostConstants.CloudConsentHeader, ModelHostConstants.CloudConsentConfirmed);
        var response = await _http.SendAsync(request);
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Equal(ModelHostErrorCodes.BackendError, await ErrorCode(response));
        Assert.Empty(_local.Calls);
        var audit = _store.ListAudit().Single();
        Assert.Equal("error", audit.Status);
        Assert.Equal(ModelHostErrorCodes.BackendError, audit.ErrorCode);
    }

    [Fact]
    public async Task Stream_ForwardsSse()
    {
        var response = await PostJsonAsync(
            "/v1/chat/completions",
            _agentToken,
            """{"model":"chat.default","stream":true,"messages":[{"role":"user","content":"hi"}]}""");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        var text = await response.Content.ReadAsStringAsync();
        Assert.Contains("data: [DONE]", text);
        Assert.True(_local.Calls[0].Stream);
    }

    [Fact]
    public async Task WrongCapability_UnknownModel_AndUnimplemented()
    {
        var wrongCap = await PostJsonAsync("/v1/embeddings", _agentToken, """{"model":"chat.default","input":"x"}""");
        Assert.Equal(HttpStatusCode.BadRequest, wrongCap.StatusCode);
        Assert.Equal(ModelHostErrorCodes.UnsupportedFeature, await ErrorCode(wrongCap));

        var unknown = await PostJsonAsync("/v1/chat/completions", _agentToken, """{"model":"nope","messages":[]}""");
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Equal(ModelHostErrorCodes.UnknownModel, await ErrorCode(unknown));

        var speech = await PostJsonAsync("/v1/audio/speech", _agentToken, """{"model":"tts","input":"hi"}""");
        Assert.Equal(HttpStatusCode.NotFound, speech.StatusCode);
        Assert.Equal(ModelHostErrorCodes.UnknownModel, await ErrorCode(speech));
    }

    [Fact]
    public void TokenProvisioner_WritesFile_AndRotationInvalidatesOldToken()
    {
        var provisioner = new ModelHostTokenProvisioner(_store, Path.GetDirectoryName(_agentTokenPath)!);
        var first = provisioner.Issue("sdemo.planner");
        var token1 = provisioner.ReadToken("sdemo.planner");
        Assert.NotNull(token1);
        Assert.Equal("sdemo.planner", _store.Authenticate(token1));
        Assert.Equal(first.Path, _agentTokenPath.Replace("sdemo.agent", "sdemo.planner"));

        provisioner.Issue("sdemo.planner");
        var token2 = provisioner.ReadToken("sdemo.planner");
        Assert.NotEqual(token1, token2);
        Assert.Null(_store.Authenticate(token1));
        Assert.Equal("sdemo.planner", _store.Authenticate(token2));
    }

    [Fact]
    public void DpapiSecretStore_RoundTrips()
    {
        var store = new DpapiSecretStore(Path.Combine(_root, "local"));
        store.SetSecret("provider:x", "sk-secret-test");
        var reloaded = new DpapiSecretStore(Path.Combine(_root, "local"));
        Assert.Equal("sk-secret-test", reloaded.GetSecret("provider:x"));
        Assert.True(reloaded.RemoveSecret("provider:x"));
        Assert.Null(reloaded.GetSecret("provider:x"));
    }

    [Fact]
    public async Task AdminPageAndApi_RequireAdminToken()
    {
        var page = await _http.GetAsync("/admin");
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Contains("ModelHost 管理台", await page.Content.ReadAsStringAsync());

        var anonymous = await _http.GetAsync("/v1/admin/overview");
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);

        using (var appRequest = new HttpRequestMessage(HttpMethod.Get, "/v1/admin/overview"))
        {
            appRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _agentToken);
            var appResponse = await _http.SendAsync(appRequest);
            Assert.Equal(HttpStatusCode.Unauthorized, appResponse.StatusCode);
        }

        using var adminRequest = new HttpRequestMessage(HttpMethod.Get, "/v1/admin/overview");
        adminRequest.Headers.Add("X-SDemo-Admin-Token", "admin-secret-token");
        var admin = await _http.SendAsync(adminRequest);
        Assert.Equal(HttpStatusCode.OK, admin.StatusCode);
        using var doc = JsonDocument.Parse(await admin.Content.ReadAsStringAsync());
        Assert.Equal(ModelHostConstants.AppId, doc.RootElement.GetProperty("appId").GetString());
        Assert.True(doc.RootElement.GetProperty("aliases").GetArrayLength() >= 2);

        using var modelsRequest = new HttpRequestMessage(HttpMethod.Get, "/v1/admin/models");
        modelsRequest.Headers.Add("X-SDemo-Admin-Token", "admin-secret-token");
        var models = await _http.SendAsync(modelsRequest);
        Assert.Equal(HttpStatusCode.OK, models.StatusCode);
    }

    [Fact]
    public void ModelRepository_ImportVerify_DetectsCorruption()
    {
        var repoDir = Path.Combine(_root, "repo");
        var source = Path.Combine(_root, "source.gguf");
        var bytes = Encoding.UTF8.GetBytes("fake-model-bytes");
        File.WriteAllBytes(source, bytes);
        var sha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
        var repo = new ModelHostModelRepository(repoDir);

        var entry = repo.Import("model.a", source, sha, "https://example.invalid/m.gguf");
        Assert.Equal("source.gguf", entry.FileName);
        Assert.True(repo.Verify("model.a").Ok);

        File.WriteAllBytes(Path.Combine(repo.ModelsDirectory, entry.FileName), Encoding.UTF8.GetBytes("tampered"));
        Assert.False(repo.Verify("model.a").Ok);

        var mismatch = Assert.Throws<ModelHostException>(() => repo.Import("model.b", source, new string('0', 64)));
        Assert.Equal(ModelHostErrorCodes.BadRequest, mismatch.Code);
    }

    [Fact]
    public async Task CloudAsr_VolcAdapter_UsesPcmAndNormalizes()
    {
        _store.UpsertProvider(new ProviderInput(
            "volc-asr", "volc", "wss://openspeech.bytedance.com/api/v3/sauc/bigmodel_async",
            "provider:volc", ["asr"], true, 30, ModelHostProviderKinds.VolcAsr));
        _store.UpsertCloudAlias(new CloudAliasInput(
            "asr.volc", "volc-asr", "volc.seedasr.sauc.duration", [ModelHostConstants.CapabilityAsr],
            ["sdemo.agent"], "volc asr", 30));
        _cloud.VolcResponder = (_, _, _, _, _) => BackendResponse.FromBytes(Encoding.UTF8.GetBytes(
            """{"text":"火山","language":"zh","duration":1.0,"segments":[{"id":0,"start":0,"end":1,"text":"火山"}]}"""));

        var wav = MakeWav(16000, 16000, 1, 16);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/audio/transcriptions")
        {
            Content = BuildTranscriptionMultipart("asr.volc", wav, "verbose_json", "zh"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _agentToken);
        request.Headers.Add(ModelHostConstants.CloudConsentHeader, ModelHostConstants.CloudConsentConfirmed);
        var response = await _http.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("火山", doc.RootElement.GetProperty("text").GetString());
        Assert.Equal("zh", doc.RootElement.GetProperty("language").GetString());
        Assert.Single(_cloud.VolcCalls);
        Assert.Equal(32000, _cloud.VolcCalls[0].PcmLength);
        Assert.Equal(1.0, _cloud.VolcCalls[0].Duration, 2);
    }

    [Fact]
    public async Task CloudAsr_OpenAiCompatibleForwardsMultipartAndNormalizes()
    {
        _store.UpsertProvider(new ProviderInput("asr-provider", "asr", "https://example.invalid/v1", "provider:asr", ["asr"], true, 30));
        _store.UpsertCloudAlias(new CloudAliasInput(
            "asr.cloud", "asr-provider", "whisper-1", [ModelHostConstants.CapabilityAsr],
            ["sdemo.agent"], "cloud asr", 30));
        _cloud.MultipartResponder = (_, _, _, _) => BackendResponse.FromBytes(Encoding.UTF8.GetBytes(
            """{"text":"hello","language":"en","duration":1.0,"segments":[{"id":0,"start":0,"end":1,"text":"hello"}]}"""));

        var wav = MakeWav(16000, 16000, 1, 16);
        using var missingRequest = new HttpRequestMessage(HttpMethod.Post, "/v1/audio/transcriptions")
        {
            Content = BuildTranscriptionMultipart("asr.cloud", wav, "json", "en"),
        };
        missingRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _agentToken);
        var missing = await _http.SendAsync(missingRequest);
        Assert.Equal(HttpStatusCode.Forbidden, missing.StatusCode);
        Assert.Equal(ModelHostErrorCodes.ConsentRequired, await ErrorCode(missing));

        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/audio/transcriptions")
        {
            Content = BuildTranscriptionMultipart("asr.cloud", wav, "verbose_json", "en"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _agentToken);
        request.Headers.Add(ModelHostConstants.CloudConsentHeader, ModelHostConstants.CloudConsentConfirmed);
        var response = await _http.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("hello", doc.RootElement.GetProperty("text").GetString());
        Assert.Equal("en", doc.RootElement.GetProperty("language").GetString());
        Assert.Equal(1.0, doc.RootElement.GetProperty("duration").GetDouble(), 2);
        Assert.Single(doc.RootElement.GetProperty("segments").EnumerateArray());

        Assert.Single(_cloud.MultipartCalls);
        Assert.Equal("audio/transcriptions", _cloud.MultipartCalls[0].Endpoint);
        Assert.Contains("name=\"model\"", _cloud.MultipartCalls[0].Body);
        Assert.Contains("whisper-1", _cloud.MultipartCalls[0].Body);
        var audit = _store.ListAudit().First();
        Assert.True(audit.IsCloud);
        Assert.True(audit.Consent);
        Assert.Equal(1.0, audit.AudioSeconds!.Value, 2);
    }

    [Fact]
    public async Task CloudAsr_DeepSeekShape_NormalizesTextAndDuration()
    {
        _store.UpsertProvider(new ProviderInput(
            "deepseek-asr", "deepseek", "https://api.example.invalid", "provider:deepseek", ["asr"], true, 30,
            ModelHostProviderKinds.DeepSeekAsr));
        _store.UpsertCloudAlias(new CloudAliasInput(
            "asr.deepseek", "deepseek-asr", "deepseek-asr", [ModelHostConstants.CapabilityAsr],
            ["sdemo.agent"], "deepseek asr", 30));
        _cloud.MultipartResponder = (_, _, _, _) => BackendResponse.FromBytes(Encoding.UTF8.GetBytes(
            """{"request_id":"r1","text":"你好","duration_ms":1200}"""));

        var wav = MakeWav(16000, 16000, 1, 16);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/audio/transcriptions")
        {
            Content = BuildTranscriptionMultipart("asr.deepseek", wav, "verbose_json", "zh"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _agentToken);
        request.Headers.Add(ModelHostConstants.CloudConsentHeader, ModelHostConstants.CloudConsentConfirmed);
        var response = await _http.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("你好", doc.RootElement.GetProperty("text").GetString());
        Assert.Equal("zh", doc.RootElement.GetProperty("language").GetString());
        Assert.Equal(1.2, doc.RootElement.GetProperty("duration").GetDouble(), 2);
        Assert.Equal(1.2, doc.RootElement.GetProperty("segments")[0].GetProperty("end").GetDouble(), 2);
        Assert.Equal("v1/tools/asr", _cloud.MultipartCalls[0].Endpoint);
        Assert.DoesNotContain("name=\"model\"", _cloud.MultipartCalls[0].Body);
    }

    [Fact]
    public async Task Speech_CloudForwardsAudio_AndRequiresConsent()
    {
        _store.UpsertProvider(new ProviderInput("speech-provider", "speech", "https://example.invalid/v1", "provider:speech", ["speech"], true, 30));
        _store.UpsertCloudAlias(new CloudAliasInput(
            "speech.cloud", "speech-provider", "tts-1", [ModelHostConstants.CapabilitySpeech],
            ["sdemo.agent"], "speech test", 30));
        _cloud.Responder = (_, _, _, _) => BackendResponse.FromBytes(Encoding.UTF8.GetBytes("MP3DATA"), "audio/mpeg");

        var missing = await PostJsonAsync(
            "/v1/audio/speech", _agentToken, """{"model":"speech.cloud","input":"你好","voice":"alloy"}""");
        Assert.Equal(HttpStatusCode.Forbidden, missing.StatusCode);
        Assert.Equal(ModelHostErrorCodes.ConsentRequired, await ErrorCode(missing));
        Assert.Empty(_cloud.Calls);

        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/audio/speech")
        {
            Content = new StringContent("""{"model":"speech.cloud","input":"你好","voice":"alloy"}""", Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _agentToken);
        request.Headers.Add(ModelHostConstants.CloudConsentHeader, ModelHostConstants.CloudConsentConfirmed);
        var ok = await _http.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal("audio/mpeg", ok.Content.Headers.ContentType?.MediaType);
        Assert.Equal("MP3DATA", await ok.Content.ReadAsStringAsync());
        Assert.Equal("audio/speech", _cloud.Calls[0].Endpoint);
        using var sent = JsonDocument.Parse(_cloud.Calls[0].Body);
        Assert.Equal("tts-1", sent.RootElement.GetProperty("model").GetString());
        var audit = _store.ListAudit().First();
        Assert.Equal("speech.cloud", audit.AliasId);
        Assert.True(audit.IsCloud);
        Assert.True(audit.Consent);
    }

    [Fact]
    public async Task Speech_LocalTtsRuntimeMissing_ReturnsUnavailable_AndRejectsMp3()
    {
        _store.UpsertLocalAlias(new LocalAliasInput(
            "speech.local", Path.Combine(_root, "tts.gguf"), Path.Combine(_root, "runtime"),
            null, null, 0, 0, [ModelHostConstants.CapabilitySpeech], ["sdemo.agent"],
            "speech local", 30, ModelHostConstants.LocalModeTts));
        var mp3 = await PostJsonAsync(
            "/v1/audio/speech", _agentToken, """{"model":"speech.local","input":"你好","response_format":"mp3"}""");
        Assert.Equal(HttpStatusCode.BadRequest, mp3.StatusCode);
        Assert.Equal(ModelHostErrorCodes.UnsupportedFeature, await ErrorCode(mp3));

        var wav = await PostJsonAsync(
            "/v1/audio/speech", _agentToken, """{"model":"speech.local","input":"你好","voice":"alloy"}""");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, wav.StatusCode);
        Assert.Equal(ModelHostErrorCodes.BackendUnavailable, await ErrorCode(wav));
    }

    [Fact]
    public async Task AsyncChatJob_RunsToSucceeded_AndIsolatesByApp()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/ext/jobs")
        {
            Content = new StringContent(
                """{"kind":"chat.completions","model":"chat.default","request":{"messages":[{"role":"user","content":"hi"}]}}""",
                Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _agentToken);
        request.Headers.TryAddWithoutValidation("Idempotency-Key", "idem-chat-1");
        var created = await _http.SendAsync(request);
        Assert.Equal(HttpStatusCode.Accepted, created.StatusCode);
        using var createdDoc = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var jobId = createdDoc.RootElement.GetProperty("id").GetString()!;

        var replay = await _http.SendAsync(CloneRequest(request, _agentToken));
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        using var replayDoc = JsonDocument.Parse(await replay.Content.ReadAsStringAsync());
        Assert.Equal(jobId, replayDoc.RootElement.GetProperty("id").GetString());

        JsonDocument? final = null;
        for (var i = 0; i < 50; i++)
        {
            using var poll = new HttpRequestMessage(HttpMethod.Get, "/v1/ext/jobs/" + jobId);
            poll.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _agentToken);
            var response = await _http.SendAsync(poll);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var json = await response.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.GetProperty("status").GetString() is "succeeded" or "failed")
            {
                final = JsonDocument.Parse(json);
                break;
            }

            await Task.Delay(50);
        }

        Assert.NotNull(final);
        Assert.Equal("succeeded", final!.RootElement.GetProperty("status").GetString());
        Assert.Equal("pong", final.RootElement.GetProperty("result").GetProperty("choices")[0]
            .GetProperty("message").GetProperty("content").GetString());

        using var other = new HttpRequestMessage(HttpMethod.Get, "/v1/ext/jobs/" + jobId);
        other.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _meetingToken);
        var otherResponse = await _http.SendAsync(other);
        Assert.Equal(HttpStatusCode.NotFound, otherResponse.StatusCode);
        Assert.Equal(ModelHostErrorCodes.JobNotFound, await ErrorCode(otherResponse));
    }

    [Fact]
    public async Task AsyncAudioJob_RunsToSucceeded_WithSegments()
    {
        _store.UpsertLocalAlias(new LocalAliasInput(
            "asr.local",
            Path.Combine(_root, "asr.gguf"),
            Path.Combine(_root, "runtime"),
            null,
            null,
            0,
            0,
            [ModelHostConstants.CapabilityAsr],
            ["sdemo.agent"],
            "asr test",
            60,
            ModelHostConstants.LocalModeAsr,
            Path.Combine(_root, "mmproj.gguf")));
        _local.Responder = (_, _, _, _) => BackendResponse.FromBytes(Encoding.UTF8.GetBytes(
            """{"choices":[{"index":0,"message":{"role":"assistant","content":"<asr_text>你好。","reasoning_content":"language Chinese"}}],"usage":{"prompt_tokens":4,"completion_tokens":2,"total_tokens":6}}"""));

        var wav = MakeWav(16000, 16000, 1, 16);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/ext/jobs")
        {
            Content = BuildJobAudioMultipart("asr.local", wav),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _agentToken);
        var created = await _http.SendAsync(request);
        Assert.Equal(HttpStatusCode.Accepted, created.StatusCode);
        using var createdDoc = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var jobId = createdDoc.RootElement.GetProperty("id").GetString()!;

        JsonDocument? final = null;
        for (var i = 0; i < 100; i++)
        {
            using var poll = new HttpRequestMessage(HttpMethod.Get, "/v1/ext/jobs/" + jobId);
            poll.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _agentToken);
            var response = await _http.SendAsync(poll);
            var json = await response.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.GetProperty("status").GetString() is "succeeded" or "failed")
            {
                final = JsonDocument.Parse(json);
                break;
            }

            await Task.Delay(50);
        }

        Assert.NotNull(final);
        Assert.Equal("succeeded", final!.RootElement.GetProperty("status").GetString());
        var result = final.RootElement.GetProperty("result");
        Assert.Equal("你好。", result.GetProperty("text").GetString());
        Assert.Single(result.GetProperty("segments").EnumerateArray());
        Assert.Equal(1.0, result.GetProperty("duration").GetDouble(), 2);
    }

    private static HttpRequestMessage CloneRequest(HttpRequestMessage source, string token)
    {
        var clone = new HttpRequestMessage(HttpMethod.Post, source.RequestUri)
        {
            Content = new StringContent(
                """{"kind":"chat.completions","model":"chat.default","request":{"messages":[{"role":"user","content":"hi"}]}}""",
                Encoding.UTF8, "application/json"),
        };
        clone.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        clone.Headers.TryAddWithoutValidation("Idempotency-Key", "idem-chat-1");
        return clone;
    }

    private static ByteArrayContent BuildJobAudioMultipart(string model, byte[] wav)
    {
        const string boundary = "----sdemoModelHostJobBoundary";
        using var stream = new MemoryStream();
        void Write(string text) => stream.Write(Encoding.UTF8.GetBytes(text));
        Write($"--{boundary}\r\nContent-Disposition: form-data; name=\"kind\"\r\n\r\naudio.transcription\r\n");
        Write($"--{boundary}\r\nContent-Disposition: form-data; name=\"model\"\r\n\r\n{model}\r\n");
        Write($"--{boundary}\r\nContent-Disposition: form-data; name=\"language\"\r\n\r\nzh\r\n");
        Write($"--{boundary}\r\nContent-Disposition: form-data; name=\"file\"; filename=\"sample.wav\"\r\nContent-Type: audio/wav\r\n\r\n");
        stream.Write(wav);
        Write($"\r\n--{boundary}--\r\n");
        var content = new ByteArrayContent(stream.ToArray());
        content.Headers.ContentType = new MediaTypeHeaderValue("multipart/form-data");
        content.Headers.ContentType.Parameters.Add(new NameValueHeaderValue("boundary", boundary));
        return content;
    }

    [Fact]
    public void Schema_MigratesFromV1_ToLatest()
    {
        var legacyDir = Path.Combine(_root, "legacy");
        Directory.CreateDirectory(legacyDir);
        var legacyPath = Path.Combine(legacyDir, "modelhost.db");
        using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={legacyPath}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE alias (
                    id TEXT PRIMARY KEY, capabilities_json TEXT NOT NULL, backend TEXT NOT NULL,
                    enabled INTEGER NOT NULL DEFAULT 1, description TEXT NULL, local_runtime TEXT NULL,
                    local_model_path TEXT NULL, local_runtime_directory TEXT NULL, local_device TEXT NULL,
                    local_openvino_device TEXT NULL, local_context_size INTEGER NULL, local_gpu_layers INTEGER NULL,
                    provider_id TEXT NULL, upstream_model TEXT NULL, timeout_seconds INTEGER NOT NULL DEFAULT 120,
                    created_at INTEGER NOT NULL);
                CREATE TABLE audit (
                    id INTEGER PRIMARY KEY AUTOINCREMENT, request_id TEXT NOT NULL UNIQUE, app_id TEXT NOT NULL,
                    alias_id TEXT NULL, backend TEXT NULL, upstream_model TEXT NULL, is_cloud INTEGER NOT NULL,
                    consent INTEGER NOT NULL, status TEXT NOT NULL, error_code TEXT NULL, prompt_tokens INTEGER NULL,
                    completion_tokens INTEGER NULL, total_tokens INTEGER NULL, cost_cny REAL NULL,
                    bytes_in INTEGER NOT NULL DEFAULT 0, bytes_out INTEGER NOT NULL DEFAULT 0,
                    duration_ms INTEGER NOT NULL, created_at TEXT NOT NULL);
                PRAGMA user_version = 1;
                """;
            command.ExecuteNonQuery();
        }

        var database = new ModelHostDatabase(legacyDir);
        database.EnsureSchema();
        using var migrated = database.Open();
        var aliasColumns = ReadColumns(migrated, "alias");
        Assert.Contains("local_mode", aliasColumns);
        Assert.Contains("local_mmproj_path", aliasColumns);
        Assert.Contains("local_pooling", aliasColumns);
        Assert.Contains("audio_seconds", ReadColumns(migrated, "audit"));
    }

    private static List<string> ReadColumns(Microsoft.Data.Sqlite.SqliteConnection connection, string table)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA table_info({table});";
        using var reader = command.ExecuteReader();
        var columns = new List<string>();
        while (reader.Read())
        {
            columns.Add(reader.GetString(1));
        }

        return columns;
    }

    [Fact]
    public async Task Embeddings_ForwardsAndAudits()
    {
        _store.UpsertLocalAlias(new LocalAliasInput(
            "embed.default",
            Path.Combine(_root, "embed.gguf"),
            Path.Combine(_root, "runtime"),
            null,
            null,
            0,
            99,
            [ModelHostConstants.CapabilityEmbedding],
            ["sdemo.agent"],
            "embed test",
            30,
            ModelHostConstants.LocalModeEmbedding));
        _local.Responder = (_, _, _, _) => BackendResponse.FromBytes(Encoding.UTF8.GetBytes(
            """{"object":"list","data":[{"object":"embedding","index":0,"embedding":[0.1,0.2]}],"model":"embed.default","usage":{"prompt_tokens":2,"total_tokens":2}}"""));

        var response = await PostJsonAsync("/v1/embeddings", _agentToken, """{"model":"embed.default","input":"x"}""");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(0.1, doc.RootElement.GetProperty("data")[0].GetProperty("embedding")[0].GetDouble(), 3);
        Assert.Equal("embeddings", _local.Calls[0].Endpoint);
        var audit = _store.ListAudit().Single();
        Assert.Equal("embed.default", audit.AliasId);
        Assert.Equal(2, audit.TotalTokens);
    }

    [Fact]
    public async Task Rerank_NormalizesOrderAndReturnDocuments()
    {
        _store.UpsertLocalAlias(new LocalAliasInput(
            "rerank.default",
            Path.Combine(_root, "rerank.gguf"),
            Path.Combine(_root, "runtime"),
            null,
            null,
            0,
            99,
            [ModelHostConstants.CapabilityRerank],
            ["sdemo.agent"],
            "rerank test",
            30,
            ModelHostConstants.LocalModeRerank));
        _local.Responder = (_, _, _, _) => BackendResponse.FromBytes(Encoding.UTF8.GetBytes(
            """{"results":[{"index":0,"relevance_score":0.2},{"index":1,"relevance_score":0.9},{"index":2,"relevance_score":0.5}],"usage":{"prompt_tokens":12,"total_tokens":12}}"""));

        var response = await PostJsonAsync(
            "/v1/ext/rerank",
            _agentToken,
            """{"model":"rerank.default","query":"q","documents":["a","b","c"],"top_n":2,"return_documents":true}""");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var results = doc.RootElement.GetProperty("results").EnumerateArray().ToArray();
        Assert.Equal(2, results.Length);
        Assert.Equal(1, results[0].GetProperty("index").GetInt32());
        Assert.Equal("b", results[0].GetProperty("document").GetProperty("text").GetString());
        Assert.Equal(0.9, results[0].GetProperty("relevance_score").GetDouble(), 3);
        Assert.Equal(2, results[1].GetProperty("index").GetInt32());
        Assert.Equal(12, doc.RootElement.GetProperty("usage").GetProperty("total_tokens").GetInt32());
        Assert.Equal("rerank", _local.Calls[0].Endpoint);
        var audit = _store.ListAudit().Single();
        Assert.Equal("rerank.default", audit.AliasId);
        Assert.Equal(12, audit.TotalTokens);
    }

    [Fact]
    public async Task Asr_TranscribesViaChatAudioPayload_AndReturnsVerboseJson()
    {
        _store.UpsertLocalAlias(new LocalAliasInput(
            "asr.local",
            Path.Combine(_root, "asr.gguf"),
            Path.Combine(_root, "runtime"),
            null,
            null,
            0,
            0,
            [ModelHostConstants.CapabilityAsr],
            ["sdemo.agent"],
            "asr test",
            60,
            ModelHostConstants.LocalModeAsr,
            Path.Combine(_root, "mmproj.gguf")));
        _local.Responder = (_, _, _, _) => BackendResponse.FromBytes(Encoding.UTF8.GetBytes(
            """{"choices":[{"index":0,"message":{"role":"assistant","content":"<asr_text>你好","reasoning_content":"language Chinese"},"finish_reason":"stop"}],"usage":{"prompt_tokens":10,"completion_tokens":5,"total_tokens":15}}"""));

        var wav = MakeWav(16000, 16000, 1, 16);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/audio/transcriptions")
        {
            Content = BuildTranscriptionMultipart("asr.local", wav, "verbose_json", "zh"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _agentToken);
        var response = await _http.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(body);
        Assert.Equal("你好", doc.RootElement.GetProperty("text").GetString());
        Assert.Equal("zh", doc.RootElement.GetProperty("language").GetString());
        Assert.Equal(1.0, doc.RootElement.GetProperty("duration").GetDouble(), 2);
        Assert.Equal(1.0, doc.RootElement.GetProperty("segments")[0].GetProperty("end").GetDouble(), 2);

        Assert.Equal("chat/completions", _local.Calls[0].Endpoint);
        using var upstream = JsonDocument.Parse(_local.Calls[0].Body);
        var audioBlock = upstream.RootElement.GetProperty("messages")[0].GetProperty("content")[1];
        Assert.Equal("input_audio", audioBlock.GetProperty("type").GetString());
        Assert.Equal("wav", audioBlock.GetProperty("input_audio").GetProperty("format").GetString());
        Assert.Equal(Convert.ToBase64String(wav), audioBlock.GetProperty("input_audio").GetProperty("data").GetString());

        var audit = _store.ListAudit().Single();
        Assert.Equal("asr.local", audit.AliasId);
        Assert.Equal(15, audit.TotalTokens);
        Assert.Equal(1.0, audit.AudioSeconds!.Value, 2);
        Assert.DoesNotContain(Convert.ToBase64String(wav), JsonSerializer.Serialize(audit));
    }

    [Fact]
    public async Task Asr_InvalidWav_ReturnsBadRequest()
    {
        _store.UpsertLocalAlias(new LocalAliasInput(
            "asr.local",
            Path.Combine(_root, "asr.gguf"),
            Path.Combine(_root, "runtime"),
            null,
            null,
            0,
            0,
            [ModelHostConstants.CapabilityAsr],
            ["sdemo.agent"],
            "asr test",
            60,
            ModelHostConstants.LocalModeAsr,
            Path.Combine(_root, "mmproj.gguf")));
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/audio/transcriptions")
        {
            Content = BuildTranscriptionMultipart("asr.local", Encoding.UTF8.GetBytes("not a wav"), "json", null),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _agentToken);
        var response = await _http.SendAsync(request);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(ModelHostErrorCodes.BadRequest, await ErrorCode(response));
    }

    private static byte[] MakeWav(int sampleCount, int sampleRate, short channels, short bitsPerSample)
    {
        var dataSize = sampleCount * channels * (bitsPerSample / 8);
        var buffer = new byte[44 + dataSize];
        Encoding.ASCII.GetBytes("RIFF").CopyTo(buffer, 0);
        BitConverter.GetBytes(36 + dataSize).CopyTo(buffer, 4);
        Encoding.ASCII.GetBytes("WAVE").CopyTo(buffer, 8);
        Encoding.ASCII.GetBytes("fmt ").CopyTo(buffer, 12);
        BitConverter.GetBytes(16).CopyTo(buffer, 16);
        BitConverter.GetBytes((short)1).CopyTo(buffer, 20);
        BitConverter.GetBytes(channels).CopyTo(buffer, 22);
        BitConverter.GetBytes(sampleRate).CopyTo(buffer, 24);
        BitConverter.GetBytes(sampleRate * channels * (bitsPerSample / 8)).CopyTo(buffer, 28);
        BitConverter.GetBytes((short)(channels * (bitsPerSample / 8))).CopyTo(buffer, 32);
        BitConverter.GetBytes(bitsPerSample).CopyTo(buffer, 34);
        Encoding.ASCII.GetBytes("data").CopyTo(buffer, 36);
        BitConverter.GetBytes(dataSize).CopyTo(buffer, 40);
        return buffer;
    }

    private static ByteArrayContent BuildTranscriptionMultipart(
        string model,
        byte[] wav,
        string responseFormat,
        string? language)
    {
        const string boundary = "----sdemoModelHostBoundary";
        using var stream = new MemoryStream();
        void Write(string text) => stream.Write(Encoding.UTF8.GetBytes(text));
        Write($"--{boundary}\r\nContent-Disposition: form-data; name=\"model\"\r\n\r\n{model}\r\n");
        Write($"--{boundary}\r\nContent-Disposition: form-data; name=\"response_format\"\r\n\r\n{responseFormat}\r\n");
        if (!string.IsNullOrWhiteSpace(language))
        {
            Write($"--{boundary}\r\nContent-Disposition: form-data; name=\"language\"\r\n\r\n{language}\r\n");
        }

        Write($"--{boundary}\r\nContent-Disposition: form-data; name=\"file\"; filename=\"sample.wav\"\r\nContent-Type: audio/wav\r\n\r\n");
        stream.Write(wav);
        Write($"\r\n--{boundary}--\r\n");
        var content = new ByteArrayContent(stream.ToArray());
        content.Headers.ContentType = new MediaTypeHeaderValue("multipart/form-data");
        content.Headers.ContentType.Parameters.Add(new NameValueHeaderValue("boundary", boundary));
        return content;
    }

    private async Task<HttpResponseMessage> PostJsonAsync(string path, string token, string json)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await _http.SendAsync(request);
    }

    private static async Task<string?> ErrorCode(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.GetProperty("error").GetProperty("code").GetString();
    }

    private sealed class FakeBackend : IBackendInvoker, IMultipartBackendInvoker, IVolcAsrInvoker
    {
        public List<(AliasRecord Alias, int PcmLength, double Duration, string? Language)> VolcCalls { get; } = [];

        public Func<AliasRecord, byte[], double, string?, string?, BackendResponse> VolcResponder { get; set; } = null!;

        public Task<BackendResponse> InvokeVolcAsrAsync(
            AliasRecord alias,
            byte[] pcm16kMono,
            double durationSeconds,
            string? language,
            string? prompt,
            CancellationToken cancellationToken)
        {
            VolcCalls.Add((alias, pcm16kMono.Length, durationSeconds, language));
            return Task.FromResult(VolcResponder(alias, pcm16kMono, durationSeconds, language, prompt));
        }
        public List<(AliasRecord Alias, string Endpoint, string Body, bool Stream)> Calls { get; } = [];

        public List<(AliasRecord Alias, string Endpoint, string Body, string ContentType)> MultipartCalls { get; } = [];

        public Func<AliasRecord, string, string, bool, BackendResponse> Responder { get; set; } = null!;

        public Func<AliasRecord, string, string, string, BackendResponse> MultipartResponder { get; set; } = null!;

        public Task<BackendResponse> InvokeMultipartAsync(
            AliasRecord alias,
            string endpoint,
            byte[] multipartBody,
            string contentType,
            CancellationToken cancellationToken)
        {
            var body = Encoding.UTF8.GetString(multipartBody);
            MultipartCalls.Add((alias, endpoint, body, contentType));
            return Task.FromResult(MultipartResponder(alias, endpoint, body, contentType));
        }

        public Task<BackendResponse> InvokeAsync(
            AliasRecord alias,
            string endpoint,
            byte[] requestBody,
            bool stream,
            CancellationToken cancellationToken)
        {
            var body = Encoding.UTF8.GetString(requestBody);
            Calls.Add((alias, endpoint, body, stream));
            return Task.FromResult(Responder(alias, endpoint, body, stream));
        }
    }
}
