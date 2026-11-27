using System.Net;

namespace RalFsrHelper.Core;

/// <summary>
/// Downloads the FSR 4.1.2 driver files so users never handle them by hand, from the first source in
/// <see cref="Sources"/> that answers.
///
/// Once a day the helper reads the files' ETags with two HEAD requests and downloads only if they changed, so
/// uploading new DLLs over the old ones updates every user. When the source changes (a new first source, or a
/// fallback), files already on the PC with the same sizes that pass the checks below are kept, not downloaded again.
///
/// Each DLL is used only after the same checks as a manual import: a valid AMD or WHQL signature on an AMD driver
/// file, at least version 2.4.0.4370. Nothing replaces the current files unless every downloaded file passes.
/// </summary>
public static class Fsr4Download
{
    /// <summary>
    /// Where the FSR 4 files come from, tried in order:
    /// 1. GitLab, the public db1261/fsr4-files project (the files at its root). It answers HEAD with an ETag and
    ///    Content-Length and serves the files without a redirect.
    /// 2. ROG Ally Life's R2 bucket through its r2.dev address, which some networks block or stall. (The
    ///    media.rogallylife.com custom domain sits behind the zone's bot protection, which refuses the helper.)
    /// 3. The GitHub release in db1522/fsr4-files. That account was suspended in Nov 2026, so this answers 404 for now;
    ///    it stays last in case the account comes back.
    /// Every file still has to pass the AMD signature and version checks, whichever source it came from.
    /// </summary>
    public static readonly IReadOnlyList<(string Name, string Base)> Sources = new[]
    {
        ("GitLab", "https://gitlab.com/db1261/fsr4-files/-/raw/main/"),
        ("R2", R2Files.Fsr4Folder),
        ("GitHub", "https://github.com/db1522/fsr4-files/releases/latest/download/"),
    };

    /// <summary>Replaces the network for tests.</summary>
    public static HttpMessageHandler? Handler { get; set; }

    /// <summary>
    /// The AMD signature and version checks on a folder of DLLs. Replaceable for tests, which have no AMD-signed files.
    /// </summary>
    public static Func<string, List<(string File, string Name)>> Checks { get; set; } = Validate;

    /// <summary>The real checks, for tests to put back.</summary>
    public static readonly Func<string, List<(string File, string Name)>> DefaultChecks = Validate;

    private static readonly TimeSpan CheckInterval = TimeSpan.FromHours(24);
    private static string StatePath => Path.Combine(AppPaths.Fsr4Dir, "download-source.txt");
    private static string CheckPath => Path.Combine(AppPaths.Fsr4Dir, "download-checked.txt");

    private static readonly HttpClient RealHttp = Create(followRedirects: true, TimeSpan.FromMinutes(30));
    private static readonly HttpClient RealNoRedirect = Create(followRedirects: false, TimeSpan.FromSeconds(12));
    private static HttpClient Http => Handler is null ? RealHttp : new HttpClient(Handler, disposeHandler: false);
    private static HttpClient NoRedirect => Handler is null ? RealNoRedirect : new HttpClient(Handler, disposeHandler: false);

