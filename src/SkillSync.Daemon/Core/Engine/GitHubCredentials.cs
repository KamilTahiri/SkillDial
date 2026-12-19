using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace SkillSync.Daemon.Core.Engine;

/// <summary>What Settings shows about GitHub access: which credential is used and the last REST quota GitHub reported.</summary>
public sealed record GitHubAuthStatus(
    [property: JsonPropertyName("mode")] string Mode,
    [property: JsonPropertyName("token_saved")] bool TokenSaved,
    [property: JsonPropertyName("use_gh_cli")] bool UseGhCli,
    [property: JsonPropertyName("gh_cli_error")] string? GhCliError,
    [property: JsonPropertyName("can_store_token")] bool CanStoreToken,
    [property: JsonPropertyName("rate_limit")] int? RateLimit,
    [property: JsonPropertyName("rate_remaining")] int? RateRemaining,
    [property: JsonPropertyName("rate_reset_at")] DateTimeOffset? RateResetAt);

/// <summary>
/// Optional GitHub sign-in for the few REST calls Explore still makes (stars, ref fallback, tree fallback). Anonymous
/// clients get 60 requests an hour; a personal access token or the GitHub CLI's own sign-in raises that to 5,000.
/// The token is only ever sent to api.github.com, is stored encrypted for the current Windows user (never in plain
/// text), and the GitHub CLI token is read on demand and kept in memory only.
/// </summary>
public sealed class GitHubCredentials
{
    private static readonly Regex TokenShape = new(@"\A(gh[pousr]_[A-Za-z0-9_]{20,250}|github_pat_[A-Za-z0-9_]{20,250}|[0-9a-f]{40})\z", RegexOptions.CultureInvariant);
    private static readonly TimeSpan CliTokenLifetime = TimeSpan.FromHours(1);
    private readonly string _settingsPath;
    private readonly object _gate = new();
    private Settings? _settings;
    private string? _token;
    private (string? Token, DateTimeOffset At)? _cliToken;
    private string? _cliError;
    private int? _limit, _remaining;
    private DateTimeOffset? _reset;

    public GitHubCredentials(string skillDialRoot) => _settingsPath = Path.Combine(skillDialRoot, "github-auth.json");

    /// <summary>Encrypts a token at rest (DPAPI on Windows). Null: tokens cannot be saved, only the GitHub CLI sign-in works.</summary>
    public Func<byte[], byte[]>? Protect { get; set; }
    public Func<byte[], byte[]>? Unprotect { get; set; }
    /// <summary>Reads the GitHub CLI's token (<c>gh auth token</c>). Null when the host cannot run it.</summary>
    public Func<CancellationToken, Task<string?>>? CliTokenSource { get; set; }

    private sealed class Settings
    {
        [JsonPropertyName("use_gh_cli")] public bool UseGhCli { get; set; }
        [JsonPropertyName("token")] public string? ProtectedToken { get; set; }
    }

    public static bool IsValidToken(string? token) => token is not null && TokenShape.IsMatch(token.Trim());

    public GitHubAuthStatus Status()
    {
        var settings = Load();
        var mode = settings.ProtectedToken is not null ? "token" : settings.UseGhCli ? "gh-cli" : "anonymous";
        lock (_gate)
            return new GitHubAuthStatus(mode, settings.ProtectedToken is not null, settings.UseGhCli, settings.UseGhCli ? _cliError : null,
                Protect is not null, _limit, _remaining, _reset);
    }

    public void SaveToken(string token)
    {
        token = token.Trim();
        if (!IsValidToken(token)) throw new ArgumentException("That does not look like a GitHub token (ghp_…, github_pat_… or a 40-character classic token).");
        if (Protect is null) throw new InvalidOperationException("Saving a token needs Windows data protection. Use the GitHub CLI sign-in instead.");
        var settings = Load();
        settings.ProtectedToken = Convert.ToBase64String(Protect(Encoding.UTF8.GetBytes(token)));
        lock (_gate) { _token = token; ResetQuota(); }
        Save(settings);
    }

