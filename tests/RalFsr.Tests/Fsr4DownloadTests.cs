using System.Net;
using System.Net.Http.Headers;
using RalFsrHelper.Core;
using Xunit;

namespace RalFsrHelper.Tests;

/// <summary>Serves files by URL (HEAD and GET), with an ETag, and records every request as "METHOD url".</summary>
internal sealed class FakeFileHosts : HttpMessageHandler
{
    private readonly Dictionary<string, (byte[] Body, string ETag)> _files = new();
    public readonly List<string> Asked = new();

    public void Serve(string baseUrl, string name, byte[] body, string etag) => _files[baseUrl + name] = (body, etag);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var url = request.RequestUri!.ToString();
        Asked.Add($"{request.Method} {url}");
        if (!_files.TryGetValue(url, out var f)) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(f.Body) };
        response.Headers.ETag = new EntityTagHeaderValue(f.ETag);
        return Task.FromResult(response);
    }
}

/// <summary>
/// The FSR 4 files' download sources: GitLab first, R2 second, GitHub last, and no second download for files a player
/// already has when the source changes. The AMD signature check is replaced, since tests have no AMD-signed files.
/// </summary>
[Collection(nameof(Fsr4DownloadTests))] // shares the static Handler, Checks and the fsr4 folder
public sealed class Fsr4DownloadTests : IDisposable
{
    private static readonly string Dx12 = InstallConfig.Dx12Fsr4File, Vk = InstallConfig.VulkanFsr4File;
    private static string GitLab => Fsr4Download.Sources[0].Base;
    private static string R2 => Fsr4Download.Sources[1].Base;
    private static string GitHub => Fsr4Download.Sources[2].Base;

    private readonly FakeFileHosts _net = new();
    private readonly IProgress<string> _quiet = new Progress<string>(_ => { });
    private static readonly byte[] DllA = Enumerable.Repeat((byte)'a', 4000).ToArray();
    private static readonly byte[] DllB = Enumerable.Repeat((byte)'b', 3000).ToArray();

    public Fsr4DownloadTests()
    {
        if (Directory.Exists(AppPaths.Fsr4Dir)) Directory.Delete(AppPaths.Fsr4Dir, true);
        Fsr4Download.Handler = _net;
        // Stand-in for the AMD checks: every DLL of the two names passes.
        Fsr4Download.Checks = dir => new[] { Dx12, Vk }
            .Select(n => (File: Path.Combine(dir, n), Name: n))
            .Where(f => File.Exists(f.File))
            .ToList();
    }

    public void Dispose()
    {
        Fsr4Download.Handler = null;
        Fsr4Download.Checks = Fsr4Download.DefaultChecks;
        try { Directory.Delete(AppPaths.Fsr4Dir, true); } catch { /* temp folder */ }
    }

    private void Host(string baseUrl, string etagPrefix)
    {
        _net.Serve(baseUrl, Dx12, DllA, $"\"{etagPrefix}-dx12\"");
        _net.Serve(baseUrl, Vk, DllB, $"\"{etagPrefix}-vk\"");
    }

    private string Recorded() => File.ReadAllText(Path.Combine(AppPaths.Fsr4Dir, "download-source.txt"));
    private int Downloads() => _net.Asked.Count(a => a.StartsWith("GET "));

    [Fact]
    public void The_order_is_gitlab_then_r2_then_github()
    {
        Assert.Equal(new[] { "GitLab", "R2", "GitHub" }, Fsr4Download.Sources.Select(s => s.Name));
        Assert.Equal("https://gitlab.com/db1261/fsr4-files/-/raw/main/", GitLab);
        Assert.Equal(R2Files.Fsr4Folder, R2);
    }

    [Fact]
    public async Task A_fresh_install_downloads_from_gitlab()
    {
        Host(GitLab, "gl");
        Host(R2, "r2");

        var result = await Fsr4Download.EnsureAsync(_quiet, force: true);

        Assert.True(result.Changed);
        Assert.Null(result.Problem);
        Assert.StartsWith("gitlab:", Recorded());
        Assert.All(_net.Asked, a => Assert.Contains(GitLab, a)); // R2 never asked
        Assert.Equal(DllA, File.ReadAllBytes(Path.Combine(AppPaths.Fsr4Dir, Dx12)));
    }

    [Fact]
    public async Task R2_is_used_when_gitlab_fails()
    {
        Host(R2, "r2");

        var result = await Fsr4Download.EnsureAsync(_quiet, force: true);

        Assert.True(result.Changed);
        Assert.StartsWith("r2:", Recorded());
        Assert.StartsWith("HEAD " + GitLab, _net.Asked[0]);
        Assert.DoesNotContain(_net.Asked, a => a.Contains(GitHub));
    }