    private static HttpClient Create(bool followRedirects, TimeSpan timeout)
    {
        var c = new HttpClient(new HttpClientHandler { AllowAutoRedirect = followRedirects }) { Timeout = timeout };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) RALFsr4Lite/0.1");
        return c;
    }

    public sealed record Result(bool Changed, string? Problem);

    public static async Task<Result> EnsureAsync(IProgress<string> progress, bool force = false, CancellationToken ct = default)
    {
        AppPaths.Ensure();
        var dx12 = Path.Combine(AppPaths.Fsr4Dir, InstallConfig.Dx12Fsr4File);
        var haveFiles = File.Exists(dx12);
        if (haveFiles && !force && DateTime.UtcNow - ReadTime(CheckPath) < CheckInterval) return new Result(false, null);

        var temp = Path.Combine(Path.GetTempPath(), "RalFsr4Download");
        var recorded = ReadText(StatePath);

        string? lastError = null;
        try
        {
            foreach (var source in Sources)
            {
                try
                {
                    // Cheap fingerprint first: if it matches what we already have, there's nothing to download.
                    var (fingerprint, sizes) = await FingerprintAsync(source, ct);
                    if (haveFiles && fingerprint == recorded)
                    {
                        WriteText(CheckPath, DateTime.UtcNow.ToString("o"));
                        return new Result(false, null);
                    }

                    // A different source (GitLab first since Nov 2026, or a fallback) has a different fingerprint for
                    // the same files. Keep the ones on the PC when their sizes match and they pass the checks, so a
                    // source change alone never makes every player download 150 MB again.
                    if (haveFiles && SameFiles(AppPaths.Fsr4Dir, sizes))
                    {
                        WriteText(StatePath, fingerprint);
                        WriteText(CheckPath, DateTime.UtcNow.ToString("o"));
                        Log.Info($"FSR 4 files on this PC match {source.Name}'s; kept them");
                        return new Result(false, null);
                    }

                    if (Directory.Exists(temp)) Directory.Delete(temp, true);
                    var unpacked = Path.Combine(temp, "files");
                    Directory.CreateDirectory(unpacked);
                    await FetchAsync(source, unpacked, progress, ct);

                    progress.Report("Checking the FSR 4 files...");
                    var accepted = Checks(unpacked);

                    // Every file passed: only now replace the current ones.
                    foreach (var (file, name) in accepted)
                        File.Copy(file, Path.Combine(AppPaths.Fsr4Dir, name), overwrite: true);

                    WriteText(StatePath, fingerprint);
                    WriteText(CheckPath, DateTime.UtcNow.ToString("o"));
                    Log.Info($"FSR 4 files updated from {source.Name}: {string.Join(", ", accepted.Select(a => a.Name))}");
                    return new Result(true, null);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    Log.Warn($"FSR 4 download from {source.Name} failed: {ex.GetBaseException().Message}");
                    lastError = ex is InvalidDataException
                        ? ex.Message
                        : $"Couldn't download the FSR 4 files ({OptiScalerSource.Describe(ex)}).";
                }
            }
            Log.Error("FSR 4 download failed from every source");
            return new Result(false, lastError);
        }
        finally
        {
            try { if (Directory.Exists(temp)) Directory.Delete(temp, true); } catch { /* temp cleanup only */ }
        }
    }

    private static readonly string[] Files = { InstallConfig.Dx12Fsr4File, InstallConfig.VulkanFsr4File };

    /// <summary>
    /// Identifies the files currently on the host without downloading them, with each file's size when the host gives
    /// one (null for GitHub's redirects).
    /// </summary>
    private static async Task<(string Fingerprint, Dictionary<string, long?> Sizes)> FingerprintAsync(
        (string Name, string Base) source, CancellationToken ct)
    {
        var tags = new List<string>();
        var sizes = new Dictionary<string, long?>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in Files)
        {
            using var request = new HttpRequestMessage(HttpMethod.Head, source.Base + name);
            using var response = await NoRedirect.SendAsync(request, ct);
            var code = (int)response.StatusCode;
            if (code is >= 300 and < 400 && response.Headers.Location is { } location)
            {
                // GitHub's latest/download link redirects to the current release's file: the target names the release.
                tags.Add(location.ToString());
                sizes[name] = null;
                continue;
            }
            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException(
                    $"{source.Name} answered HTTP {code} {response.ReasonPhrase} for {name}", null, response.StatusCode);
            tags.Add(response.Headers.ETag?.Tag ?? response.Content.Headers.ContentLength?.ToString() ?? "?");
            sizes[name] = response.Content.Headers.ContentLength;
        }
        return (source.Name.ToLowerInvariant() + ":" + string.Join("|", tags), sizes);
    }

    /// <summary>
    /// Whether the files in <paramref name="dir"/> are the host's: every file the host lists is there with the same
    /// size, and they all pass <see cref="Checks"/>. False when any size is unknown.
    /// </summary>
    public static bool SameFiles(string dir, IReadOnlyDictionary<string, long?> remoteSizes)
    {
        try
        {
            if (remoteSizes.Count == 0) return false;
            foreach (var (name, size) in remoteSizes)
            {
                var local = Path.Combine(dir, name);
                if (size is null || !File.Exists(local) || new FileInfo(local).Length != size) return false;
            }
            return Checks(dir).Count == remoteSizes.Count;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Downloads the host's files and leaves the DLLs in <paramref name="unpacked"/>.</summary>
    private static async Task FetchAsync((string Name, string Base) source, string unpacked, IProgress<string> progress,
        CancellationToken ct)
    {
        foreach (var name in Files)
        {
            var label = name == InstallConfig.VulkanFsr4File ? "Vulkan " : "DX12 ";
            await DownloadAsync(source.Base + name, Path.Combine(unpacked, name), label, progress, ct);
        }
    }

    private static List<(string File, string Name)> Validate(string unpacked)
    {
        var accepted = new List<(string, string)>();
        foreach (var name in Files)
        {
            var file = Directory.GetFiles(unpacked, name, SearchOption.AllDirectories).FirstOrDefault();
            if (file is null)
            {
                if (name == InstallConfig.Dx12Fsr4File)
                    throw new InvalidDataException("The download doesn't contain amdxcffx64.dll.");
                continue; // the Vulkan file is optional
            }

            if (WinTrust.Check(file) != SignatureCheck.AmdVerified)
                throw new InvalidDataException($"{name} failed the AMD signature check, so the download wasn't used.");
            var version = Fsr4Library.ReadFileVersion(file);
            if (!Version.TryParse(version, out var v) || v < Fsr4Library.MinimumDx12Version)
                throw new InvalidDataException($"{name} is version {version}, older than FSR 4.1.2, so the download wasn't used.");
            accepted.Add((file, name));
        }
        return accepted;
    }

    private static async Task DownloadAsync(string url, string target, string label, IProgress<string> progress,
        CancellationToken ct)
    {
        using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException(
                $"{new Uri(url).Host} answered HTTP {(int)response.StatusCode} {response.ReasonPhrase}", null, response.StatusCode);

        var total = response.Content.Headers.ContentLength ?? 0;
        await using var input = await response.Content.ReadAsStreamAsync(ct);
        await using var output = File.Create(target);
        var buffer = new byte[81920];
        long done = 0;
        int read, lastPercent = -1;
        while ((read = await input.ReadAsync(buffer, ct)) > 0)
        {
            await output.WriteAsync(buffer.AsMemory(0, read), ct);
            done += read;
            var percent = total > 0 ? (int)(done * 100 / total) : -1;
            if (percent == lastPercent) continue;
            lastPercent = percent;
            progress.Report(percent >= 0
                ? $"Downloading FSR 4 {label}files... {percent}%"
                : $"Downloading FSR 4 {label}files... {done / (1024 * 1024)} MB");
        }
    }

    private static string? ReadText(string path)
    {
        try { return File.Exists(path) ? File.ReadAllText(path).Trim() : null; }
        catch { return null; }
    }

    private static DateTime ReadTime(string path) =>
        DateTime.TryParse(ReadText(path), null, System.Globalization.DateTimeStyles.RoundtripKind, out var t) ? t : DateTime.MinValue;

    private static void WriteText(string path, string text)
    {
        try { File.WriteAllText(path, text); }
        catch (Exception ex) { Log.Warn($"Couldn't save {Path.GetFileName(path)}: {ex.Message}"); }
    }
}
