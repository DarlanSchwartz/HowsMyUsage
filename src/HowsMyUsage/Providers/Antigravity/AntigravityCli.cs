using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Usage;

/// <summary>
/// Antigravity CLI (agy) quota: reads the CLI's own sign-in from Windows Credential Manager and asks
/// Google's Cloud Code service for the same quota summary the Antigravity app shows. The token stays in memory.
/// </summary>
static class AntigravityCli
{
    const string CredentialTarget = "gemini:antigravity";
    // The host the CLI itself uses. The plain cloudcode-pa host reports a separate pool that CLI usage never touches.
    const string Service = "https://daily-cloudcode-pa.googleapis.com/v1internal:";
    const string QuotaStatus = "https://aicode.googleapis.com/v1alpha:fetchQuotaStatus";
    const string ClientName = "antigravity/1.5.20 windows/amd64";
    static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(3);

    /// <summary>Returns null when the CLI is not signed in on this PC, so the caller can try the Antigravity app.</summary>
    public static async Task<Snapshot?> Read(CancellationToken token)
    {
        var login = ReadLogin();
        if (login == null) return null;
        if (login.Value.Expiry < DateTimeOffset.UtcNow + RefreshMargin)
        {
            // The CLI refreshes and saves its own sign-in whenever it talks to Google; listing models uses no quota.
            await RefreshWithCli(token);
            login = ReadLogin();
            if (login == null || login.Value.Expiry <= DateTimeOffset.UtcNow)
                return new([], "Antigravity CLI sign-in expired. Run agy once to refresh it.");
        }

        using var handler = new HttpClientHandler { AllowAutoRedirect = false };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.Value.AccessToken);
        client.DefaultRequestHeaders.UserAgent.ParseAdd(ClientName);

        // Consumer accounts are routed to AICode, which holds the weekly and 5-hour pools for Gemini and Claude/GPT.
        using (var status = await client.GetAsync(QuotaStatus, token))
        {
            if (status.StatusCode is HttpStatusCode.Unauthorized)
                return new([], "Antigravity CLI sign-in was rejected. Run agy and sign in again.");
            if (status.IsSuccessStatusCode)
            {
                using var body = JsonDocument.Parse(await status.Content.ReadAsStringAsync(token));
                var snapshot = Providers.ParseAntigravity(body.RootElement);
                if (snapshot.Quotas.Count > 0) return snapshot;
            }
        }

        // Fallback: the Cloud Code host the CLI also talks to (per-model Gemini pool, Claude/GPT summary).
        using var load = await client.PostAsJsonAsync(Service + "loadCodeAssist",
            new { metadata = new { ideType = "ANTIGRAVITY", platform = "WINDOWS_AMD64", pluginType = "GEMINI" } }, token);
        if (load.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            return new([], "Antigravity CLI sign-in was rejected. Run agy and sign in again.");
        if (!load.IsSuccessStatusCode) return new([], "Antigravity service unavailable. Try refreshing.");
        using var account = JsonDocument.Parse(await load.Content.ReadAsStringAsync(token));
        var project = Project(account.RootElement);
        if (project == null) return new([], "Antigravity account has no Gemini project yet. Run agy once.");

        using var summary = await client.PostAsJsonAsync(Service + "retrieveUserQuotaSummary", new { project }, token);
        using var models = await client.PostAsJsonAsync(Service + "fetchAvailableModels", new { project }, token);
        if (!summary.IsSuccessStatusCode && !models.IsSuccessStatusCode) return new([], "Antigravity quota unavailable. Try refreshing.");
        using var summaryBody = summary.IsSuccessStatusCode ? JsonDocument.Parse(await summary.Content.ReadAsStringAsync(token)) : null;
        using var modelsBody = models.IsSuccessStatusCode ? JsonDocument.Parse(await models.Content.ReadAsStringAsync(token)) : null;
        return Combine(summaryBody?.RootElement, modelsBody?.RootElement);
    }

    /// <summary>
    /// Gemini models report their shared pool only per model (fetchAvailableModels); the summary carries the weekly
    /// pools (Claude/GPT, and Gemini on plans that have one). A Gemini weekly pool wins; otherwise the Gemini model pool.
    /// </summary>
    public static Snapshot Combine(JsonElement? summary, JsonElement? models)
    {
        var fromSummary = summary is { } s ? Providers.ParseAntigravity(s) : new([], "Antigravity quota summary unavailable.");
        var gemini = models is { } m ? GeminiModels(m) : null;
        if (gemini == null || fromSummary.Quotas.Any(q => q.IncludeInSummary && q.Name.StartsWith("Gemini"))) return fromSummary;
        List<Quota> quotas = [gemini, .. fromSummary.Quotas.Select(q => q with { IncludeInSummary = false })];
        return new(quotas);
    }

