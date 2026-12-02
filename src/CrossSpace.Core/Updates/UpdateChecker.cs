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
    public const string DefaultRepoSlug = "<your-github-username>/crossspace";

    [GeneratedRegex(@"^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$", RegexOptions.Compiled)]
    private static partial Regex RepoSlugRegex();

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

        return RepoSlugRegex().IsMatch(trimmed);
    }

    public static bool IsAllowedReleaseUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return false;
        }

        return string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            && string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase);
    }

    public static async Task<UpdateCheckResult> CheckLatestAsync(
        string currentVersion,
        string? repoSlug = null,
        HttpClient? httpClient = null,
        CancellationToken ct = default)
    {
        string cleanCurrent = NormalizeVersionString(currentVersion);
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

        bool disposeClient = httpClient == null;
        var client = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(8) };

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{slug}/releases/latest");
            req.Headers.UserAgent.Clear();
            req.Headers.UserAgent.Add(new ProductInfoHeaderValue("CrossSpace", cleanCurrent));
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

            if (root.TryGetProperty("draft", out var draftEl) && draftEl.ValueKind == JsonValueKind.True)
            {
                return UpToDate(cleanCurrent);
            }

            if (root.TryGetProperty("prerelease", out var preEl) && preEl.ValueKind == JsonValueKind.True)
            {
                return UpToDate(cleanCurrent);
            }

            string tag = root.TryGetProperty("tag_name", out var tagEl) ? (tagEl.GetString() ?? "") : "";
            string htmlUrl = root.TryGetProperty("html_url", out var urlEl) ? (urlEl.GetString() ?? "") : "";
            string latestClean = NormalizeVersionString(tag);

            if (!Version.TryParse(cleanCurrent, out var curVer) || !Version.TryParse(latestClean, out var latVer))
            {
                return UpToDate(cleanCurrent);
            }

            if (latVer > curVer && IsAllowedReleaseUrl(htmlUrl))
            {
                return new UpdateCheckResult
                {
                    Checked = true,
                    IsConfigured = true,
                    UpdateAvailable = true,
                    CurrentVersion = cleanCurrent,
                    LatestVersion = latestClean,
                    ReleaseUrl = htmlUrl,
                    Message = $"Update available: v{latestClean} (installed v{cleanCurrent})"
                };
            }

            return UpToDate(cleanCurrent, latestClean);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return new UpdateCheckResult
            {
                Checked = false,
                IsConfigured = true,
                CurrentVersion = cleanCurrent,
                Message = "Unable to reach GitHub Releases right now (offline mode unaffected)."
            };
        }
        finally
        {
            if (disposeClient)
            {
                client.Dispose();
            }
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
