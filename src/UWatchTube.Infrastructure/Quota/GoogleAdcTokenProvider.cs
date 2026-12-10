using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using UWatchTube.Application;
using UWatchTube.Domain;

namespace UWatchTube.Infrastructure.Quota;

/// <summary>Read-only Google Application Default Credentials token provider.
/// Supports service-account JSON, authorized_user (gcloud ADC) JSON, and the
/// GCE/Cloud Run metadata server. Tokens are cached in memory only and are
/// never logged, returned to clients, or written to disk.</summary>
public sealed class GoogleAdcTokenProvider : IGoogleQuotaTokenProvider, IDisposable
{
    private static readonly string[] Scopes =
    {
        "https://www.googleapis.com/auth/monitoring.read",
        "https://www.googleapis.com/auth/cloud-platform.read-only",
    };

    private readonly IHttpClientFactory _httpFactory;
    private readonly UWatchTubeOptions _options;
    private readonly ILogger<GoogleAdcTokenProvider> _logger;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _lock = new(1, 1);

    private string? _cachedToken;
    private DateTimeOffset _cachedUntil = DateTimeOffset.MinValue;
    private string? _cachedProject;
    private string? _cachedError;
    private bool _cachedMissingConfig;

    public GoogleAdcTokenProvider(
        IHttpClientFactory httpFactory,
        IOptions<UWatchTubeOptions> options,
        ILogger<GoogleAdcTokenProvider> logger,
        TimeProvider? time = null)
    {
        _httpFactory = httpFactory ?? throw new ArgumentNullException(nameof(httpFactory));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _time = time ?? TimeProvider.System;
    }

