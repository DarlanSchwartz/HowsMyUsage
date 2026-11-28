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
    const string Service = "https://cloudcode-pa.googleapis.com/v1internal:";
    const string ClientName = "antigravity/1.5.19 windows/amd64";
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

        using var load = await client.PostAsJsonAsync(Service + "loadCodeAssist",
            new { metadata = new { ideType = "ANTIGRAVITY", platform = "WINDOWS_AMD64", pluginType = "GEMINI" } }, token);
        if (load.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            return new([], "Antigravity CLI sign-in was rejected. Run agy and sign in again.");
        if (!load.IsSuccessStatusCode) return new([], "Antigravity service unavailable. Try refreshing.");
        using var account = JsonDocument.Parse(await load.Content.ReadAsStringAsync(token));
        var project = Project(account.RootElement);
        if (project == null) return new([], "Antigravity account has no Gemini project yet. Run agy once.");

        using var summary = await client.PostAsJsonAsync(Service + "retrieveUserQuotaSummary", new { project }, token);
        if (!summary.IsSuccessStatusCode) return new([], "Antigravity quota unavailable. Try refreshing.");
        using var body = JsonDocument.Parse(await summary.Content.ReadAsStringAsync(token));
        return Providers.ParseAntigravity(body.RootElement);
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