    [Fact]
    public async Task GitHub_is_tried_last()
    {
        Host(GitHub, "gh");

        var result = await Fsr4Download.EnsureAsync(_quiet, force: true);

        Assert.True(result.Changed);
        Assert.StartsWith("github:", Recorded());
        var firstGitLab = _net.Asked.FindIndex(a => a.Contains(GitLab));
        var firstR2 = _net.Asked.FindIndex(a => a.Contains(R2));
        var firstGitHub = _net.Asked.FindIndex(a => a.Contains(GitHub));
        Assert.True(firstGitLab < firstR2 && firstR2 < firstGitHub);
    }

    [Fact]
    public async Task Only_all_three_failing_is_an_error()
    {
        var result = await Fsr4Download.EnsureAsync(_quiet, force: true);

        Assert.False(result.Changed);
        Assert.NotNull(result.Problem);
        Assert.Contains(_net.Asked, a => a.Contains(GitLab));
        Assert.Contains(_net.Asked, a => a.Contains(R2));
        Assert.Contains(_net.Asked, a => a.Contains(GitHub));
        Assert.False(File.Exists(Path.Combine(AppPaths.Fsr4Dir, Dx12)));
    }

    [Fact]
    public async Task A_download_that_fails_the_checks_falls_through_to_the_next_source()
    {
        Host(GitLab, "gl");
        Host(R2, "r2");
        var calls = 0;
        var pass = Fsr4Download.Checks;
        Fsr4Download.Checks = dir => ++calls == 1 ? throw new InvalidDataException("not AMD-signed") : pass(dir);

        var result = await Fsr4Download.EnsureAsync(_quiet, force: true);

        Assert.True(result.Changed);
        Assert.StartsWith("r2:", Recorded());
    }

    [Fact]
    public async Task Players_who_have_the_files_from_r2_dont_download_them_again_from_gitlab()
    {
        // Before this change: the files came from R2, which is recorded as the source.
        Host(R2, "r2");
        Fsr4Download.Handler = new FakeFileHosts(); // GitLab "didn't exist" yet: use a host with only R2
        var onlyR2 = (FakeFileHosts)Fsr4Download.Handler;
        onlyR2.Serve(R2, Dx12, DllA, "\"r2-dx12\"");
        onlyR2.Serve(R2, Vk, DllB, "\"r2-vk\"");
        await Fsr4Download.EnsureAsync(_quiet, force: true);
        Assert.StartsWith("r2:", Recorded());

        // Now GitLab comes first with the same files under different ETags.
        Fsr4Download.Handler = _net;
        Host(GitLab, "gl");

        var result = await Fsr4Download.EnsureAsync(_quiet, force: true);

        Assert.False(result.Changed);
        Assert.Null(result.Problem);
        Assert.Equal(0, Downloads());                 // only HEAD requests
        Assert.StartsWith("gitlab:", Recorded());     // next time the fingerprints match directly
    }

    [Fact]
    public async Task Files_with_a_different_size_are_downloaded_again()
    {
        Directory.CreateDirectory(AppPaths.Fsr4Dir);
        File.WriteAllBytes(Path.Combine(AppPaths.Fsr4Dir, Dx12), new byte[10]);
        File.WriteAllBytes(Path.Combine(AppPaths.Fsr4Dir, Vk), new byte[10]);
        Host(GitLab, "gl");

        var result = await Fsr4Download.EnsureAsync(_quiet, force: true);

        Assert.True(result.Changed);
        Assert.Equal(2, Downloads());
        Assert.Equal(DllA, File.ReadAllBytes(Path.Combine(AppPaths.Fsr4Dir, Dx12)));
    }

    [Fact]
    public void Matching_sizes_still_have_to_pass_the_checks()
    {
        Directory.CreateDirectory(AppPaths.Fsr4Dir);
        File.WriteAllBytes(Path.Combine(AppPaths.Fsr4Dir, Dx12), DllA);
        File.WriteAllBytes(Path.Combine(AppPaths.Fsr4Dir, Vk), DllB);
        var sizes = new Dictionary<string, long?> { [Dx12] = DllA.Length, [Vk] = DllB.Length };

        Assert.True(Fsr4Download.SameFiles(AppPaths.Fsr4Dir, sizes));
        Fsr4Download.Checks = _ => throw new InvalidDataException("failed the AMD signature check");
        Assert.False(Fsr4Download.SameFiles(AppPaths.Fsr4Dir, sizes));
        Assert.False(Fsr4Download.SameFiles(AppPaths.Fsr4Dir, new Dictionary<string, long?> { [Dx12] = null }));
    }
}
