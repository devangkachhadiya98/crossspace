using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using CrossSpace.Core.Models;

namespace CrossSpace.Core.Updates;

/// <summary>
/// Explicit, opt-in HTTPS-only update checker querying GitHub Releases.
/// Never runs automatically without user opt-in and validates all returned URLs.
/// </summary>
public static partial class UpdateChecker
{
    public const string DefaultRepoSlug = "devangkachhadiya98/crossspace";

    private static readonly HttpClient SharedHttpClient = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(10)
    })
    {
        Timeout = TimeSpan.FromSeconds(8)
    };

    [GeneratedRegex(@"^[A-Za-z0-9](?:[A-Za-z0-9-]{0,37}[A-Za-z0-9])?/[A-Za-z0-9_.-]+$", RegexOptions.Compiled)]
    private static partial Regex RepoSlugRegex();

    [GeneratedRegex(@"[^A-Za-z0-9._-]", RegexOptions.Compiled)]
    private static partial Regex InvalidUaCharsRegex();

    public static bool IsRepoSlugConfigured(string? slug)
    {
        if (string.IsNullOrWhiteSpace(slug))
        {
            return false;
        }

        string trimmed = slug.Trim();
        if (trimmed.Contains('<') || trimmed.Contains('>') || trimmed.Contains("your-github-username", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!RepoSlugRegex().IsMatch(trimmed))
        {
            return false;
        }

        int slashIdx = trimmed.IndexOf('/');
        string repo = trimmed[(slashIdx + 1)..];
        if (repo is "." or ".." || repo.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }

        return true;
    }

    public static bool IsAllowedReleaseUrl(string? url, string? expectedRepoSlug = null)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase)
            || !uri.IsDefaultPort
            || !string.IsNullOrEmpty(uri.UserInfo))
        {
            return false;
        }

        string path = uri.AbsolutePath;
        if (path.Contains("..", StringComparison.Ordinal)
            || path.Contains("/releases/download/", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(expectedRepoSlug))
        {
            string slug = expectedRepoSlug.Trim();
            if (!IsRepoSlugConfigured(slug))
            {
                return false;
            }

            string prefix = $"/{slug}/releases";
            return string.Equals(path, prefix, StringComparison.OrdinalIgnoreCase)
                || path.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase);
        }

        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments.Length >= 3
            && string.Equals(segments[2], "releases", StringComparison.OrdinalIgnoreCase);
    }

    public static async Task<UpdateCheckResult> CheckLatestAsync(
        string currentVersion,
        string? repoSlug = null,
        HttpClient? httpClient = null,
        CancellationToken ct = default)
    {
        string rawCurrent = string.IsNullOrWhiteSpace(currentVersion) ? "1.0.0" : currentVersion.Trim();
        string cleanCurrent = NormalizeVersionString(rawCurrent);
        string slug = (repoSlug ?? DefaultRepoSlug).Trim();

        if (!IsRepoSlugConfigured(slug))
        {
            return new UpdateCheckResult
            {
                Checked = false,
                IsConfigured = false,
                CurrentVersion = cleanCurrent,
                LatestVersion = cleanCurrent,
                Message = $"v{cleanCurrent} (GitHub Releases slug not configured yet)"
            };
        }

        var client = httpClient ?? SharedHttpClient;

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{slug}/releases/latest");
            req.Headers.UserAgent.Clear();
            string uaVer = SanitizeUserAgentVersion(cleanCurrent);
            req.Headers.UserAgent.Add(new ProductInfoHeaderValue("CrossSpace", uaVer));
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

            using var resp = await client.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return new UpdateCheckResult
                {
                    Checked = true,
                    IsConfigured = true,
                    CurrentVersion = cleanCurrent,
                    Message = $"Release check returned HTTP {(int)resp.StatusCode}."
                };
            }

            string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return UpToDate(cleanCurrent);
            }

            if (root.TryGetProperty("draft", out var draftEl) && draftEl.ValueKind == JsonValueKind.True)
            {
                return UpToDate(cleanCurrent);
            }

            if (root.TryGetProperty("prerelease", out var preEl) && preEl.ValueKind == JsonValueKind.True)
            {
                return UpToDate(cleanCurrent);
            }

            string tag = root.TryGetProperty("tag_name", out var tagEl) && tagEl.ValueKind == JsonValueKind.String
                ? (tagEl.GetString() ?? "")
                : "";
            string htmlUrl = root.TryGetProperty("html_url", out var urlEl) && urlEl.ValueKind == JsonValueKind.String
                ? (urlEl.GetString() ?? "")
                : "";
            string latestClean = NormalizeVersionString(tag);

            if (!TryParseSemVer(tag, out var latVer, out bool latIsPre) || !TryParseSemVer(rawCurrent, out var curVer, out bool curIsPre))
            {
                return UpToDate(cleanCurrent);
            }

            int cmp = latVer.CompareTo(curVer);
            bool isNewer = cmp > 0 || (cmp == 0 && curIsPre && !latIsPre);

            if (isNewer && IsAllowedReleaseUrl(htmlUrl, slug))
            {
                return new UpdateCheckResult
                {
                    Checked = true,
                    IsConfigured = true,
                    UpdateAvailable = true,
                    CurrentVersion = cleanCurrent,
                    LatestVersion = latestClean,
                    ReleaseUrl = htmlUrl.Trim(),
                    Message = $"Update available: v{latestClean} (installed v{cleanCurrent})"
                };
            }

            return UpToDate(cleanCurrent, latestClean);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            return new UpdateCheckResult
            {
                Checked = false,
                IsConfigured = true,
                CurrentVersion = cleanCurrent,
                Message = "Unable to reach GitHub Releases right now (offline mode unaffected)."
            };
        }
    }

    private static UpdateCheckResult UpToDate(string current, string? latest = null)
        => new()
        {
            Checked = true,
            IsConfigured = true,
            UpdateAvailable = false,
            CurrentVersion = current,
            LatestVersion = latest ?? current,
            Message = $"You are on the latest release (v{current})."
        };

    private static bool TryParseSemVer(string? raw, out Version normalized, out bool isPrerelease)
    {
        normalized = new Version(0, 0, 0);
        isPrerelease = false;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        string s = raw.Trim().TrimStart('v', 'V');
        int plusIdx = s.IndexOf('+');
        if (plusIdx >= 0)
        {
            s = s[..plusIdx];
        }

        int dashIdx = s.IndexOf('-');
        if (dashIdx > 0)
        {
            isPrerelease = true;
            s = s[..dashIdx];
        }

        if (!Version.TryParse(s, out var parsed))
        {
            return false;
        }

        normalized = new Version(
            parsed.Major,
            Math.Max(0, parsed.Minor),
            Math.Max(0, parsed.Build),
            Math.Max(0, parsed.Revision));
        return true;
    }

    private static string SanitizeUserAgentVersion(string raw)
    {
        string cleaned = InvalidUaCharsRegex().Replace(raw ?? "", "");
        return string.IsNullOrWhiteSpace(cleaned) ? "1.0.0" : cleaned;
    }

    private static string NormalizeVersionString(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "1.0.0";
        }

        string s = raw.Trim().TrimStart('v', 'V');
        int plusIdx = s.IndexOf('+');
        if (plusIdx > 0)
            s = s[..plusIdx];
        int dashIdx = s.IndexOf('-');
        if (dashIdx > 0)
            s = s[..dashIdx];
        return s;
    }
}