    public async Task<GoogleQuotaTokenResult> GetAsync(CancellationToken ct = default)
    {
        var now = _time.GetUtcNow();
        if (_cachedToken is not null && _cachedUntil > now)
            return new GoogleQuotaTokenResult(_cachedToken, _cachedProject, null, false);
        if (_cachedError is not null && _cachedUntil > now)
            return new GoogleQuotaTokenResult(null, _cachedProject, _cachedError, _cachedMissingConfig);

        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            now = _time.GetUtcNow();
            if (_cachedToken is not null && _cachedUntil > now)
                return new GoogleQuotaTokenResult(_cachedToken, _cachedProject, null, false);
            if (_cachedError is not null && _cachedUntil > now)
                return new GoogleQuotaTokenResult(null, _cachedProject, _cachedError, _cachedMissingConfig);

            var result = await AcquireAsync(ct).ConfigureAwait(false);
            _cachedToken = result.AccessToken;
            _cachedProject = result.ProjectId;
            _cachedError = result.Error;
            _cachedMissingConfig = result.MissingConfig;
            _cachedUntil = result.AccessToken is not null
                ? now.AddMinutes(50)
                : now.AddSeconds(30);
            return result;
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task<GoogleQuotaTokenResult> AcquireAsync(CancellationToken ct)
    {
        var configuredProject = ResolveConfiguredProjectId();
        var credentialPath = ResolveCredentialPath();
        if (credentialPath is not null)
        {
            GoogleQuotaTokenResult result;
            try
            {
                result = await AcquireFromFileAsync(credentialPath, configuredProject, ct).ConfigureAwait(false);
            }
            catch (JsonException)
            {
                result = Failure(configuredProject, "ADC JSON could not be parsed.", missingConfig: false);
            }
            catch (CryptographicException)
            {
                result = Failure(configuredProject, "ADC private key could not be loaded.", missingConfig: false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                result = Failure(configuredProject, "ADC token request timed out.", missingConfig: false);
            }
            catch (HttpRequestException)
            {
                result = Failure(configuredProject, "ADC token endpoint was unreachable.", missingConfig: false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                result = Failure(configuredProject, "ADC credential file could not be read.", missingConfig: false);
            }
            if (result.AccessToken is not null || !result.MissingConfig)
                return result;
        }

        var metadata = await AcquireFromMetadataServerAsync(configuredProject, ct).ConfigureAwait(false);
        if (metadata.AccessToken is not null)
            return metadata;

        return new GoogleQuotaTokenResult(
            null,
            configuredProject ?? metadata.ProjectId,
            configuredProject is null
                ? "Google Cloud project ID is not configured. Set UWatchTube:GoogleCloudProjectId, GOOGLE_CLOUD_PROJECT, or GCLOUD_PROJECT."
                : metadata.Error ?? "No Google Application Default Credentials were found. Run 'gcloud auth application-default login' with monitoring.read and cloud-platform.read-only scopes.",
            MissingConfig: true);
    }

    private async Task<GoogleQuotaTokenResult> AcquireFromFileAsync(
        string path, string? configuredProject, CancellationToken ct)
    {
        var json = await File.ReadAllTextAsync(path, ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var type = GetString(root, "type");
        var project = configuredProject
            ?? GetString(root, "quota_project_id")
            ?? GetString(root, "project_id")
            ?? ResolveGcloudProjectId();

        if (string.Equals(type, "service_account", StringComparison.OrdinalIgnoreCase))
        {
            var tokenUri = GetString(root, "token_uri") ?? "https://oauth2.googleapis.com/token";
            var email = GetString(root, "client_email");
            var privateKey = GetString(root, "private_key");
            if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(privateKey))
                return Failure(project, "Service-account ADC is missing client_email or private_key.", missingConfig: false);

            var assertion = CreateServiceAccountAssertion(email, privateKey, tokenUri, _time.GetUtcNow());
            var form = new Dictionary<string, string>
            {
                ["grant_type"] = "urn:ietf:params:oauth:grant-type:jwt-bearer",
                ["assertion"] = assertion,
            };
            var token = await ExchangeAsync(tokenUri, form, ct).ConfigureAwait(false);
            if (token.Error is not null)
                return Failure(project, token.Error, missingConfig: false);
            _logger.LogInformation("Google quota credentials loaded from service-account ADC");
            return new GoogleQuotaTokenResult(token.AccessToken, project, null, false);
        }

        if (string.Equals(type, "authorized_user", StringComparison.OrdinalIgnoreCase))
        {
            var clientId = GetString(root, "client_id");
            var clientSecret = GetString(root, "client_secret");
            var refreshToken = GetString(root, "refresh_token");
            if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(clientSecret) || string.IsNullOrWhiteSpace(refreshToken))
                return Failure(project, "Authorized-user ADC is missing client_id, client_secret, or refresh_token.", missingConfig: false);

            var form = new Dictionary<string, string>
            {
                ["grant_type"] = "refresh_token",
                ["client_id"] = clientId,
                ["client_secret"] = clientSecret,
                ["refresh_token"] = refreshToken,
            };
            var token = await ExchangeAsync("https://oauth2.googleapis.com/token", form, ct).ConfigureAwait(false);
            if (token.Error is not null)
                return Failure(project, token.Error, missingConfig: false);
            _logger.LogInformation("Google quota credentials loaded from authorized-user ADC");
            return new GoogleQuotaTokenResult(token.AccessToken, project, null, false);
        }

        return Failure(project,
            $"Unsupported ADC credential type '{Sanitize(type ?? "unknown")}'. Use service_account or authorized_user credentials.",
            missingConfig: false);
    }

    private async Task<GoogleQuotaTokenResult> AcquireFromMetadataServerAsync(
        string? configuredProject, CancellationToken ct)
    {
        var host = Environment.GetEnvironmentVariable("GCE_METADATA_HOST");
        var baseUri = string.IsNullOrWhiteSpace(host)
            ? "http://metadata.google.internal"
            : $"http://{host}";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get,
                $"{baseUri}/computeMetadata/v1/instance/service-accounts/default/token");
            request.Headers.TryAddWithoutValidation("Metadata-Flavor", "Google");
            using var response = await _httpFactory.CreateClient("google-auth")
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return Failure(configuredProject, "Metadata-server ADC token request was rejected.", missingConfig: true);

            var body = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            var token = ParseTokenResponse(body);
            if (token.AccessToken is null)
                return Failure(configuredProject, "Metadata-server ADC token response was unusable.", missingConfig: true);

            var project = configuredProject;
            if (project is null)
            {
                using var projectRequest = new HttpRequestMessage(HttpMethod.Get,
                    $"{baseUri}/computeMetadata/v1/project/project-id");
                projectRequest.Headers.TryAddWithoutValidation("Metadata-Flavor", "Google");
                using var projectResponse = await _httpFactory.CreateClient("google-auth")
                    .SendAsync(projectRequest, timeout.Token).ConfigureAwait(false);
                if (projectResponse.IsSuccessStatusCode)
                    project = (await projectResponse.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false)).Trim();
            }

            _logger.LogInformation("Google quota credentials loaded from metadata server");
            return new GoogleQuotaTokenResult(token.AccessToken, project, null, false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Failure(configuredProject, "Metadata-server ADC was not reachable.", missingConfig: true);
        }
        catch (HttpRequestException)
        {
            return Failure(configuredProject, "Metadata-server ADC was not reachable.", missingConfig: true);
        }
    }