    /// <summary>The lowest remaining fraction among Google Gemini models, with the earliest reset; null when none report quota.</summary>
    public static Quota? GeminiModels(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("models", out var models) || models.ValueKind != JsonValueKind.Object)
            return null;
        double? lowest = null;
        DateTimeOffset? reset = null;
        foreach (var model in models.EnumerateObject())
        {
            var value = model.Value;
            if (value.ValueKind != JsonValueKind.Object ||
                !value.TryGetProperty("apiProvider", out var provider) || provider.GetString() != "API_PROVIDER_GOOGLE_GEMINI" ||
                !value.TryGetProperty("quotaInfo", out var info) || info.ValueKind != JsonValueKind.Object ||
                !info.TryGetProperty("remainingFraction", out var fraction) || !fraction.TryGetDouble(out var f) ||
                !double.IsFinite(f) || f < 0 || f > 1) continue;
            lowest = lowest is { } l ? Math.Min(l, f) : f;
            if (info.TryGetProperty("resetTime", out var r) && r.ValueKind == JsonValueKind.String &&
                DateTimeOffset.TryParse(r.GetString(), out var time) && (reset == null || time < reset)) reset = time;
        }
        return lowest is { } min ? new("Gemini · Models", min * 100, reset) : null;
    }

    static string? Project(JsonElement root)
    {
        if (!root.TryGetProperty("cloudaicompanionProject", out var project)) return null;
        if (project.ValueKind == JsonValueKind.String) return project.GetString();
        return project.ValueKind == JsonValueKind.Object && project.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String
            ? id.GetString() : null;
    }

    /// <summary>Path of agy.exe: the user's PATH first, then the installer's default folder.</summary>
    public static string? AgyPath()
    {
        var path = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => Path.Combine(p.Trim(), "agy.exe")).FirstOrDefault(File.Exists);
        var fallback = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "agy", "bin", "agy.exe");
        return path ?? (File.Exists(fallback) ? fallback : null);
    }

    static async Task RefreshWithCli(CancellationToken token)
    {
        var agy = AgyPath();
        if (agy == null) return;
        using var process = Process.Start(new ProcessStartInfo(agy, "models")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(agy)!
        });
        if (process == null) return;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var errors = process.StandardError.ReadToEndAsync(timeout.Token);
        try { await process.WaitForExitAsync(timeout.Token); await Task.WhenAll(output, errors); }
        catch (OperationCanceledException) { token.ThrowIfCancellationRequested(); }
        finally { if (!process.HasExited) process.Kill(true); }
    }

    readonly record struct Login(string AccessToken, DateTimeOffset Expiry);

    static Login? ReadLogin()
    {
        var blob = ReadCredential(CredentialTarget);
        if (blob == null) return null;
        try
        {
            using var doc = JsonDocument.Parse(blob);
            if (!doc.RootElement.TryGetProperty("token", out var login) || login.ValueKind != JsonValueKind.Object ||
                !login.TryGetProperty("access_token", out var access) || access.ValueKind != JsonValueKind.String) return null;
            var expiry = login.TryGetProperty("expiry", out var e) && e.ValueKind == JsonValueKind.String &&
                DateTimeOffset.TryParse(e.GetString(), out var parsed) ? parsed : DateTimeOffset.MinValue;
            return new(access.GetString()!, expiry);
        }
        catch (JsonException) { return null; }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(blob); }
    }

    static byte[]? ReadCredential(string target)
    {
        if (!CredRead(target, 1 /* CRED_TYPE_GENERIC */, 0, out var pointer)) return null;
        try
        {
            var credential = Marshal.PtrToStructure<Credential>(pointer);
            if (credential.CredentialBlobSize <= 0 || credential.CredentialBlob == IntPtr.Zero) return null;
            var bytes = new byte[credential.CredentialBlobSize];
            Marshal.Copy(credential.CredentialBlob, bytes, 0, bytes.Length);
            return bytes;
        }
        finally { CredFree(pointer); }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct Credential
    {
        public int Flags, Type;
        public string TargetName, Comment;
        public long LastWritten;
        public int CredentialBlobSize;
        public IntPtr CredentialBlob;
        public int Persist, AttributeCount;
        public IntPtr Attributes;
        public string TargetAlias, UserName;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CredRead(string target, int type, int flags, out IntPtr credential);

    [DllImport("advapi32.dll")]
    static extern void CredFree(IntPtr credential);
}