    public void ClearToken()
    {
        var settings = Load();
        settings.ProtectedToken = null;
        lock (_gate) { _token = null; ResetQuota(); }
        Save(settings);
    }

    public void SetUseGhCli(bool enabled)
    {
        var settings = Load();
        settings.UseGhCli = enabled;
        lock (_gate) { _cliToken = null; _cliError = null; ResetQuota(); }
        Save(settings);
    }

    private void ResetQuota() { _limit = null; _remaining = null; _reset = null; }

    /// <summary>The token to send, or null for anonymous access. A saved token wins over the GitHub CLI sign-in.</summary>
    public async Task<string?> GetTokenAsync(CancellationToken ct)
    {
        var settings = Load();
        if (settings.ProtectedToken is { } stored)
        {
            lock (_gate) if (_token is not null) return _token;
            try
            {
                var token = Unprotect is null ? null : Encoding.UTF8.GetString(Unprotect(Convert.FromBase64String(stored)));
                lock (_gate) _token = IsValidToken(token) ? token : null;
                return _token;
            }
            catch (Exception error) when (error is FormatException or System.Security.Cryptography.CryptographicException) { return null; }
        }
        if (!settings.UseGhCli || CliTokenSource is null) return null;
        lock (_gate)
            if (_cliToken is { } cached && DateTimeOffset.UtcNow - cached.At < CliTokenLifetime) return cached.Token;
        string? cli = null;
        string? problem = null;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(6));
            cli = (await CliTokenSource(timeout.Token).ConfigureAwait(false))?.Trim();
            if (!IsValidToken(cli)) { cli = null; problem = "The GitHub CLI is not signed in. Run gh auth login, then try again."; }
        }
        catch (Exception error) when (error is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            problem = "The GitHub CLI (gh) was not found or did not answer.";
        }
        lock (_gate) { _cliToken = (cli, DateTimeOffset.UtcNow); _cliError = problem; }
        return cli;
    }

    /// <summary>Signs a request when it goes to the GitHub REST API; any other host never sees the token.</summary>
    public async Task ApplyAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (!IsApi(request.RequestUri) || request.Headers.Authorization is not null) return;
        if (await GetTokenAsync(ct).ConfigureAwait(false) is { } token)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    /// <summary>Remembers the REST quota GitHub reported, for Settings and for error messages.</summary>
    public void Observe(HttpResponseMessage response)
    {
        if (!IsApi(response.RequestMessage?.RequestUri)) return;
        static int? Read(HttpResponseMessage response, string name) =>
            response.Headers.TryGetValues(name, out var values) && int.TryParse(values.FirstOrDefault(), out var value) ? value : null;
        var limit = Read(response, "X-RateLimit-Limit");
        var remaining = Read(response, "X-RateLimit-Remaining");
        var reset = Read(response, "X-RateLimit-Reset");
        if (limit is null && remaining is null) return;
        lock (_gate)
        {
            _limit = limit ?? _limit;
            _remaining = remaining ?? _remaining;
            _reset = reset is { } seconds ? DateTimeOffset.FromUnixTimeSeconds(seconds) : _reset;
        }
    }

    public bool IsSignedIn => Load() is { } settings && (settings.ProtectedToken is not null || settings.UseGhCli && _cliToken is { Token: not null });

    private static bool IsApi(Uri? uri) => uri is not null && string.Equals(uri.Host, "api.github.com", StringComparison.OrdinalIgnoreCase);

    private Settings Load()
    {
        lock (_gate)
        {
            if (_settings is not null) return _settings;
            try
            {
                _settings = File.Exists(_settingsPath) ? JsonSerializer.Deserialize<Settings>(File.ReadAllText(_settingsPath)) ?? new() : new();
            }
            catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException) { _settings = new(); }
            return _settings;
        }
    }

    private void Save(Settings settings)
    {
        lock (_gate) _settings = settings;
        Directory.CreateDirectory(Path.GetDirectoryName(_settingsPath)!);
        AtomicFileWriter.WriteTextAtomicallyAsync(_settingsPath, JsonSerializer.Serialize(settings)).GetAwaiter().GetResult();
    }
}