    private async Task<(string? AccessToken, string? Error)> ExchangeAsync(
        string tokenUri, IReadOnlyDictionary<string, string> form, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, tokenUri)
        {
            Content = new FormUrlEncodedContent(form),
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(6));
        using var response = await _httpFactory.CreateClient("google-auth")
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
        var token = ParseTokenResponse(body);
        if (!response.IsSuccessStatusCode)
            return (null, $"Google ADC token exchange failed ({(int)response.StatusCode}). Check ADC scopes and network access.");
        if (token.AccessToken is null)
            return (null, "Google ADC token exchange returned no access token.");
        return (token.AccessToken, null);
    }

    private static (string? AccessToken, long ExpiresIn) ParseTokenResponse(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var accessToken = GetString(root, "access_token");
            long expiresIn = 3600;
            if (root.TryGetProperty("expires_in", out var exp))
            {
                if (exp.ValueKind == JsonValueKind.Number && exp.TryGetInt64(out var n)) expiresIn = n;
                else if (exp.ValueKind == JsonValueKind.String && long.TryParse(exp.GetString(), out var s)) expiresIn = s;
            }
            return (accessToken, expiresIn);
        }
        catch (JsonException)
        {
            return (null, 0);
        }
    }

    private static string CreateServiceAccountAssertion(
        string email, string privateKeyPem, string audience, DateTimeOffset now)
    {
        var header = new Dictionary<string, object> { ["alg"] = "RS256", ["typ"] = "JWT" };
        var claims = new Dictionary<string, object>
        {
            ["iss"] = email,
            ["scope"] = string.Join(' ', Scopes),
            ["aud"] = audience,
            ["iat"] = now.ToUnixTimeSeconds(),
            ["exp"] = now.AddHours(1).ToUnixTimeSeconds(),
        };
        var headerPart = Base64Url(JsonSerializer.SerializeToUtf8Bytes(header));
        var claimsPart = Base64Url(JsonSerializer.SerializeToUtf8Bytes(claims));
        var signingInput = Encoding.ASCII.GetBytes($"{headerPart}.{claimsPart}");
        using var rsa = RSA.Create();
        rsa.ImportFromPem(privateKeyPem);
        var signature = rsa.SignData(signingInput, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return $"{headerPart}.{claimsPart}.{Base64Url(signature)}";
    }

    private static string Base64Url(byte[] data)
        => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private string? ResolveConfiguredProjectId()
    {
        if (!string.IsNullOrWhiteSpace(_options.GoogleCloudProjectId))
            return _options.GoogleCloudProjectId.Trim();
        foreach (var name in new[]
                 {
                     "GOOGLE_CLOUD_PROJECT", "GCLOUD_PROJECT", "GOOGLE_CLOUD_PROJECT_ID",
                     "UWatchTube__GoogleCloudProjectId",
                 })
        {
            var value = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrWhiteSpace(value)) return value.Trim();
        }
        return ResolveGcloudProjectId();
    }

    private string? ResolveCredentialPath()
    {
        if (!string.IsNullOrWhiteSpace(_options.GoogleApplicationCredentials))
            return _options.GoogleApplicationCredentials.Trim();
        foreach (var name in new[] { "GOOGLE_APPLICATION_CREDENTIALS", "UWT_GOOGLE_APPLICATION_CREDENTIALS" })
        {
            var value = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrWhiteSpace(value)) return value.Trim();
        }

        var candidates = new List<string>();
        var cloudSdkConfig = Environment.GetEnvironmentVariable("CLOUDSDK_CONFIG");
        if (!string.IsNullOrWhiteSpace(cloudSdkConfig))
            candidates.Add(Path.Combine(cloudSdkConfig, "application_default_credentials.json"));
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (!string.IsNullOrWhiteSpace(appData))
            candidates.Add(Path.Combine(appData, "gcloud", "application_default_credentials.json"));
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(home))
            candidates.Add(Path.Combine(home, ".config", "gcloud", "application_default_credentials.json"));

        return candidates.FirstOrDefault(File.Exists);
    }

    private static string? ResolveGcloudProjectId()
    {
        var candidates = new List<string>();
        var cloudSdkConfig = Environment.GetEnvironmentVariable("CLOUDSDK_CONFIG");
        if (!string.IsNullOrWhiteSpace(cloudSdkConfig))
            candidates.Add(Path.Combine(cloudSdkConfig, "configurations", "config_default"));
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (!string.IsNullOrWhiteSpace(appData))
            candidates.Add(Path.Combine(appData, "gcloud", "configurations", "config_default"));
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(home))
            candidates.Add(Path.Combine(home, ".config", "gcloud", "configurations", "config_default"));

        foreach (var path in candidates)
        {
            try
            {
                if (!File.Exists(path)) continue;
                foreach (var raw in File.ReadLines(path))
                {
                    var line = raw.Trim();
                    if (line.StartsWith('#')) continue;
                    var eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    if (!line[..eq].Trim().Equals("project", StringComparison.OrdinalIgnoreCase)) continue;
                    var value = line[(eq + 1)..].Trim();
                    if (!string.IsNullOrWhiteSpace(value)) return value;
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return null;
    }

    private static GoogleQuotaTokenResult Failure(string? project, string error, bool missingConfig)
        => new(null, project, Sanitize(error), missingConfig);

    private static string? GetString(JsonElement root, string name)
        => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string Sanitize(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "Google quota diagnostic failed.";
        var text = value.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return text.Length <= 300 ? text : text[..300] + "…";
    }

    public void Dispose() => _lock.Dispose();
}
