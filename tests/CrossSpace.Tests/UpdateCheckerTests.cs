using System.Net;
using System.Text;
using CrossSpace.Core.Updates;
using Xunit;

namespace CrossSpace.Tests;

public sealed class UpdateCheckerTests
{
    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }

    [Fact]
    public async Task RejectsPlaceholderSlugGracefullyWithoutNetworkCall()
    {
        var result = await UpdateChecker.CheckLatestAsync("1.0.0", "<your-github-username>/crossspace");
        Assert.False(result.IsConfigured);
        Assert.False(result.Checked);
        Assert.False(result.UpdateAvailable);
    }

    [Fact]
    public async Task DetectsNewerGitHubReleaseWhenConfigured()
    {
        using var handler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                "{\"tag_name\":\"v1.2.0\",\"html_url\":\"https://github.com/example/crossspace/releases/tag/v1.2.0\",\"draft\":false,\"prerelease\":false}",
                Encoding.UTF8,
                "application/json")
        });
        using var client = new HttpClient(handler);

        var result = await UpdateChecker.CheckLatestAsync("1.0.0", "example/crossspace", client);
        Assert.True(result.Checked);
        Assert.True(result.IsConfigured);
        Assert.True(result.UpdateAvailable);
        Assert.Equal("1.2.0", result.LatestVersion);
        Assert.Equal("https://github.com/example/crossspace/releases/tag/v1.2.0", result.ReleaseUrl);
    }

    [Fact]
    public async Task IgnoresDraftPrereleaseAndDisallowedReleaseUrls()
    {
        using var draftHandler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                "{\"tag_name\":\"v2.0.0\",\"html_url\":\"https://github.com/example/crossspace/releases/tag/v2.0.0\",\"draft\":true,\"prerelease\":false}",
                Encoding.UTF8,
                "application/json")
        });
        using var client1 = new HttpClient(draftHandler);
        var draftRes = await UpdateChecker.CheckLatestAsync("1.0.0", "example/crossspace", client1);
        Assert.False(draftRes.UpdateAvailable);

        using var badHostHandler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                "{\"tag_name\":\"v2.0.0\",\"html_url\":\"http://evil.example.com/release\",\"draft\":false,\"prerelease\":false}",
                Encoding.UTF8,
                "application/json")
        });
        using var client2 = new HttpClient(badHostHandler);
        var badRes = await UpdateChecker.CheckLatestAsync("1.0.0", "example/crossspace", client2);
        Assert.False(badRes.UpdateAvailable);
    }

    [Theory]
    [InlineData("https://github.com/user/repo/releases/tag/v1.0.0", true)]
    [InlineData("http://github.com/user/repo/releases/tag/v1.0.0", false)]
    [InlineData("https://evil.com/user/repo", false)]
    [InlineData("", false)]
    public void ValidatesAllowedReleaseUrlsStrictly(string url, bool expected)
    {
        Assert.Equal(expected, UpdateChecker.IsAllowedReleaseUrl(url));
    }

    [Fact]
    public async Task HandlesHttpExceptionsOfflineWithoutThrowing()
    {
        using var errHandler = new StubHttpHandler(_ => throw new HttpRequestException("Offline"));
        using var client = new HttpClient(errHandler);

        var res = await UpdateChecker.CheckLatestAsync("1.0.0", "example/crossspace", client);
        Assert.False(res.Checked);
        Assert.False(res.UpdateAvailable);
        Assert.Contains("offline", res.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("../..", false)]
    [InlineData("owner/..", false)]
    [InlineData("owner/repo..name", false)]
    [InlineData("valid-owner/valid_repo.net", true)]
    public void RejectsPathTraversalRepoSlugs(string slug, bool expected)
    {
        Assert.Equal(expected, UpdateChecker.IsRepoSlugConfigured(slug));
    }

    [Theory]
    [InlineData("https://github.com/example/crossspace/releases/tag/v1.2.0", "example/crossspace", true)]
    [InlineData("https://github.com/other/repo/releases/tag/v1.2.0", "example/crossspace", false)]
    [InlineData("https://github.com/example/crossspace/releases/download/v1.2.0/app.exe", "example/crossspace", false)]
    [InlineData("https://user@github.com/example/crossspace/releases/tag/v1.2.0", "example/crossspace", false)]
    [InlineData("https://github.com:8443/example/crossspace/releases/tag/v1.2.0", "example/crossspace", false)]
    public void RestrictsReleaseUrlsToExpectedRepoAndBlocksDownloads(string url, string slug, bool expected)
    {
        Assert.Equal(expected, UpdateChecker.IsAllowedReleaseUrl(url, slug));
    }

    [Fact]
    public async Task NormalizesTwoPartAndPrereleaseVersionsProperly()
    {
        using var sameHandler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                "{\"tag_name\":\"v1.0.0\",\"html_url\":\"https://github.com/example/crossspace/releases/tag/v1.0.0\",\"draft\":false,\"prerelease\":false}",
                Encoding.UTF8,
                "application/json")
        });
        using var client = new HttpClient(sameHandler);

        var twoPart = await UpdateChecker.CheckLatestAsync("1.0", "example/crossspace", client);
        Assert.False(twoPart.UpdateAvailable);

        var preToStable = await UpdateChecker.CheckLatestAsync("1.0.0-beta.1", "example/crossspace", client);
        Assert.True(preToStable.UpdateAvailable);
    }

    [Fact]
    public async Task HandlesNonObjectJsonInvalidUaAndCancellationSafely()
    {
        using var arrayHandler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("[]", Encoding.UTF8, "application/json")
        });
        using var client1 = new HttpClient(arrayHandler);
        var res = await UpdateChecker.CheckLatestAsync("1.0 (dev)", "example/crossspace", client1);
        Assert.True(res.Checked);
        Assert.False(res.UpdateAvailable);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        using var cancelHandler = new StubHttpHandler(_ => throw new TaskCanceledException("cancelled"));
        using var client2 = new HttpClient(cancelHandler);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            UpdateChecker.CheckLatestAsync("1.0.0", "example/crossspace", client2, cts.Token));
    }
}
