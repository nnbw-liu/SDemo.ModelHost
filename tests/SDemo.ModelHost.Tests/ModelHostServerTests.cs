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

        _server = new ModelHostServer(_service, _local, _cloud);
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
        Assert.Equal(HttpStatusCode.NotImplemented, speech.StatusCode);
        Assert.Equal(ModelHostErrorCodes.NotImplemented, await ErrorCode(speech));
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

    private sealed class FakeBackend : IBackendInvoker
    {
        public List<(AliasRecord Alias, string Endpoint, string Body, bool Stream)> Calls { get; } = [];

        public Func<AliasRecord, string, string, bool, BackendResponse> Responder { get; set; } = null!;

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
